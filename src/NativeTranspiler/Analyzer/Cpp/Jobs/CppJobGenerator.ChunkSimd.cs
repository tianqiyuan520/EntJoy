using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {

        // IJobChunk Auto-SIMD: Preprocess AST

        /// <summary>
        /// 预处理 IJobChunk 的 Execute AST 用于 SIMD 生成：
        /// 1. 收集 chunk 数组声明（GetComponentDataNativeArray/GetComponentDataSpan）
        /// 3. SyntaxRewriter: 删除 chunk 数组声明、删除实体 for-loop 头、替换 chunk.Count
        /// </summary>
        private static (List<(string name, string elemType, int compIndex)> chunkArrays,
                        Dictionary<ISymbol, string> chunkArraySymbolTypes,
                        string entityLoopIv,
                        BlockSyntax modifiedBody,
                        SimdChunkModel? chunkModel,
                        ILocalSymbol? entityLoopVariable)
            PreprocessIJobChunkAST(MethodDeclarationSyntax methodSyntax, SemanticModel semanticModel,
                                   INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var chunkArrays = new List<(string name, string elemType, int compIndex)>();
            var chunkArraySymbolTypes = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            var chunkArraySymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            string chunkParamName = methodSyntax.ParameterList.Parameters.Count > 0
                ? methodSyntax.ParameterList.Parameters[0].Identifier.Text
                : "chunk";

            // 1. Scan for GetComponentDataNativeArray / GetComponentDataSpan calls
            var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation);
            var methodStatements = methodSyntax.Body == null
                ? new List<StatementSyntax>() : FlattenBlockStatements(methodSyntax.Body);
            foreach (var localDecl in methodStatements.OfType<LocalDeclarationStatementSyntax>())
            {
                foreach (var variable in localDecl.Declaration.Variables)
                {
                    if (variable.Initializer?.Value is InvocationExpressionSyntax inv)
                    {
                        var symbol = semanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                        if (symbol != null &&
                            symbol.ContainingType?.ToDisplayString() == Config.TypeArchetypeChunk &&
                            Config.IsChunkArrayAccess(symbol.Name) &&
                            symbol.TypeArguments.Length > 0)
                        {
                            string varName = variable.Identifier.Text;
                            var compType = symbol.TypeArguments[0] as INamedTypeSymbol;
                            if (compType != null)
                            {
                                if (semanticModel.GetDeclaredSymbol(variable) is not { } declaredLocal) continue;
                                int idx = requiredTypes.FindIndex(t => SymbolEqualityComparer.Default.Equals(t, compType));
                                string elemCppType = NativeTranspiler.MapCSharpTypeToCpp(compType);
                                if (Config.IsReadOnlyChunkArrayAccess(symbol.Name)) elemCppType = "const " + elemCppType;
                                chunkArrays.Add((varName, elemCppType, idx));
                                chunkArraySymbolTypes[declaredLocal] = elemCppType;
                                chunkArraySymbols.Add(declaredLocal);
                            }
                        }
                    }
                }
            }

            // 2. Find entity for-loop
            if (methodSyntax.Body?.DescendantNodes().OfType<IdentifierNameSyntax>().Any(identifier =>
                semanticModel.GetSymbolInfo(identifier).Symbol is IParameterSymbol parameter
                && parameter.Type.ToDisplayString() == Config.TypeChunkEnabledMask) == true)
                return (chunkArrays, chunkArraySymbolTypes, "", methodSyntax.Body, null, null);
            string entityLoopIv = "";
            ForStatementSyntax? entityLoop = null;
            if (methodSyntax.Body != null)
            {
                foreach (var stmt in methodStatements)
                {
                    if (stmt is ForStatementSyntax forStmt &&
                        forStmt.Declaration?.Variables.Count == 1)
                    {
                        var decl = forStmt.Declaration.Variables[0];
                        string ivName = decl.Identifier.Text;

                        // Check if this loop's body has element access on chunk arrays
                        bool hasChunkAccess = forStmt.DescendantNodes()
                            .OfType<ElementAccessExpressionSyntax>()
                            .Any(ea => ea.Expression is IdentifierNameSyntax id
                                      && chunkArraySymbols.Contains(semanticModel.GetSymbolInfo(id).Symbol));

                        if (hasChunkAccess)
                        {
                            entityLoopIv = ivName;
                            entityLoop = forStmt;
                            break;
                        }
                    }
                }
            }

            var entityLoopVariable = entityLoop == null ? null
                : semanticModel.GetDeclaredSymbol(entityLoop.Declaration!.Variables[0]) as ILocalSymbol;
            var chunkModel = entityLoop == null
                ? null
                : SimdChunkModel.TryAnalyze(methodSyntax, entityLoop, semanticModel, chunkArrays);
            if (chunkModel == null || !chunkModel.CanDecomposeCopies)
                return (chunkArrays, chunkArraySymbolTypes, "", methodSyntax.Body!, null, null);

            var origins = SourceSyntax.Annotate(methodSyntax.Body!);
            var names = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            var usedLocalNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in methodSyntax.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
                usedLocalNames.Add(token.ValueText);
            foreach (var array in chunkArrays)
                usedLocalNames.Add(NativeArrayViewAccess.View(array.name));
            foreach (var variable in entityLoop.Statement.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
            {
                var symbol = semanticModel.GetDeclaredSymbol(variable);
                if (symbol == null) continue;
                string baseName = $"__ej_{variable.Identifier.ValueText}";
                string localName = baseName;
                for (int suffix = 2; !usedLocalNames.Add(localName); suffix++)
                    localName = $"{baseName}_{suffix}";
                names[symbol] = localName;
            }
            var renamed = (BlockSyntax)new ChunkLocalNameRewriter(semanticModel, names).Visit(origins)!;

            // 3. Apply SyntaxRewriter (remove chunk decls, for-loop header, replace chunk.Count)
            var chunkParameter = methodSyntax.ParameterList.Parameters.Count > 0
                ? semanticModel.GetDeclaredSymbol(methodSyntax.ParameterList.Parameters[0]) : null;
            var rewriter = new IJobChunkSimdRewriter(semanticModel, chunkArraySymbols, chunkParameter, entityLoopVariable);
            var afterFirstPass = methodSyntax.Body != null
                ? (BlockSyntax)rewriter.Visit(renamed)
                : methodSyntax.Body;

            // 4. 组件副本保持为局部字段值，在源写回位置提交。
            var decomposedBody = DecomposeStructLocals(afterFirstPass!, chunkArraySymbols, semanticModel);

            return (chunkArrays, chunkArraySymbolTypes, entityLoopIv, decomposedBody, chunkModel, entityLoopVariable);
        }

        // 将通过隔离性检查的组件值副本拆成局部字段值；写回只发生在源写回位置。
        private static BlockSyntax DecomposeStructLocals(BlockSyntax body, HashSet<ISymbol> arrays, SemanticModel model)
        {
            var statements = FlattenBlockStatements(body);
            var copies = new Dictionary<ISymbol, Dictionary<IFieldSymbol, string>>(SymbolEqualityComparer.Default);
            var fields = new Dictionary<ISymbol, List<(IFieldSymbol Symbol, string Name, bool Written, SyntaxNode Origin)>>(
                SymbolEqualityComparer.Default);
            var usedCopyNames = new HashSet<string>(
                body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()
                    .Select(variable => variable.Identifier.ValueText),
                StringComparer.Ordinal);
            foreach (var token in body.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
                usedCopyNames.Add(token.ValueText);
            foreach (var identifier in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                if (SymbolHelper.GetBoundSymbol(model, identifier) is { } arraySymbol
                    && arrays.Contains(arraySymbol))
                    usedCopyNames.Add(NativeArrayViewAccess.View(identifier.Identifier.ValueText));
            var declarators = statements.OfType<LocalDeclarationStatementSyntax>()
                .SelectMany(declaration => declaration.Declaration.Variables).ToArray();
            var declaratorSymbols = declarators.ToDictionary(variable => variable,
                variable => SourceSyntax.Original(model, variable) is VariableDeclaratorSyntax source
                    ? model.GetDeclaredSymbol(source) : null);
            var rootDeclarators = declarators
                .Where(variable => variable.Initializer?.Value is ElementAccessExpressionSyntax read
                    && read.Expression is IdentifierNameSyntax array
                    && SymbolHelper.GetBoundSymbol(model, array) is { } arraySymbol
                    && arrays.Contains(arraySymbol))
                .ToArray();
            var rootSymbols = rootDeclarators
                .Select(variable => declaratorSymbols[variable]).OfType<ISymbol>().ToList();
            var rootSet = new HashSet<ISymbol>(rootSymbols, SymbolEqualityComparer.Default);
            var aliasRoot = new Dictionary<ISymbol, ISymbol>(SymbolEqualityComparer.Default);
            foreach (var root in rootSymbols) aliasRoot[root] = root;
            var aliasSource = new Dictionary<ISymbol, ISymbol>(SymbolEqualityComparer.Default);
            var pendingAliases = new List<(ISymbol Name, ISymbol Source)>();
            foreach (var variable in declarators)
            {
                if (variable.Initializer?.Value is IdentifierNameSyntax source
                    && SymbolHelper.GetBoundSymbol(model, source) is { } sourceSymbol
                    && declaratorSymbols[variable] is { } copySymbol
                    && !rootSet.Contains(copySymbol))
                    pendingAliases.Add((copySymbol, sourceSymbol));
            }
            bool progressed;
            do
            {
                progressed = false;
                foreach (var alias in pendingAliases)
                {
                    if (aliasRoot.ContainsKey(alias.Name)) continue;
                    if (!aliasRoot.TryGetValue(alias.Source, out var root)) continue;
                    aliasRoot[alias.Name] = root;
                    aliasSource[alias.Name] = alias.Source;
                    progressed = true;
                }
            } while (progressed);

            var writeBackTargets = new List<(ISymbol Array, ISymbol Copy)>();
            foreach (var assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    || assignment.Parent is not ExpressionStatementSyntax
                    || assignment.Left is not ElementAccessExpressionSyntax target
                    || target.Expression is not IdentifierNameSyntax array
                    || SymbolHelper.GetBoundSymbol(model, array) is not { } arraySymbol
                    || !arrays.Contains(arraySymbol)
                    || assignment.Right is not IdentifierNameSyntax copy
                    || SymbolHelper.GetBoundSymbol(model, copy) is not { } copySymbol
                    || !aliasRoot.ContainsKey(copySymbol)) continue;
                writeBackTargets.Add((arraySymbol, copySymbol));
            }
            var writeBackCopies = new HashSet<ISymbol>(writeBackTargets.Select(target => target.Copy),
                SymbolEqualityComparer.Default);
            var membersByCopy = new Dictionary<ISymbol, Dictionary<IFieldSymbol, MemberAccessExpressionSyntax>>(
                SymbolEqualityComparer.Default);
            foreach (var copy in aliasRoot.Keys)
                membersByCopy[copy] = new Dictionary<IFieldSymbol, MemberAccessExpressionSyntax>(
                    SymbolEqualityComparer.Default);
            foreach (var member in body.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                if (member.Expression is not IdentifierNameSyntax owner
                    || SymbolHelper.GetBoundSymbol(model, owner) is not { } ownerSymbol
                    || !membersByCopy.TryGetValue(ownerSymbol, out var memberFields)
                    || SymbolHelper.GetBoundSymbol(model, member) is not IFieldSymbol field) continue;
                if (!memberFields.ContainsKey(field)) memberFields[field] = member;
            }
            foreach (var rootSymbol in rootSymbols)
            {
                var groupSymbols = new List<ISymbol> { rootSymbol };
                foreach (var variable in declarators)
                {
                    if (declaratorSymbols[variable] is not { } candidate || SymbolEqualityComparer.Default.Equals(candidate, rootSymbol)) continue;
                    if (aliasRoot.TryGetValue(candidate, out var aliasOwner)
                        && SymbolEqualityComparer.Default.Equals(aliasOwner, rootSymbol))
                        groupSymbols.Add(candidate);
                }
                var groupFields = new Dictionary<IFieldSymbol, (IFieldSymbol Symbol, SyntaxNode Origin)>(
                    SymbolEqualityComparer.Default);
                foreach (var groupSymbol in groupSymbols)
                foreach (var pair in membersByCopy[groupSymbol])
                    if (!groupFields.ContainsKey(pair.Key)
                        && SymbolHelper.GetBoundSymbol(model, pair.Value) is IFieldSymbol field)
                        groupFields[pair.Key] = (field, pair.Value);
                var rootVariable = declarators.First(variable =>
                    SymbolEqualityComparer.Default.Equals(declaratorSymbols[variable], rootSymbol));
                var rootArray = ((ElementAccessExpressionSyntax)rootVariable.Initializer!.Value).Expression
                    as IdentifierNameSyntax;
                var rootArraySymbol = rootArray == null ? null : SymbolHelper.GetBoundSymbol(model, rootArray);
                bool requiresWholeStructCommit = writeBackTargets.Any(writeBack =>
                    groupSymbols.Contains(writeBack.Copy, SymbolEqualityComparer.Default)
                    && (!SymbolEqualityComparer.Default.Equals(writeBack.Copy, rootSymbol)
                        || !SymbolEqualityComparer.Default.Equals(writeBack.Array, rootArraySymbol)));
                if (requiresWholeStructCommit)
                {
                    var originalVariable = SourceSyntax.Original(model, rootVariable) as VariableDeclaratorSyntax;
                    var rootLocal = originalVariable != null
                        ? model.GetDeclaredSymbol(originalVariable) as ILocalSymbol : null;
                    if (rootLocal?.Type is INamedTypeSymbol rootType)
                    {
                        foreach (var field in rootType.GetMembers().OfType<IFieldSymbol>()
                            .Where(field => !field.IsStatic && !field.IsConst && !field.IsImplicitlyDeclared))
                        {
                            if (groupFields.ContainsKey(field)) continue;
                            SyntaxNode? fieldOrigin = field.DeclaringSyntaxReferences
                                .Select(reference => reference.GetSyntax())
                                .OfType<VariableDeclaratorSyntax>()
                                .Select(variable => (SyntaxNode?)(variable.Parent as VariableDeclarationSyntax)?.Type)
                                .FirstOrDefault(origin => origin != null)
                                ?? (SyntaxNode?)originalVariable ?? rootVariable;
                            groupFields[field] = (field, fieldOrigin);
                        }
                    }
                }
                foreach (var copySymbol in groupSymbols)
                {
                    var slots = new List<(IFieldSymbol Symbol, string Name, bool Written, SyntaxNode Origin)>();
                    foreach (var sourceField in groupFields.Values)
                    {
                        var field = sourceField.Symbol;
                        var members = membersByCopy[copySymbol];
                        bool written = writeBackCopies.Contains(copySymbol)
                            || members.TryGetValue(field, out var member) && IsWrittenField(member);
                        var originalVariable = declarators.FirstOrDefault(variable =>
                            SymbolEqualityComparer.Default.Equals(declaratorSymbols[variable], copySymbol));
                        string sourceCopyName = originalVariable == null
                            ? copySymbol.Name
                            : (SourceSyntax.Original(model, originalVariable) as VariableDeclaratorSyntax)
                                ?.Identifier.ValueText ?? copySymbol.Name;
                        string baseName = $"__ej_copy_{sourceCopyName}_{field.Name}";
                        string localName = baseName;
                        for (int suffix = 2; !usedCopyNames.Add(localName); suffix++)
                            localName = $"{baseName}_{suffix}";
                        slots.Add((field, localName, written, sourceField.Origin));
                    }
                    fields[copySymbol] = slots;
                    var copyNames = new Dictionary<IFieldSymbol, string>(SymbolEqualityComparer.Default);
                    foreach (var slot in slots) copyNames[slot.Symbol] = slot.Name;
                    copies[copySymbol] = copyNames;
                }
            }
            var writtenFields = fields.ToDictionary(copy => copy.Key,
                copy => copy.Value.Where(slot => slot.Written).Select(slot => slot.Symbol).ToList(),
                SymbolEqualityComparer.Default);
            var rewrite = new ComponentFieldRewriter(model, copies, writtenFields);
            var output = new List<StatementSyntax>();
            foreach (var statement in statements)
            {
                if (statement is LocalDeclarationStatementSyntax declaration
                    && declaration.Declaration.Variables.Any(variable =>
                        declaratorSymbols.TryGetValue(variable, out var symbol) && symbol != null && fields.ContainsKey(symbol)))
                {
                    var remaining = new List<VariableDeclaratorSyntax>();
                    foreach (var variable in declaration.Declaration.Variables)
                    {
                        var declaredSymbol = declaratorSymbols.TryGetValue(variable, out var known) ? known : null;
                        if (declaredSymbol == null || !fields.TryGetValue(declaredSymbol, out var slots))
                        {
                            remaining.Add(variable);
                            continue;
                        }
                        if (rootSet.Contains(declaredSymbol))
                        {
                            var read = variable.Initializer!.Value;
                            foreach (var slot in slots)
                            {
                                var access = SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                                    read, SyntaxFactory.IdentifierName(slot.Symbol.Name));
                                AddSlotDeclaration(output, slot.Symbol, slot.Name, slot.Origin,
                                    SourceSyntax.WithOrigin(access, slot.Origin));
                            }
                        }
                        else if (aliasSource.TryGetValue(declaredSymbol, out var sourceSymbol)
                            && copies.TryGetValue(sourceSymbol, out var sourceCopies))
                        {
                            foreach (var slot in slots)
                            {
                                var sourceSlot = sourceCopies[slot.Symbol];
                                AddSlotDeclaration(output, slot.Symbol, slot.Name, slot.Origin,
                                    SyntaxFactory.IdentifierName(sourceSlot));
                            }
                        }
                    }
                    if (remaining.Count != 0)
                        output.Add((StatementSyntax)rewrite.Visit(declaration.WithDeclaration(
                            declaration.Declaration.WithVariables(SyntaxFactory.SeparatedList(remaining))))!);
                }
                else output.Add((StatementSyntax)rewrite.Visit(statement)!);
            }
            return SyntaxFactory.Block(output);
        }

        private static void AddSlotDeclaration(List<StatementSyntax> output, IFieldSymbol field, string name,
            SyntaxNode origin, ExpressionSyntax initializer)
        {
            var state = SyntaxFactory.VariableDeclaration(
                SourceSyntax.WithOrigin(SyntaxFactory.ParseTypeName(field.Type.ToDisplayString(
                    SymbolDisplayFormat.FullyQualifiedFormat)), origin))
                .AddVariables(SyntaxFactory.VariableDeclarator(name)
                    .WithInitializer(SyntaxFactory.EqualsValueClause(initializer)));
            output.Add(SyntaxFactory.LocalDeclarationStatement(state));
        }

        private static bool IsWrittenField(MemberAccessExpressionSyntax member)
        {
            ExpressionSyntax target = member;
            while (target.Parent is MemberAccessExpressionSyntax parent) target = parent;
            return target.Parent is AssignmentExpressionSyntax assignment && assignment.Left == target
                || target.Parent is PrefixUnaryExpressionSyntax prefix && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                || target.Parent is PostfixUnaryExpressionSyntax;
        }

        private static List<StatementSyntax> FlattenBlockStatements(BlockSyntax block)
            => block.Statements.SelectMany(statement => statement is BlockSyntax nested
                ? FlattenBlockStatements(nested) : new List<StatementSyntax> { statement }).ToList();


        // IJobChunk Auto-SIMD: Generate SIMD Code

        /// <summary>
        /// 生成 IJobChunk 的 Register-Level SIMD Execute 函数体。
        /// 流程：
        /// 1. 生成 C++ prelude（NativeArrayView 局部视图）
        /// 2. 生成外层 batch loop（for autosimdOffset; autosimdIndex = autosimdLaneBase + autosimdOffset）
        /// 3. SimdControlFlowGenerator on 修改后的 body（无 for-loop 头）
        /// 4. 标量 remainder 循环
        /// </summary>
        private static bool TryCollectStagedChunkWrites(SimdChunkModel chunkModel, ReturnStatementSyntax lastReturn,
            SemanticModel semanticModel, out List<SimdStagedChunkWrite> stagedWrites)
        {
            stagedWrites = new List<SimdStagedChunkWrite>();
            var stagedColumns = new HashSet<SimdChunkColumn>(chunkModel.Accesses
                .Where(access => access.IsWritten && access.Syntax.SpanStart < lastReturn.SpanStart)
                .Select(access => access.Column));
            var writes = chunkModel.Accesses
                .Where(access => access.IsWritten
                    && (access.Syntax.SpanStart < lastReturn.SpanStart
                        || stagedColumns.Contains(access.Column))).ToList();
            var counter = semanticModel.GetDeclaredSymbol(chunkModel.Loop.Declaration!.Variables[0]);
            int ordinal = 0;
            foreach (var write in writes)
            {
                if (write.IndexOffset != 0) return false;
                if (write.Syntax.ArgumentList.Arguments.Count != 1
                    || write.Syntax.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax indexId
                    || !SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(indexId).Symbol, counter))
                    return false;
                string variableName = $"__autosimd_staged_chunk_write_{ordinal}";
                string maskName = $"__autosimd_staged_chunk_write_mask_{ordinal}";
                var wholeAssignment = write.Syntax.Parent as AssignmentExpressionSyntax;
                bool isUnaryWrite = write.Syntax.Parent is PostfixUnaryExpressionSyntax postfix
                    && ReferenceEquals(postfix.Operand, write.Syntax)
                    && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                    || write.Syntax.Parent is PrefixUnaryExpressionSyntax prefix
                    && ReferenceEquals(prefix.Operand, write.Syntax)
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression));
                if ((wholeAssignment != null && ReferenceEquals(wholeAssignment.Left, write.Syntax)) || isUnaryWrite)
                {
                    string elementType = semanticModel.GetTypeInfo(write.Syntax).Type?.SpecialType switch
                    {
                        SpecialType.System_Int32 => "int",
                        SpecialType.System_UInt32 => "unsigned int",
                        SpecialType.System_Single => "float",
                        SpecialType.System_Double => "double",
                        SpecialType.System_Byte => "unsigned char",
                        SpecialType.System_SByte => "signed char",
                        SpecialType.System_Int16 => "short",
                        SpecialType.System_UInt16 or SpecialType.System_Char => "unsigned short",
                        SpecialType.System_Boolean => "bool",
                        _ => ""
                    };
                    bool perLaneStruct = false;
                    if (elementType.Length == 0
                        && write.Fields.Count == 0
                        && wholeAssignment != null
                        && wholeAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        && semanticModel.GetTypeInfo(write.Syntax).Type is INamedTypeSymbol targetElementType
                        && targetElementType.TypeKind == TypeKind.Struct
                        && semanticModel.GetTypeInfo(wholeAssignment.Right).Type is INamedTypeSymbol sourceElementType
                        && SymbolEqualityComparer.Default.Equals(targetElementType, sourceElementType)
                        && wholeAssignment.Right is ElementAccessExpressionSyntax sourceElement
                        && sourceElement.Expression is IdentifierNameSyntax sourceId
                        && sourceElement.ArgumentList.Arguments.Count == 1
                        && chunkModel.Accesses.Any(access => ReferenceEquals(access.Syntax, sourceElement)))
                    {
                        elementType = NativeTranspiler.MapCSharpTypeToCpp(targetElementType);
                        perLaneStruct = elementType.Length != 0;
                    }
                    if (write.Fields.Count != 0
                        || elementType.Length == 0)
                        return false;
                    if (wholeAssignment != null)
                    {
                        string compoundOp = wholeAssignment.OperatorToken.Text;
                        if (!SimdStagedLoopWriteCollector.IsAllowedStagedCompound(elementType, compoundOp))
                            return false;
                    }
                    if (perLaneStruct)
                    {
                        foreach (var access in chunkModel.Accesses)
                        {
                            if (ReferenceEquals(access, write) || access.Syntax.SpanStart <= write.Syntax.SpanStart) continue;
                            if (!ReferenceEquals(access.Column, write.Column)) continue;
                            return false;
                        }
                    }
                    foreach (var access in chunkModel.Accesses)
                    {
                        if (perLaneStruct) break;
                        if (ReferenceEquals(access, write) || access.Syntax.SpanStart <= write.Syntax.SpanStart) continue;
                        if (!ReferenceEquals(access.Column, write.Column)) continue;
                        if (access.IsWritten)
                        {
                            if (!writes.Any(other => ReferenceEquals(other.Syntax, access.Syntax))) return false;
                            continue;
                        }
                        if (access.IndexOffset != 0) return false;
                        if (access.Syntax.ArgumentList.Arguments.Count != 1
                            || access.Syntax.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax laterIndex
                            || !SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(laterIndex).Symbol, counter)
                            || access.Syntax.Parent is ElementAccessExpressionSyntax)
                            return false;
                    }
                    stagedWrites.Add(new SimdStagedChunkWrite(write.Syntax, write.Column.Name, "", elementType,
                        variableName, maskName, perLaneStruct,
                        elementType is "float" or "double" ? elementType : "int"));
                    ordinal++;
                    continue;
                }
                if (write.Syntax.Parent is not MemberAccessExpressionSyntax member
                    || !ReferenceEquals(member.Expression, write.Syntax))
                    return false;
                string fieldName = member.Name.Identifier.Text;
                if (write.Fields.Count > 1
                    || write.Fields.Count == 1 && write.Fields[0].Name != fieldName)
                    return false;
                AssignmentExpressionSyntax? fieldAssignment = null;
                string fieldOp;
                if (member.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, member))
                {
                    fieldAssignment = assignment;
                    fieldOp = assignment.OperatorToken.Text;
                }
                else if (member.Parent is PrefixUnaryExpressionSyntax fieldPrefix
                    && ReferenceEquals(fieldPrefix.Operand, member)
                    && fieldPrefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                    fieldOp = fieldPrefix.Kind() == SyntaxKind.PreIncrementExpression ? "+=" : "-=";
                else if (member.Parent is PostfixUnaryExpressionSyntax fieldPostfix
                    && ReferenceEquals(fieldPostfix.Operand, member)
                    && fieldPostfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    fieldOp = fieldPostfix.Kind() == SyntaxKind.PostIncrementExpression ? "+=" : "-=";
                else
                    return false;
                if (semanticModel.GetTypeInfo(write.Syntax).Type is not INamedTypeSymbol receiverType)
                    return false;
                var field = receiverType.GetMembers(fieldName).OfType<IFieldSymbol>().FirstOrDefault();
                string fieldType = field == null ? "" : NativeTranspiler.MapCSharpTypeToCpp(field.Type);
                bool perLaneStructField = false;
                if (fieldType is not ("int" or "float" or "double" or "unsigned int"
                    or "unsigned char" or "signed char" or "short" or "unsigned short" or "bool"))
                {
                    if (fieldAssignment == null || fieldOp != "=") return false;
                    if (field == null
                        || field.Type is not INamedTypeSymbol fieldStructType
                        || fieldStructType.TypeKind != TypeKind.Struct
                        || fieldStructType.SpecialType != SpecialType.None
                        || fieldAssignment.Right is not MemberAccessExpressionSyntax sourceMember
                        || sourceMember.Expression is not ElementAccessExpressionSyntax sourceElement
                        || sourceElement.Expression is not IdentifierNameSyntax
                        || sourceElement.ArgumentList.Arguments.Count != 1
                        || semanticModel.GetTypeInfo(sourceMember.Expression).Type is not INamedTypeSymbol sourceReceiverType
                        || !SymbolEqualityComparer.Default.Equals(sourceReceiverType, receiverType)
                        || semanticModel.GetSymbolInfo(sourceMember).Symbol is not IFieldSymbol sourceField
                        || !SymbolEqualityComparer.Default.Equals(sourceField.Type, field.Type)
                        || fieldType.Length == 0)
                        return false;
                    perLaneStructField = true;
                }
                else if (!SimdStagedLoopWriteCollector.IsAllowedStagedFieldCompound(fieldType, fieldOp))
                    return false;
                foreach (var access in chunkModel.Accesses)
                {
                    if (ReferenceEquals(access, write) || access.Syntax.SpanStart <= write.Syntax.SpanStart) continue;
                    if (!ReferenceEquals(access.Column, write.Column)) continue;
                    if (access.Syntax.Parent is MemberAccessExpressionSyntax accessMember)
                    {
                        if (accessMember.Name.Identifier.Text == fieldName
                            && (access.IndexOffset != 0
                                || access.Syntax.ArgumentList.Arguments.Count != 1
                                || access.Syntax.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax laterId
                                || !SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(laterId).Symbol, counter)))
                            return false;
                        continue;
                    }
                    return false;
                }
                stagedWrites.Add(new SimdStagedChunkWrite(member, write.Column.Name, fieldName, fieldType,
                    variableName, maskName, perLaneStructField,
                    fieldType is "float" or "double" ? fieldType : "int"));
                ordinal++;
            }
            stagedWrites.Sort((left, right) => left.Target.SpanStart.CompareTo(right.Target.SpanStart));
            return true;
        }

        private static void AppendChunkBodySIMD(
            INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb,
            bool useFastMath, NativeTranspiler.SimdMathPrecision simdMathPrecision,
            bool allowDirectMathGuard = false)
        {
            bool usesSendEvent = JobUsesSendEvent(jobStruct, compilation);
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation,
                scalarFieldsFromContext: true);

            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) throw new InvalidOperationException("Chunk SIMD Execute requires a block body.");
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            var (chunkArrays, nativeArrayParams, entityLoopIv, modifiedBody, chunkModel, entityLoopVariable) =
                PreprocessIJobChunkAST(methodSyntax, semanticModel, jobStruct, compilation);

            void AppendScalarFallback(string reason)
            {
                AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix + reason);
                AppendAt(sb, 1, "// Scalar chunk body: preserve source control flow and semantic binding.");
                var translator = CreateChunkTranslator(semanticModel, jobStruct, compilation, useFastMath);
                translator.LowerVoidReturns("goto __entjoy_chunk_done;", markNestedAsUnsupported: false);
                sb.Append(translator.Translate(methodSyntax.Body));
            }

            JobMathGuardPlan? guardPlan = null;
            if (SystemMathCall.RequiresScalar(jobStruct, compilation))
            {
                var chunkArrayNames = new HashSet<string>(chunkArrays.Select(array => array.name), System.StringComparer.Ordinal);
                if (!allowDirectMathGuard
                    || !TryCollectChunkMathGuardPlan(methodSyntax.Body, semanticModel, jobStruct,
                        chunkArrayNames, out guardPlan))
                {
                    AppendScalarFallback("fallible math requires scalar execution");
                    return;
                }
            }

            if (entityLoopVariable == null || chunkArrays.Count == 0 || chunkModel == null || usesSendEvent)
            {
                AppendScalarFallback("chunk shape is not eligible for AutoSIMD");
                return;
            }
            bool chunkPrefixTermination = modifiedBody.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any();
            var originalReturns = methodSyntax.Body.DescendantNodes().OfType<ReturnStatementSyntax>().ToList();
            var originalLastReturn = originalReturns.LastOrDefault();
            var stagedChunkWrites = new List<SimdStagedChunkWrite>();
            if (chunkPrefixTermination && originalLastReturn != null
                && chunkModel.Accesses.Any(access => access.IsWritten
                    && access.Syntax.SpanStart < originalLastReturn.SpanStart))
            {
                if (!TryCollectStagedChunkWrites(chunkModel, originalLastReturn, semanticModel, out stagedChunkWrites))
                {
                    AppendScalarFallback("chunk early-return with preceding column writes requires transactional scalar semantics");
                    return;
                }
            }
            var vector = new StringBuilder();
            var viewDeclarations = new StringBuilder();
            foreach (var (name, elemType, compIdx) in chunkArrays)
            {
                AppendAt(viewDeclarations, 1, $"auto {NativeArrayViewAccess.View(name)} = EntJoy::Collections::NativeArrayView<{elemType}>{{ reinterpret_cast<{elemType}*>(__chunkData->requiredComponentArrays[{compIdx}]), __chunkData->entityCount }};");
            }
            AppendAt(viewDeclarations, 1, "int __entity_count = __chunkData->entityCount;");
            AppendAt(vector, 1, AutoSimdProvenance.VectorizedMarker);

            int entityStart = chunkModel.EntityStart;
            int exclusiveEndOffset = chunkModel.EntityExclusiveEndOffset;
            var newParamList = methodSyntax.ParameterList.AddParameters(
                SyntaxFactory.Parameter(SyntaxFactory.Identifier(entityLoopIv))
                    .WithType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword))));
            var fakeMethod = methodSyntax.WithParameterList(newParamList).WithBody(modifiedBody);
            var varAnalyzer = new SimdVariableAnalyzer(semanticModel, jobStruct, entityLoopIv);
            var variables = varAnalyzer.Analyze(fakeMethod);
            if (SimdVectorizability.HasNonVectorizableCall(modifiedBody, varAnalyzer, out _,
                    stagedChunkWrites.Count == 0 ? null : stagedChunkWrites))
            {
                AppendScalarFallback("chunk body contains a non-vectorizable call");
                return;
            }
            AppendAt(vector, 1, "const bool __autosimd_full_width = g_simdWidthInt == NSIMD_WIDTH;");
            if (entityStart == 0 && exclusiveEndOffset == 0)
                AppendAt(vector, 1, "int autosimdVectorEnd = __autosimd_full_width ? (__entity_count / NSIMD_WIDTH) * NSIMD_WIDTH : 0;");
            else
            {
                string tripCount = "__entity_count";
                if (exclusiveEndOffset != 0) tripCount += $" - {-exclusiveEndOffset}";
                if (entityStart > 0) tripCount += $" - {entityStart}";
                else if (entityStart < 0) tripCount += $" + {-entityStart}";
                AppendAt(vector, 1, $"int autosimdTripCount = {tripCount};");
                AppendAt(vector, 1, "if (autosimdTripCount < 0) autosimdTripCount = 0;");
                AppendAt(vector, 1, "int autosimdVectorEnd = __autosimd_full_width ? (autosimdTripCount / NSIMD_WIDTH) * NSIMD_WIDTH : 0;");
            }
            if (chunkPrefixTermination)
                AppendAt(vector, 1, "bool __autosimd_chunk_returned = false;");
            AppendAt(vector, 1, "if (autosimdVectorEnd > 0)");
            AppendAt(vector, 1, "{");
            AppendAt(vector, 2, $"simd_value<int> autosimdLaneBase = simd_value<int>::sequence({entityStart});");
            string loopCondition = chunkPrefixTermination ? " && !__autosimd_chunk_returned" : "";
            AppendAt(vector, 2, $"for (int autosimdOffset = 0; autosimdOffset < autosimdVectorEnd{loopCondition}; autosimdOffset += NSIMD_WIDTH)");
            AppendAt(vector, 2, "{");
            AppendAt(vector, 3, "simd_value<int> autosimdIndex = autosimdLaneBase + autosimdOffset;");

            var simdGen = new SimdControlFlowGenerator(
                semanticModel, jobStruct, variables, varAnalyzer,
                indexParamName: entityLoopIv,
                simdIndexVar: "autosimdIndex",
                batchOffsetVar: "autosimdOffset",
                batchLoopVar: "",
                nativeArrayParams: nativeArrayParams,
                simdMathPrecision: simdMathPrecision,
                useNativeArrayViews: true,
                rejectUnsupportedCalls: true,
                chunkPrefixTermination: chunkPrefixTermination,
                stagedChunkWrites: stagedChunkWrites.Count == 0 ? null : stagedChunkWrites);

            string simdBody = simdGen.Generate(modifiedBody);
            if (string.IsNullOrWhiteSpace(simdBody) || simdBody.Contains(UnsupportedMarkers.Prefix))
            {
                AppendScalarFallback("chunk control-flow lowering produced unsupported markers");
                return;
            }
            foreach (var line in simdBody.Split('\n'))
                if (!string.IsNullOrWhiteSpace(line))
                    AppendAt(vector, 3, $"{line.TrimEnd()}");
            if (chunkPrefixTermination)
            {
                string returnedMask = simdGen.ReturnedMaskVariable;
                if (!string.IsNullOrEmpty(returnedMask))
                    AppendAt(vector, 3, $"if ({returnedMask}.any_true()) {{ __autosimd_chunk_returned = true; break; }}");
            }

            AppendAt(vector, 2, "__simd_exit: ;");
            AppendAt(vector, 2, "}");
            AppendAt(vector, 1, "}");

            if (chunkPrefixTermination)
            {
                var remainderBuilder = new StringBuilder();
                GenerateChunkFunctionRemainder(jobStruct, compilation, remainderBuilder, useFastMath, chunkArrays,
                    entityLoopVariable, entityStart);
                AppendAt(vector, 1, "if (!__autosimd_chunk_returned)");
                AppendAt(vector, 1, "{");
                vector.Append(CodeIndent.Shift(remainderBuilder.ToString(), 1));
                AppendAt(vector, 1, "}");
            }
            else
                GenerateChunkFunctionRemainder(jobStruct, compilation, vector, useFastMath, chunkArrays, entityLoopVariable, entityStart);
            if (vector.ToString().Contains(UnsupportedMarkers.Prefix))
                AppendScalarFallback("chunk lowering emitted unsupported markers");
            else if (guardPlan is { HasGuards: true })
            {
                sb.Append(viewDeclarations);
                AppendJobMathGuard(sb, guardPlan);
                AppendAt(sb, 1, $"if ({JobMathGuardCondition(guardPlan)})");
                AppendAt(sb, 1, "{");
                sb.Append(CodeIndent.Shift(vector.ToString(), 1));
                AppendAt(sb, 1, "}");
                AppendAt(sb, 1, "else");
                AppendAt(sb, 1, "{");
                var fallback = new StringBuilder();
                AppendChunkBodyStandard(jobStruct, compilation, fallback, useFastMath);
                sb.Append(CodeIndent.Shift(fallback.ToString(), 1));
                AppendAt(sb, 1, "}");
            }
            else
            {
                sb.Append(viewDeclarations);
                sb.Append(vector);
            }
        }
        /// <summary>
        /// 生成 IJobChunk SIMD 的 scalar remainder 循环。
        /// 复用 CppChunkStatementTranslator 的标量输出，仅修改实体循环起始值为 autosimdVectorEnd。
        /// </summary>
        private static void GenerateChunkFunctionRemainder(
            INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb,
            bool useFastMath,
            List<(string name, string elemType, int compIndex)> chunkArrays,
            ILocalSymbol entityLoopVariable, int entityStart)
        {
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return;
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation);
            var sharedTypes = CollectSharedComponentTypes(jobStruct, compilation);
            var translator = new CppChunkStatementTranslator(semanticModel, jobStruct, requiredTypes, sharedTypes, useFastMath);
            string remainderStart = entityStart == 0 ? "autosimdVectorEnd"
                : $"{entityStart} + autosimdVectorEnd";
            var entityLoop = methodSyntax.Body.DescendantNodes().OfType<ForStatementSyntax>()
                .FirstOrDefault(loop => loop.Declaration?.Variables.Count == 1
                    && SymbolEqualityComparer.Default.Equals(
                        semanticModel.GetDeclaredSymbol(loop.Declaration.Variables[0]), entityLoopVariable));
            if (entityLoop == null
                || semanticModel.GetDeclaredSymbol(entityLoop.Declaration!.Variables[0]) is not ILocalSymbol loopVariable)
                return;
            string remainder = translator.TranslateRemainder(methodSyntax.Body, loopVariable,
                remainderStart, "__entity_count");
            sb.Append(CodeIndent.Shift(remainder, 1));
        }
    }
}
