using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer.Common
{
    internal sealed class SimdMemoryAccess
    {
        public SimdMemoryAccess(ISymbol storage, ElementAccessExpressionSyntax syntax, ExpressionSyntax index,
            bool isRead, bool isWritten, bool isExactCounter, bool isInjective, string? indexText, ITypeSymbol? elementType)
        {
            Storage = storage;
            Syntax = syntax;
            Index = index;
            IsRead = isRead;
            IsWritten = isWritten;
            IsExactCounter = isExactCounter;
            IsInjective = isInjective;
            IndexText = indexText;
            ElementType = elementType;
        }

        public ISymbol Storage { get; }
        public ElementAccessExpressionSyntax Syntax { get; }
        public ExpressionSyntax Index { get; }
        public bool IsRead { get; }
        public bool IsWritten { get; }
        public bool IsExactCounter { get; }
        public bool IsInjective { get; }
        public string? IndexText { get; }
        public ITypeSymbol? ElementType { get; }
    }

    internal sealed class SimdBufferFacts
    {
        public SimdBufferFacts(ISymbol storage, bool isRead, bool isWritten, bool exact, bool consistent, string? indexText,
            IReadOnlyList<SimdMemoryAccess> accesses, ITypeSymbol? elementType)
        {
            Storage = storage;
            IsRead = isRead;
            IsWritten = isWritten;
            Exact = exact;
            Consistent = consistent;
            IndexText = indexText;
            Accesses = accesses;
            ElementType = elementType;
        }

        public ISymbol Storage { get; }
        public string Name => Storage.Name;
        public bool IsRead { get; }
        public bool IsWritten { get; }
        public bool Exact { get; }
        public bool Consistent { get; }
        public string? IndexText { get; }
        public IReadOnlyList<SimdMemoryAccess> Accesses { get; }
        public ITypeSymbol? ElementType { get; }
    }

    internal sealed class SimdAliasGuard
    {
        public SimdAliasGuard(SimdBufferFacts left, SimdBufferFacts right, bool sameViewSafe)
        {
            Left = left;
            Right = right;
            SameViewSafe = sameViewSafe;
        }

        public SimdBufferFacts Left { get; }
        public SimdBufferFacts Right { get; }
        public bool SameViewSafe { get; }
    }

    /// <summary>
    /// Source-level facts for one data-parallel loop. The model records reads/writes, storage identity,
    /// index relations and the guard obligation for each buffer pair; emitters only encode the facts.
    /// </summary>
    internal sealed class SimdLoopModel
    {
        private SimdLoopModel(ForStatementSyntax loop, string counter, IntForLoop range,
            IReadOnlyList<SimdBufferFacts> buffers, IReadOnlyList<SimdAliasGuard> aliasGuards)
        {
            Loop = loop;
            Counter = counter;
            Range = range;
            Buffers = buffers;
            AliasGuards = aliasGuards;
        }

        public ForStatementSyntax Loop { get; }
        public string Counter { get; }
        public IntForLoop Range { get; }
        public IReadOnlyList<SimdBufferFacts> Buffers { get; }
        public IReadOnlyList<SimdAliasGuard> AliasGuards { get; }

        public static SimdLoopModel? AnalyzeSole(BlockSyntax body, SemanticModel model, bool requireSameIndex = false)
            => body.Statements.Count == 1 && body.Statements[0] is ForStatementSyntax loop
                ? Analyze(loop, model, requireSameIndex) : null;

        public static SimdLoopModel? Analyze(ForStatementSyntax loop, SemanticModel model, bool requireSameIndex = false)
        {
            if (!IntForLoop.TryAnalyze(loop, model, out var info)
                || info.Step != 1 || info.Comparison != SyntaxKind.LessThanExpression
                || model.GetTypeInfo(info.Bound).ConvertedType?.SpecialType != SpecialType.System_Int32
                || !IsUniformScalarExpression(info.Start, model) || !IsUniformScalarExpression(info.Bound, model))
                return null;
            var variable = loop.Declaration!.Variables[0];
            var counter = model.GetDeclaredSymbol(variable);
            if (!TryAnalyzeLoopBody(loop.Statement, counter, model, requireSameIndex, out var buffers, out var guards))
                return null;
            return new SimdLoopModel(loop, variable.Identifier.ValueText, info, buffers, guards);
        }

        /// <summary>
        /// Static straight-line loops can have a non-unit step or a literal start outside the general
        /// data-parallel shape. Their guard pairs still come from the same storage/index facts.
        /// </summary>
        public static IReadOnlyList<SimdAliasGuard> AnalyzeStaticAliases(ForStatementSyntax loop,
            ISymbol counter, SemanticModel model, IReadOnlyList<ISymbol> arrayParameters)
        {
            var parameterSet = new HashSet<ISymbol>(arrayParameters, SymbolEqualityComparer.Default);
            var indexTexts = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            foreach (var parameter in arrayParameters)
            {
                bool consistent = true;
                string? indexText = null;
                foreach (var identifier in loop.Statement.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, parameter))
                        continue;
                    if (identifier.Parent is not ElementAccessExpressionSyntax access || access.Expression != identifier
                        || access.ArgumentList.Arguments.Count != 1)
                    {
                        consistent = false;
                        break;
                    }
                    var index = SimdIndexExpression.Unwrap(access.ArgumentList.Arguments[0].Expression);
                    if (!SimdIndexExpression.IsInjectiveCounterIndex(index, counter, model, out var text))
                    {
                        consistent = false;
                        break;
                    }
                    if (indexText == null) indexText = text;
                    else if (indexText != text)
                    {
                        consistent = false;
                        break;
                    }
                }
                if (consistent && indexText != null) indexTexts[parameter] = indexText;
            }

            var written = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            void MarkWritten(ExpressionSyntax target)
            {
                foreach (var identifier in target.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    var symbol = model.GetSymbolInfo(identifier).Symbol;
                    if (symbol != null && parameterSet.Contains(symbol)) written.Add(symbol);
                }
            }
            foreach (var node in loop.Statement.DescendantNodes())
            {
                if (node is AssignmentExpressionSyntax assignment) MarkWritten(assignment.Left);
                else if (node is PrefixUnaryExpressionSyntax prefix
                    && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                    MarkWritten(prefix.Operand);
                else if (node is PostfixUnaryExpressionSyntax postfix
                    && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    MarkWritten(postfix.Operand);
            }
            foreach (var argument in loop.Statement.DescendantNodes().OfType<ArgumentSyntax>()
                .Where(argument => argument.RefOrOutKeyword.RawKind != 0))
                MarkWritten(argument.Expression);

            var guards = new List<SimdAliasGuard>();
            for (int i = 0; i < arrayParameters.Count; i++)
            for (int j = i + 1; j < arrayParameters.Count; j++)
            {
                if (!written.Contains(arrayParameters[i]) && !written.Contains(arrayParameters[j])) continue;
                bool sameView = indexTexts.TryGetValue(arrayParameters[i], out var leftIndex)
                    && indexTexts.TryGetValue(arrayParameters[j], out var rightIndex)
                    && leftIndex == rightIndex
                    && SymbolEqualityComparer.Default.Equals(ElementType(arrayParameters[i]), ElementType(arrayParameters[j]));
                guards.Add(new SimdAliasGuard(BufferStub(arrayParameters[i]), BufferStub(arrayParameters[j]), sameView));
            }
            return guards;
        }

        private static SimdBufferFacts BufferStub(ISymbol storage)
            => new(storage, false, false, false, false, null, new List<SimdMemoryAccess>(), ElementType(storage));

        private static bool IsUniformScalarExpression(ExpressionSyntax expr, SemanticModel model)
        {
            if (model.GetConstantValue(expr).HasValue) return true;
            switch (expr)
            {
                case ParenthesizedExpressionSyntax paren:
                    return IsUniformScalarExpression(paren.Expression, model);
                case CastExpressionSyntax cast:
                    return IsBuiltIn(cast, model) && IsUniformScalarExpression(cast.Expression, model);
                case IdentifierNameSyntax id:
                    return model.GetSymbolInfo(id).Symbol is IParameterSymbol { RefKind: RefKind.None }
                        or IFieldSymbol { IsVolatile: false } or ILocalSymbol { RefKind: RefKind.None };
                case BinaryExpressionSyntax bin:
                    return IsBuiltIn(bin, model)
                        && IsUniformScalarExpression(bin.Left, model) && IsUniformScalarExpression(bin.Right, model);
                case PrefixUnaryExpressionSyntax unary when unary.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression or SyntaxKind.LogicalNotExpression:
                    return IsBuiltIn(unary, model) && IsUniformScalarExpression(unary.Operand, model);
                default:
                    return false;
            }
        }

        private static bool IsBuiltIn(ExpressionSyntax expression, SemanticModel model)
            => model.GetSymbolInfo(expression).Symbol is not IMethodSymbol { MethodKind: not MethodKind.BuiltinOperator };

        private static bool TryAnalyzeLoopBody(StatementSyntax body, ISymbol counter, SemanticModel model,
            bool requireSameIndex, out IReadOnlyList<SimdBufferFacts> buffers, out IReadOnlyList<SimdAliasGuard> guards)
        {
            buffers = new List<SimdBufferFacts>();
            guards = new List<SimdAliasGuard>();
            var aliasGuards = new List<SimdAliasGuard>();
            var innerLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var declaration in body.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>())
                foreach (var variable in declaration.Variables)
                    if (model.GetDeclaredSymbol(variable) is ILocalSymbol symbol)
                        innerLocals.Add(symbol);
            foreach (var switchStmt in body.DescendantNodesAndSelf().OfType<SwitchStatementSyntax>())
            {
                var selectorType = model.GetTypeInfo(switchStmt.Expression).Type;
                if (!IsSupportedLoopSwitchExpression(switchStmt.Expression, selectorType, model)) return false;
                foreach (var section in switchStmt.Sections)
                {
                    foreach (var label in section.Labels)
                    {
                        if (label is CaseSwitchLabelSyntax caseLabel)
                        {
                            if (!model.GetConstantValue(caseLabel.Value).HasValue) return false;
                        }
                        else if (label is DefaultSwitchLabelSyntax)
                        {
                        }
                        else if (label is CasePatternSwitchLabelSyntax patternLabel)
                        {
                            if (!IsSupportedSwitchPattern(patternLabel.Pattern, model, selectorType)) return false;
                        }
                        else return false;
                    }
                }
            }

            var accesses = new Dictionary<ISymbol, List<SimdMemoryAccess>>(SymbolEqualityComparer.Default);
            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case BreakStatementSyntax breakStatement:
                        if (!IsSwitchBreak(breakStatement)) return false;
                        break;
                    case ContinueStatementSyntax continueStatement:
                        if (HasInnerLoopAncestor(continueStatement, body)) return false;
                        break;
                    case ReturnStatementSyntax returnStatement:
                        if (returnStatement.Expression != null) return false;
                        break;
                    case ThrowStatementSyntax:
                    case GotoStatementSyntax:
                    case RefExpressionSyntax:
                    case ArgumentSyntax argument when argument.RefOrOutKeyword.RawKind != 0:
                    case PrefixUnaryExpressionSyntax address when address.IsKind(SyntaxKind.AddressOfExpression):
                        return false;
                }
                if (node is InvocationExpressionSyntax invocation && !IsPureMathCall(invocation, model)) return false;
                var target = MutationTarget(node);
                if (target != null && !IsLaneLocalTarget(target, innerLocals, model)) return false;
                if (node is not ElementAccessExpressionSyntax access) continue;
                if (access.ArgumentList.Arguments.Count != 1 || access.Expression is not IdentifierNameSyntax
                    || model.GetSymbolInfo(access.Expression).Symbol is not { } accessSymbol)
                    return false;
                var buffer = NativeArrayBufferSymbol(accessSymbol, model);
                if (!IsArray(buffer)) return false;
                var index = SimdIndexExpression.Unwrap(access.ArgumentList.Arguments[0].Expression);
                bool injective = SimdIndexExpression.IsInjectiveCounterIndex(index, counter, model, out var indexText);
                bool exact = SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(index).Symbol, counter);
                ExpressionSyntax destination = access;
                while (destination.Parent is ParenthesizedExpressionSyntax parens) destination = parens;
                bool written = MutationTarget(destination.Parent) == access;
                bool simpleWrite = written && destination.Parent is AssignmentExpressionSyntax initializer
                    && initializer.IsKind(SyntaxKind.SimpleAssignmentExpression);
                bool read = !simpleWrite;
                if (!accesses.TryGetValue(buffer, out var list))
                {
                    list = new List<SimdMemoryAccess>();
                    accesses[buffer] = list;
                }
                list.Add(new SimdMemoryAccess(buffer, access, index, read, written, exact, injective,
                    injective ? indexText : null, ElementType(buffer)));
            }

            var analyzed = new List<SimdBufferFacts>();
            foreach (var pair in accesses)
            {
                var storage = pair.Key;
                var list = pair.Value;
                bool written = list.Any(item => item.IsWritten);
                bool read = list.Any(item => item.IsRead);
                bool exact = list.All(item => item.IsExactCounter);
                bool consistent = list.Count > 0 && list.All(item => item.IsInjective)
                    && list.Skip(1).All(item => item.IndexText == list[0].IndexText);
                analyzed.Add(new SimdBufferFacts(storage, read, written, exact, consistent,
                    consistent ? list[0].IndexText : null, list, ElementType(storage)));
            }

            for (int i = 0; i < analyzed.Count; i++)
            {
                var buffer = analyzed[i];
                bool eligible = requireSameIndex ? buffer.Exact : buffer.Consistent;
                if (!eligible && (buffer.IsWritten || requireSameIndex)) return false;
                for (int j = 0; j < i; j++)
                {
                    var other = analyzed[j];
                    if (!buffer.IsWritten && !other.IsWritten) continue;
                    bool sameView = buffer.Consistent && other.Consistent
                        && buffer.IndexText != null && buffer.IndexText == other.IndexText
                        && SymbolEqualityComparer.Default.Equals(buffer.ElementType, other.ElementType);
                    aliasGuards.Add(new SimdAliasGuard(buffer, other, sameView));
                }
            }
            buffers = analyzed;
            guards = aliasGuards;
            return true;
        }

        private static bool IsSupportedLoopSwitchExpression(ExpressionSyntax expression, ITypeSymbol? selectorType,
            SemanticModel model)
        {
            if (!IsSupportedSwitchSelectorType(selectorType)) return false;
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is InvocationExpressionSyntax or AssignmentExpressionSyntax or LambdaExpressionSyntax
                    or AwaitExpressionSyntax or ThrowExpressionSyntax or RefExpressionSyntax)
                    return false;
                if (node is IdentifierNameSyntax identifier
                    && model.GetSymbolInfo(identifier).Symbol is not (IFieldSymbol or IParameterSymbol or ILocalSymbol))
                    return false;
            }
            return true;
        }

        private static bool IsSupportedSwitchSelectorType(ITypeSymbol? type)
        {
            if (type == null) return false;
            if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
                type = enumType.EnumUnderlyingType;
            return type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char;
        }

        private static bool IsSupportedSwitchPattern(PatternSyntax pattern, SemanticModel model, ITypeSymbol? selectorType)
        {
            if (pattern is ConstantPatternSyntax constant)
                return model.GetConstantValue(constant.Expression).HasValue;
            if (pattern is RelationalPatternSyntax relational
                && relational.OperatorToken.Text is "<" or "<=" or ">" or ">=" or "==" or "!=")
                return model.GetConstantValue(relational.Expression).HasValue;
            if (pattern is TypePatternSyntax typePattern)
            {
                var patternType = model.GetTypeInfo(typePattern.Type).Type;
                return selectorType != null && patternType != null
                    && (SymbolEqualityComparer.Default.Equals(patternType, selectorType)
                        || patternType.SpecialType == SpecialType.System_Object);
            }
            if (pattern is DeclarationPatternSyntax declaration)
                return selectorType != null
                    && declaration.Designation is SingleVariableDesignationSyntax or DiscardDesignationSyntax
                    && model.GetTypeInfo(declaration.Type).Type is { } declaredType
                    && SymbolEqualityComparer.Default.Equals(declaredType, selectorType);
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return IsSupportedSwitchPattern(parenthesized.Pattern, model, selectorType);
            if (pattern is UnaryPatternSyntax unary && unary.OperatorToken.Text == "not")
                return IsSupportedSwitchPattern(unary.Pattern, model, selectorType);
            if (pattern is BinaryPatternSyntax binary
                && binary.OperatorToken.Text is "and" or "or")
                return IsSupportedSwitchPattern(binary.Left, model, selectorType)
                    && IsSupportedSwitchPattern(binary.Right, model, selectorType);
            return false;
        }

        private static bool IsSwitchBreak(BreakStatementSyntax breakStatement)
        {
            for (var ancestor = breakStatement.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor is SwitchStatementSyntax) return true;
                if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or CommonForEachStatementSyntax)
                    return false;
            }
            return false;
        }

        private static bool HasInnerLoopAncestor(ContinueStatementSyntax continueStatement, SyntaxNode body)
        {
            for (var ancestor = continueStatement.Parent;
                ancestor != null && !ReferenceEquals(ancestor, body);
                ancestor = ancestor.Parent)
            {
                if (ancestor is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                    or CommonForEachStatementSyntax)
                    return true;
            }
            return false;
        }

        private static ExpressionSyntax? MutationTarget(SyntaxNode? node) => node switch
        {
            AssignmentExpressionSyntax assignment => SimdIndexExpression.Unwrap(assignment.Left),
            PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression
                or SyntaxKind.PreDecrementExpression => SimdIndexExpression.Unwrap(prefix.Operand),
            PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression
                or SyntaxKind.PostDecrementExpression => SimdIndexExpression.Unwrap(postfix.Operand),
            _ => null
        };

        private static bool IsLaneLocalTarget(ExpressionSyntax left, HashSet<ISymbol> innerLocals, SemanticModel model)
        {
            if (left is ElementAccessExpressionSyntax) return true;
            ExpressionSyntax receiver = left;
            while (receiver is MemberAccessExpressionSyntax member) receiver = member.Expression;
            return receiver is ElementAccessExpressionSyntax
                || receiver is IdentifierNameSyntax
                && model.GetSymbolInfo(receiver).Symbol is ILocalSymbol local && innerLocals.Contains(local);
        }

        private static bool IsArray(ISymbol symbol)
        {
            var type = symbol switch
            {
                IFieldSymbol { IsStatic: false } field => field.Type,
                IParameterSymbol { RefKind: RefKind.None } parameter => parameter.Type,
                _ => null
            };
            return NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeArray);
        }

        private static ITypeSymbol? ElementType(ISymbol symbol)
        {
            var type = symbol switch
            {
                IFieldSymbol { IsStatic: false } field => field.Type,
                IParameterSymbol { RefKind: RefKind.None } parameter => parameter.Type,
                _ => null
            };
            return type == null ? null : NativeTranspiler.GetContainerElementType(type);
        }

        private static ISymbol NativeArrayBufferSymbol(ISymbol symbol, SemanticModel model)
        {
            if (symbol is not ILocalSymbol { Type: IPointerTypeSymbol }
                || symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax variable
                || variable.Initializer?.Value is not ExpressionSyntax value)
                return symbol;
            if (value is CastExpressionSyntax cast) value = cast.Expression;
            while (value is ParenthesizedExpressionSyntax parenthesized) value = parenthesized.Expression;
            if (value is InvocationExpressionSyntax invocation
                && invocation.Expression is MemberAccessExpressionSyntax member
                && member.Name.Identifier.Text == Config.GetUnsafePtr
                && member.Expression is IdentifierNameSyntax receiver
                && model.GetSymbolInfo(receiver).Symbol is { } source)
                return source;
            return symbol;
        }

        private static bool IsPureMathCall(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
            if (!method.IsStatic || method.Parameters.Any(p => p.RefKind != RefKind.None)) return false;
            string type = method.ContainingType?.ToDisplayString() ?? "";
            if (type is "System.Math" or "System.MathF") return true;
            return SimdMathCapabilities.IsEntJoyMathCall(method);
        }
    }

}
