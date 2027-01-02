using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineTypeRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineMathRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineBindingRules;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>有状态 lowering：把单个 Execute 方法体降低为 StraightLine 语句 IR；任何不支持的形状整体拒绝。</summary>
    // 职责：拥有一次 Lower 的声明/别名、lane 掩码与拒绝原因状态；纯类型、数值和数学分类在同目录规则类。
    // 生命周期：每次 Lower 重置可变分析状态；生成的临时名与规则对象不跨方法缓存。
    internal sealed partial class SimdStraightLine
    {
        private readonly NativeTranspiler.SimdMathPrecision _mathPrecision;
        // 符号键控的局部状态：语义身份用 Roslyn 符号，名称只用于源码查找、别名和最终发射。
        private readonly Dictionary<ILocalSymbol, SimdStraightLineType> _locals =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<ILocalSymbol> _localUsedBeforePromotion =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, (List<SimdStraightLineStmt> List, int Index)> _declarationSites =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, string> _nameAliases =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, string> _nameIdentities =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, StructLocalInfo> _structLocals =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, PointerAliasInfo> _pointerAliases =
            new(SymbolEqualityComparer.Default);
        // 当前 lowering 目标与临时命名状态；嵌套语句列表由各层保存/恢复，每次 Lower 从零开始。
        private List<SimdStraightLineStmt>? _pendingStatements;
        private int _expressionTempCounter;
        private int _structFieldCounter;
        private int _loopCounterSerial;
        private List<SimdStraightLineStmt>? _currentList;
        // 非空掩码名/lane guard 表示当前位于对应循环或受保护分支的 lowering 上下文。
        private string? _maskedLoopLanesName;
        private string? _iterationExitMaskName;
        private string? _finishedLanesName;
        private string? _entryMaskName;
        private SimdStraightLineExpr? _laneGuard;
        private int _laneGuardCounter;
        private int _uniformLoopDepth;
        private int _scalarBranchDepth;
        private bool _insideUnrolling;
        private string? _unrollBreakMaskName;
        // 单次方法输入与失败状态；拒绝点写 _reason，Lower 以 null 结果和该原因退出。
        private SemanticModel? _model;
        private string? _reason;
        private string _indexName = "";
        private ISymbol? _indexSymbol;

        public SimdStraightLine(NativeTranspiler.SimdMathPrecision mathPrecision) => _mathPrecision = mathPrecision;

        /// <summary>单次降低；成功返回语句 IR，失败返回 null 并把拒绝原因交给管线以回退标量。</summary>
        public SimdStraightLineStmt[]? Lower(MethodDeclarationSyntax method, SemanticModel? model, out string? reason)
        {
            _locals.Clear();
            _localUsedBeforePromotion.Clear();
            _declarationSites.Clear();
            _nameAliases.Clear();
            _nameIdentities.Clear();
            _structLocals.Clear();
            _pointerAliases.Clear();
            _pendingStatements = null;
            _expressionTempCounter = 0;
            _structFieldCounter = 0;
            _loopCounterSerial = 0;
            _maskedLoopLanesName = null;
            _iterationExitMaskName = null;
            _finishedLanesName = null;
            _entryMaskName = null;
            _laneGuard = null;
            _uniformLoopDepth = 0;
            _scalarBranchDepth = 0;
            _insideUnrolling = false;
            _unrollBreakMaskName = null;
            _laneGuardCounter = 0;
            _model = model;
            _indexName = method.ParameterList.Parameters.Count > 0
                ? method.ParameterList.Parameters[0].Identifier.Text : "";
            _indexSymbol = _model != null && method.ParameterList.Parameters.Count > 0
                ? _model.GetDeclaredSymbol(method.ParameterList.Parameters[0]) : null;
            _reason = null;
            if (method.DescendantTokens().Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                && (TextScan.HasPrefix(token.ValueText, "__autosimd")
                    || TextScan.HasPrefix(token.ValueText, "autosimd")
                    || TextScan.HasPrefix(token.ValueText, "simd_"))))
            {
                reason = "source identifiers may not use StraightLine reserved temporary prefixes";
                return null;
            }
            if (method.Body == null)
            {
                reason = "expression-bodied Execute is not supported";
                return null;
            }
            _currentList = new List<SimdStraightLineStmt>();
            SimdStraightLineStmt[]? statements;
            try
            {
                statements = LowerStatements(method.Body.Statements);
            }
            catch (PromotionRejectedException)
            {
                statements = null;
                _reason = "a scalar local is read before its later vector promotion";
            }
            _currentList = null;
            if (statements == null)
            {
                reason = _reason;
                return null;
            }
            reason = null;
            return statements;
        }

        private SimdStraightLineStmt[]? LowerStatements(IEnumerable<StatementSyntax> syntaxStatements)
        {
            var list = new List<SimdStraightLineStmt>();
            var previousList = _currentList;
            _currentList = list;
            foreach (var statement in syntaxStatements)
            {
                var savedPending = _pendingStatements;
                var pending = new List<SimdStraightLineStmt>();
                _pendingStatements = pending;
                if (statement is LocalDeclarationStatementSyntax { Declaration.Variables.Count: > 1 } multiple)
                {
                    foreach (var variable in multiple.Declaration.Variables)
                    {
                        if (LowerLocalDeclaration(multiple.Declaration.Type, variable) is not { } single)
                        {
                            _pendingStatements = savedPending;
                            _currentList = previousList;
                            return null;
                        }
                        list.AddRange(pending);
                        pending.Clear();
                        list.Add(single);
                    }
                    _pendingStatements = savedPending;
                    continue;
                }
                if (LowerStatement(statement) is not { } lowered)
                {
                    _pendingStatements = savedPending;
                    _currentList = previousList;
                    return null;
                }
                _pendingStatements = savedPending;
                list.AddRange(pending);
                list.Add(lowered);
            }
            _currentList = previousList;
            return list.ToArray();
        }

        private SimdStraightLineStmt? LowerLocalDeclaration(TypeSyntax typeSyntax, VariableDeclaratorSyntax variable)
        {
            string declared = typeSyntax.ToString();
            if (typeSyntax is PointerTypeSyntax pointerSyntax
                && _model?.GetTypeInfo(pointerSyntax).Type is IPointerTypeSymbol pointerType)
                return LowerPointerAliasDeclaration(pointerType, variable);
            if (_model?.GetTypeInfo(typeSyntax).Type is INamedTypeSymbol declaredStruct
                && declaredStruct.TypeKind == TypeKind.Struct
                && declaredStruct.SpecialType == SpecialType.None
                && !TryPairBase(declaredStruct.Name, out _))
                return LowerStructLocalDeclaration(declaredStruct, variable);
            if (declared != "int" && declared != "uint" && declared != "float" && declared != "bool" && declared != "double"
                && !TryPairBase(declared, out _))
                return RejectStatement("only int/float/double/bool and pair locals are supported by StraightLine");
            if (variable.Initializer == null) return RejectStatement("uninitialized locals are not supported by M1 StraightLine");
            foreach (var identifier in variable.Initializer.Value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (TryGetLocal(identifier, out var referencedType) && referencedType.IsScalar)
                    if (BoundLocal(_model, identifier) is { } readLocal)
                        _localUsedBeforePromotion.Add(readLocal);
            var initializer = LowerExpression(variable.Initializer.Value, allowMask: false);
            if (initializer == null) return null;
            var declaredBase = DeclaredBase(declared);
            if (declaredBase == null)
                return RejectStatement($"local declaration type {declared} is not supported by StraightLine");
            if (initializer.Type.Base != declaredBase.Value)
            {
                if (initializer is SimdStraightLineLiteral literal
                    && TryConvertLiteral(literal, declaredBase.Value, out var converted))
                    initializer = converted;
                else
                    return RejectStatement("local declaration requires a scalar fallback for an implicit conversion");
            }
            var declaredType = new SimdStraightLineType(declaredBase.Value, initializer.Type.Lane);
            if (DeclaredLocal(_model, variable) is { } declaredSymbol)
            {
                _locals[declaredSymbol] = declaredType;
                _declarationSites[declaredSymbol] = (_currentList!, _currentList!.Count);
            }
            else
                return RejectStatement("local declaration requires a bound source symbol");
            return new SimdStraightLineDeclaration(variable.Identifier.Text, declaredType, initializer);
        }

        private SimdStraightLineStmt? LowerStructLocalDeclaration(INamedTypeSymbol structType, VariableDeclaratorSyntax variable)
        {
            if (_insideUnrolling || _maskedLoopLanesName != null || _entryMaskName != null || _laneGuard != null
                || _finishedLanesName != null || _uniformLoopDepth > 0)
                return RejectStatement("struct array element locals are supported only at top level by StraightLine");
            if (variable.Initializer?.Value is not ElementAccessExpressionSyntax access
                || access.Expression is not IdentifierNameSyntax collectionName
                || access.ArgumentList.Arguments.Count != 1)
                return RejectStatement("only a struct local copied from one array element is supported by StraightLine");
            var elementType = _model?.GetTypeInfo(access).Type as INamedTypeSymbol;
            if (elementType == null || !SymbolEqualityComparer.Default.Equals(elementType, structType))
                return RejectStatement("struct array element type must match the local declaration");
            var method = variable.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            var collectionSymbol = _model?.GetSymbolInfo(collectionName).Symbol;
            if (method == null || collectionSymbol == null)
                return RejectStatement("struct local requires a bound source array");
            if (DeclaredLocal(_model, variable) is not { } structLocalSymbol)
                return RejectStatement("struct local requires a bound declaration symbol");
            foreach (var identifier in method.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(identifier => SymbolEqualityComparer.Default.Equals(
                    _model!.GetSymbolInfo(identifier).Symbol, collectionSymbol)))
            {
                if (identifier == collectionName) continue;
                if (identifier.Parent is not ElementAccessExpressionSyntax target
                    || target.Parent is not AssignmentExpressionSyntax write
                    || write.Left != target
                    || !write.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    || write.Right is not IdentifierNameSyntax right
                    || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(right).Symbol, structLocalSymbol)
                    || _model.GetTypeInfo(target).Type is not INamedTypeSymbol targetType
                    || !SymbolEqualityComparer.Default.Equals(targetType, structType))
                    return RejectStatement("struct local source array may only be used for its declaration and whole-struct writeback");
            }
            var elementIndex = LowerExpression(access.ArgumentList.Arguments[0].Expression, false);
            if (elementIndex == null) return null;
            if (!elementIndex.Type.IsVector || elementIndex.Type.Base != SimdStraightLineBaseKind.Int)
                return RejectStatement("struct array element index must be a vector<int> expression");
            var strideBytes = CppJobGenerator.GetStructSizeRecursive(structType);
            if (strideBytes <= 0 || strideBytes % 4 != 0)
                return RejectStatement("struct layout must be word aligned for StraightLine field gathers");
            var fields = new Dictionary<IFieldSymbol, (SimdStraightLineType Type, int WordOffset)>(
                SymbolEqualityComparer.Default);
            foreach (var (field, offset, _) in JobFacts.FieldOffsets(structType))
            {
                if (offset < 0 || offset % 4 != 0)
                    return RejectStatement("struct field offset must be word aligned for StraightLine field gathers");
                SimdStraightLineType? fieldVectorType = null;
                if (field.Type.SpecialType == SpecialType.System_Int32) fieldVectorType = SimdStraightLineType.Int.ToVector();
                else if (field.Type.SpecialType == SpecialType.System_UInt32) fieldVectorType = SimdStraightLineType.UInt.ToVector();
                else if (field.Type.SpecialType == SpecialType.System_Single) fieldVectorType = SimdStraightLineType.Float.ToVector();
                else if (TryPairBase(field.Type.Name, out var fieldPairBase))
                    fieldVectorType = TypeForBase(fieldPairBase).ToVector();
            if (fieldVectorType == null)
                return RejectStatement($"struct field type {field.Type.Name} is not supported by StraightLine field gathers");
            fields[field] = (fieldVectorType.Value, offset / 4);
            }
            if (fields.Count == 0)
                return RejectStatement("struct local has no gatherable fields");
            var fieldInfos = new Dictionary<IFieldSymbol, StructFieldInfo>(SymbolEqualityComparer.Default);
            foreach (var pair in fields)
                fieldInfos[pair.Key] = new StructFieldInfo(pair.Value.Type, pair.Value.WordOffset,
                    $"__autosimd_struct_{_structFieldCounter++}_{pair.Key.Name}");
            var sourceCollection = ResolveCollection(collectionName);
            var info = new StructLocalInfo(structType, sourceCollection.Emitted, sourceCollection.Symbol, elementIndex,
                strideBytes / 4, fieldInfos);
            var declarations = new List<SimdStraightLineStmt>();
            foreach (var pair in fieldInfos)
            {
                var initializer = GatherStructField(info, pair.Key, pair.Value);
                if (initializer == null) return null;
                declarations.Add(new SimdStraightLineDeclaration(pair.Value.LocalName, pair.Value.Type, initializer));
            }
            _structLocals[structLocalSymbol] = info;
            return new SimdStraightLineBlock(declarations.ToArray());
        }

        private sealed class StructFieldInfo
        {
            public StructFieldInfo(SimdStraightLineType type, int wordOffset, string localName)
            {
                Type = type;
                WordOffset = wordOffset;
                LocalName = localName;
            }
            public SimdStraightLineType Type { get; }
            public int WordOffset { get; }
            public string LocalName { get; }
        }

        private sealed class StructLocalInfo
        {
            public StructLocalInfo(INamedTypeSymbol structType, string collectionPointer, ISymbol? arraySymbol,
                SimdStraightLineExpr index, int strideWords, Dictionary<IFieldSymbol, StructFieldInfo> fields)
            {
                StructType = structType;
                CollectionPointer = collectionPointer;
                ArraySymbol = arraySymbol;
                Index = index;
                StrideWords = strideWords;
                Fields = fields;
            }

            public INamedTypeSymbol StructType { get; }
            public string CollectionPointer { get; }
            public ISymbol? ArraySymbol { get; }
            public SimdStraightLineExpr Index { get; }
            public int StrideWords { get; }
            public Dictionary<IFieldSymbol, StructFieldInfo> Fields { get; }
        }

        private SimdStraightLineExpr? LowerStructFieldAccess(StructLocalInfo local, IFieldSymbol fieldSymbol)
        {
            if (!local.Fields.TryGetValue(fieldSymbol, out var field))
                return RejectExpression($"unknown struct field {fieldSymbol.Name}");
            return new SimdStraightLineName(field.Type, field.LocalName);
        }

        private SimdStraightLineExpr? GatherStructField(StructLocalInfo local, IFieldSymbol fieldSymbol, StructFieldInfo field)
        {
            SimdStraightLineExpr wordIndex = local.Index;
            if (local.StrideWords != 1)
                wordIndex = new SimdStraightLineBinary(SimdStraightLineType.Int.ToVector(), "MultiplyExpression", wordIndex,
                    new SimdStraightLineLiteral(SimdStraightLineType.Int, local.StrideWords.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (field.WordOffset != 0)
                wordIndex = new SimdStraightLineBinary(SimdStraightLineType.Int.ToVector(), "AddExpression", wordIndex,
                    new SimdStraightLineLiteral(SimdStraightLineType.Int, field.WordOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (TryPairComponentBase(field.Type.Base, out var componentBase))
            {
                var x = StructWordGather(local, componentBase, wordIndex);
                var yIndex = new SimdStraightLineBinary(SimdStraightLineType.Int.ToVector(), "AddExpression", wordIndex,
                    new SimdStraightLineLiteral(SimdStraightLineType.Int, "1"));
                var y = StructWordGather(local, componentBase, yIndex);
                return new SimdStraightLinePairConstruct(field.Type, x, y);
            }
            return StructWordGather(local, field.Type.Base, wordIndex);
        }

        private sealed class StructFieldTarget
        {
            public StructFieldTarget(StructLocalInfo local, StructFieldInfo field, IFieldSymbol symbol)
            {
                Local = local;
                Field = field;
                Symbol = symbol;
            }
            public StructLocalInfo Local { get; }
            public StructFieldInfo Field { get; }
            public IFieldSymbol Symbol { get; }
        }

        private StructFieldTarget? GetStructFieldTarget(ExpressionSyntax expression)
        {
            if (expression is not MemberAccessExpressionSyntax member
                || member.Expression is not IdentifierNameSyntax owner
                || !TryGetStructLocal(owner, out var local)
                || BoundMember(_model, member) is not IFieldSymbol fieldSymbol
                || !local.Fields.TryGetValue(fieldSymbol, out var field))
                return null;
            return new StructFieldTarget(local, field, fieldSymbol);
        }

        private SimdStraightLineStmt? LowerStructFieldAssignment(AssignmentExpressionSyntax assignment,
            StructFieldTarget target)
        {
            var fieldType = target.Field.Type;
            var current = new SimdStraightLineName(fieldType, target.Field.LocalName);
            SimdStraightLineExpr? value;
            if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                value = LowerExpression(assignment.Right, false);
                if (value == null) return null;
                if (value.Type.IsScalar && value.Type.Base == fieldType.Base)
                    value = new SimdStraightLineBroadcast(fieldType, value);
                if (value.Type != fieldType)
                    return RejectStatement("struct field assignment type mismatch");
            }
            else
            {
                var binaryKind = CompoundBinaryKind(assignment.Kind());
                if (binaryKind == SyntaxKind.None)
                    return RejectStatement("unsupported struct field assignment operator");
                var right = LowerExpression(assignment.Right, false);
                if (right == null) return null;
                if (right.Type.IsScalar && right.Type.Base == fieldType.Base)
                    right = new SimdStraightLineBroadcast(fieldType, right);
                if (right.Type != fieldType)
                    return RejectStatement("struct field compound assignment type mismatch");
                value = new SimdStraightLineBinary(fieldType, binaryKind.ToString(), current, right);
            }
            var lanes = CurrentValidLanes();
            if (lanes != null) value = new SimdStraightLineSelect(fieldType, lanes, value, current);
            return new SimdStraightLineAssign(current, value);
        }

        private SimdStraightLineStmt? LowerStructFieldIncrement(StructFieldTarget target, bool increment)
        {
            var fieldType = target.Field.Type;
            var current = new SimdStraightLineName(fieldType, target.Field.LocalName);
            var scalarType = fieldType.Base == SimdStraightLineBaseKind.Float ? SimdStraightLineType.Float
                : fieldType.Base == SimdStraightLineBaseKind.Double ? SimdStraightLineType.Double : SimdStraightLineType.Int;
            var one = new SimdStraightLineLiteral(scalarType, "1");
            SimdStraightLineExpr updated = new SimdStraightLineBinary(fieldType,
                increment ? "AddExpression" : "SubtractExpression", current, one);
            var lanes = CurrentValidLanes();
            if (lanes != null) updated = new SimdStraightLineSelect(fieldType, lanes, updated, current);
            return new SimdStraightLineAssign(current, updated);
        }

        private SimdStraightLineStmt? LowerStructLocalWriteBack(IdentifierNameSyntax collection,
            SimdStraightLineExpr index, StructLocalInfo info)
        {
            var collectionAccess = ResolveCollection(collection);
            var stores = new List<SimdStraightLineStmt>();
            var lanes = CurrentValidLanes();
            foreach (var pair in info.Fields)
            {
                var field = pair.Value;
                if (field.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                    or SimdStraightLineBaseKind.Float))
                    return RejectStatement($"struct local writeback does not support field type {field.Type.Base}");
                SimdStraightLineExpr wordIndex = index;
                if (info.StrideWords != 1)
                    wordIndex = new SimdStraightLineBinary(SimdStraightLineType.Int.ToVector(), "MultiplyExpression",
                        wordIndex, new SimdStraightLineLiteral(SimdStraightLineType.Int,
                            info.StrideWords.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (field.WordOffset != 0)
                    wordIndex = new SimdStraightLineBinary(SimdStraightLineType.Int.ToVector(), "AddExpression",
                        wordIndex, new SimdStraightLineLiteral(SimdStraightLineType.Int,
                            field.WordOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                string pointer = field.Type.Base == SimdStraightLineBaseKind.Float
                    ? $"reinterpret_cast<float*>({collectionAccess.Emitted})"
                    : $"reinterpret_cast<int*>({collectionAccess.Emitted})";
                var target = new SimdStraightLineElementAccess(field.Type,
                    new SimdStraightLineCollection(collectionAccess.Symbol, pointer), wordIndex);
                var value = new SimdStraightLineName(field.Type, field.LocalName);
                stores.Add(lanes == null
                    ? new SimdStraightLineAssign(target, value)
                    : new SimdStraightLineMaskedAssign(target, lanes, value));
            }
            return new SimdStraightLineBlock(stores.ToArray());
        }

        private SimdStraightLineExpr StructWordGather(StructLocalInfo local, SimdStraightLineBaseKind baseKind, SimdStraightLineExpr wordIndex)
        {
            string pointer = baseKind == SimdStraightLineBaseKind.Float
                ? $"reinterpret_cast<const float*>({local.CollectionPointer})"
                : $"reinterpret_cast<const int*>({local.CollectionPointer})";
            return new SimdStraightLineGather(TypeForBase(baseKind).ToVector(),
                new SimdStraightLineCollection(local.ArraySymbol, pointer), wordIndex,
                TypeForBase(baseKind), CurrentValidLanes());
        }

        private sealed class PointerAliasInfo
        {
            public PointerAliasInfo(SimdStraightLineCollection collection, SimdStraightLineType elementType)
            {
                Collection = collection;
                ElementType = elementType;
            }

            public SimdStraightLineCollection Collection { get; }
            public string CollectionPointer => Collection.Emitted;
            public SimdStraightLineType ElementType { get; }
        }

        private SimdStraightLineStmt? LowerPointerAliasDeclaration(IPointerTypeSymbol pointerType, VariableDeclaratorSyntax variable)
        {
            if (_insideUnrolling || _maskedLoopLanesName != null || _entryMaskName != null || _laneGuard != null
                || _finishedLanesName != null || _uniformLoopDepth > 0)
                return RejectStatement("pointer locals are supported only at top level by StraightLine");
            if (variable.Initializer?.Value is not CastExpressionSyntax cast
                || cast.Expression is not InvocationExpressionSyntax invocation
                || invocation.Expression is not MemberAccessExpressionSyntax getPointer
                || _model?.GetSymbolInfo(invocation).Symbol is not IMethodSymbol pointerMethod
                || pointerMethod.Parameters.Length != 0
                || !NativeTranspiler.IsEntJoyContainerNamed(pointerMethod.ContainingType, Config.NativeArray)
                || pointerMethod.ReturnType is not IPointerTypeSymbol
                || getPointer.Expression is not IdentifierNameSyntax arrayName
                || invocation.ArgumentList.Arguments.Count != 0)
                return RejectStatement("only a pointer local initialized from a NativeArray.GetUnsafePtr cast is supported by StraightLine");
            SimdStraightLineType? elementType = pointerType.PointedAtType.SpecialType switch
            {
                SpecialType.System_Int32 => SimdStraightLineType.Int,
                SpecialType.System_UInt32 => SimdStraightLineType.UInt,
                SpecialType.System_Single => SimdStraightLineType.Float,
                SpecialType.System_Double => SimdStraightLineType.Double,
                _ => null
            };
            if (elementType == null)
                return RejectStatement("pointer gather element type must be int, uint, float or double");
            if (_model?.GetTypeInfo(cast).Type is not IPointerTypeSymbol castPointer
                || !SymbolEqualityComparer.Default.Equals(castPointer, pointerType))
                return RejectStatement("pointer local initializer type must match the declared pointer");
            if (DeclaredLocal(_model, variable) is not { } pointerLocalSymbol)
                return RejectStatement("pointer local requires a bound declaration symbol");
            _pointerAliases[pointerLocalSymbol] = new PointerAliasInfo(
                ResolveCollection(arrayName), elementType.Value);
            return new SimdStraightLineBlock(System.Array.Empty<SimdStraightLineStmt>());
        }

        private bool TryGetStructLocal(IdentifierNameSyntax identifier, out StructLocalInfo info)
        {
            info = null!;
            return _model != null
                && SymbolHelper.GetBoundSymbol(_model, identifier) is ILocalSymbol symbol
                && _structLocals.TryGetValue(symbol, out info!);
        }

        private bool TryGetPointerAlias(IdentifierNameSyntax identifier, out PointerAliasInfo info)
        {
            info = null!;
            return _model != null
                && SymbolHelper.GetBoundSymbol(_model, identifier) is ILocalSymbol symbol
                && _pointerAliases.TryGetValue(symbol, out info!);
        }

        private bool TryGetLocal(IdentifierNameSyntax identifier, out SimdStraightLineType type)
        {
            if (BoundLocal(_model, identifier) is { } symbol
                && _locals.TryGetValue(symbol, out type))
                return true;
            type = default;
            return false;
        }

        private SimdStraightLineType PromoteLocalToVector(string name, IdentifierNameSyntax target)
        {
            if (BoundLocal(_model, target) is not { } targetLocal)
                throw new PromotionRejectedException("a promoted local requires a bound source symbol");
            var type = _locals[targetLocal];
            if (type.IsVector || type.IsMask) return type;
            if (_localUsedBeforePromotion.Contains(targetLocal))
                throw new PromotionRejectedException("a scalar local is read before its later vector promotion");
            if (type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)) return type;
            var vectorType = type.ToVector();
            if (BoundLocal(_model, target) is { } targetSymbol
                && _declarationSites.TryGetValue(targetSymbol, out var site))
            {
                var declaration = (SimdStraightLineDeclaration)site.List[site.Index];
                var initializer = declaration.Initializer == null
                    ? null : new SimdStraightLineBroadcast(vectorType, declaration.Initializer);
                site.List[site.Index] = new SimdStraightLineDeclaration(name, vectorType, initializer);
            }
            _locals[targetLocal] = vectorType;
            return vectorType;
        }

        private sealed class PromotionRejectedException : Exception
        {
            public PromotionRejectedException(string reason) : base(reason) { }
        }
    }
}
