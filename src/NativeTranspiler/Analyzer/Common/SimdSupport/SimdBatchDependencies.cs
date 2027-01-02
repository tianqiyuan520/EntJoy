using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// Rejects batch vectorization when a collection's read/write or write/write indices cannot be
    /// proven lane-disjoint. Storage identity resolves pointer and local aliases to their backing field.
    /// </summary>
    internal static class SimdBatchDependencies
    {
        private readonly struct Access
        {
            public Access(ExpressionSyntax index, bool isRead, bool isWritten, bool loopControlDependent)
            {
                Index = index;
                IsRead = isRead;
                IsWritten = isWritten;
                LoopControlDependent = loopControlDependent;
            }

            public ExpressionSyntax Index { get; }
            public bool IsRead { get; }
            public bool IsWritten { get; }
            public bool LoopControlDependent { get; }
        }

        public static bool TryValidate(BlockSyntax body, SemanticModel model, INamedTypeSymbol jobStruct,
            IParameterSymbol indexParameter, out string? reason)
        {
            var aliases = SimdStorageFacts.BuildIndexAliases(body, model);
            var accesses = new Dictionary<ISymbol, List<Access>>(SymbolEqualityComparer.Default);
            foreach (var element in body.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (element.ArgumentList.Arguments.Count != 1)
                {
                    reason = $"unsupported element access on '{element.Expression}' requires scalar execution";
                    return false;
                }
                if (!SimdStorageFacts.TryResolveElementStorage(element, model, jobStruct, body,
                        out var storage, out _))
                {
                    reason = $"element access on '{element.Expression}' has no resolvable storage identity; requires scalar execution";
                    return false;
                }
                if (!accesses.TryGetValue(storage, out var list))
                {
                    list = new List<Access>();
                    accesses[storage] = list;
                }
                var index = SimdIndexExpression.Unwrap(element.ArgumentList.Arguments[0].Expression);
                bool written = ElementIsWritten(element);
                bool read = !written || !IsSimpleAssignment(element);
                bool loopControlDependent = IndexDependsOnLoopControl(element, index, model, aliases);
                list.Add(new Access(index, read, written, loopControlDependent));
            }

            foreach (var pair in accesses)
            {
                var list = pair.Value;
                var writes = list.Where(access => access.IsWritten).ToList();
                if (writes.Count == 0) continue;
                bool hasRead = list.Any(access => access.IsRead);
                if (hasRead)
                {
                    foreach (var write in writes)
                    {
                        if (!TryProveInjective(write.Index, indexParameter, model, aliases, out _))
                        {
                            reason = $"non-injective write index on {pair.Key.Name} requires scalar execution";
                            return false;
                        }
                    }
                    foreach (var write in writes)
                    {
                        foreach (var read in list)
                        {
                            if (!read.IsRead) continue;
                            if (!IsSafeReadWrite(read.Index, write.Index, indexParameter, model, aliases))
                            {
                                reason = $"cross-index read/write dependency on {pair.Key.Name} requires scalar execution";
                                return false;
                            }
                        }
                    }
                }

                foreach (var write in writes)
                {
                    if (write.LoopControlDependent
                        && !TryProveInjective(write.Index, indexParameter, model, aliases, out _))
                    {
                        reason = $"write index in a loop on {pair.Key.Name} requires a lane-injective index; requires scalar execution";
                        return false;
                    }
                    if (SimdStorageFacts.TryGetAffineIndex(write.Index, model, indexParameter, aliases, out var affine))
                    {
                        if (!affine.IsInjective)
                        {
                            reason = $"non-injective write index on {pair.Key.Name} requires scalar execution";
                            return false;
                        }
                    }
                    else if (HasUnprovenLaneTransform(write.Index, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default)))
                    {
                        reason = $"write index on {pair.Key.Name} cannot be proven injective; requires scalar execution";
                        return false;
                    }
                }

                for (int i = 0; i < writes.Count; i++)
                {
                    for (int j = i + 1; j < writes.Count; j++)
                    {
                        var left = writes[i];
                        var right = writes[j];
                        bool leftProven = TryProveInjective(left.Index, indexParameter, model, aliases, out var leftAffine);
                        bool rightProven = TryProveInjective(right.Index, indexParameter, model, aliases, out var rightAffine);
                        if (SameExpression(left.Index, right.Index))
                        {
                            if (!leftProven || !rightProven)
                            {
                                reason = $"non-injective write index on {pair.Key.Name} requires scalar execution";
                                return false;
                            }
                            continue;
                        }
                        if (!leftProven || !rightProven
                            || !SimdIndexAffineRules.AreDisjointWrites(leftAffine, rightAffine))
                        {
                            reason = $"overlapping writes on {pair.Key.Name} require scalar execution";
                            return false;
                        }
                    }
                }
            }

            reason = null;
            return true;
        }

        private static bool TryProveInjective(ExpressionSyntax index, IParameterSymbol indexParameter,
            SemanticModel model, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases, out SimdIndexAffine affine)
            => SimdStorageFacts.TryGetAffineIndex(index, model, indexParameter, aliases, out affine)
                && affine.IsInjective;

        private static bool IsSafeReadWrite(ExpressionSyntax read, ExpressionSyntax write,
            IParameterSymbol indexParameter, SemanticModel model, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases)
        {
            if (SameExpression(read, write))
            {
                return TryProveInjective(write, indexParameter, model, aliases, out _);
            }
            if (!SimdStorageFacts.TryGetAffineIndex(read, model, indexParameter, aliases, out var readAffine)
                || !SimdStorageFacts.TryGetAffineIndex(write, model, indexParameter, aliases, out var writeAffine))
                return false;
            return SimdIndexAffineRules.IsSafeReadWrite(readAffine, writeAffine);
        }

        private static bool SameExpression(ExpressionSyntax left, ExpressionSyntax right)
            => left.WithoutTrivia().ToString() == right.WithoutTrivia().ToString();

        private static bool IndexDependsOnLoopControl(ElementAccessExpressionSyntax element, ExpressionSyntax index,
            SemanticModel model, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases)
        {
            var loopControls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var ancestor in element.Ancestors())
            {
                switch (ancestor)
                {
                    case ForStatementSyntax forLoop:
                        if (forLoop.Declaration != null)
                            foreach (var variable in forLoop.Declaration.Variables)
                                if (model.GetDeclaredSymbol(variable) is { } symbol) loopControls.Add(symbol);
                        break;
                    case WhileStatementSyntax whileLoop:
                        AddReferencedLocals(whileLoop.Condition, model, loopControls);
                        break;
                    case DoStatementSyntax doLoop:
                        AddReferencedLocals(doLoop.Condition, model, loopControls);
                        break;
                    case ForEachStatementSyntax forEachLoop:
                        if (model.GetDeclaredSymbol(forEachLoop) is { } forEachSymbol) loopControls.Add(forEachSymbol);
                        break;
                }
            }
            if (loopControls.Count == 0) return false;
            return ReferencesAny(index, model, aliases, loopControls, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        }

        private static void AddReferencedLocals(ExpressionSyntax expression, SemanticModel model, HashSet<ISymbol> symbols)
        {
            foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (model.GetSymbolInfo(identifier).Symbol is ILocalSymbol local)
                    symbols.Add(local);
        }

        private static bool ReferencesAny(ExpressionSyntax expression, SemanticModel model,
            IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases, HashSet<ISymbol> targets, HashSet<ISymbol> visiting)
        {
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is CastExpressionSyntax cast)
                return ReferencesAny(cast.Expression, model, aliases, targets, visiting);
            if (expression is IdentifierNameSyntax identifier)
            {
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                if (symbol != null && targets.Contains(symbol)) return true;
                if (symbol is ILocalSymbol local && aliases.TryGetValue(local, out var initializer)
                    && visiting.Add(local))
                {
                    bool found = ReferencesAny(initializer, model, aliases, targets, visiting);
                    visiting.Remove(local);
                    return found;
                }
                return false;
            }
            if (expression is PrefixUnaryExpressionSyntax prefix)
                return ReferencesAny(prefix.Operand, model, aliases, targets, visiting);
            if (expression is BinaryExpressionSyntax binary)
                return ReferencesAny(binary.Left, model, aliases, targets, visiting)
                    || ReferencesAny(binary.Right, model, aliases, targets, visiting);
            if (expression is ConditionalExpressionSyntax conditional)
                return ReferencesAny(conditional.Condition, model, aliases, targets, visiting)
                    || ReferencesAny(conditional.WhenTrue, model, aliases, targets, visiting)
                    || ReferencesAny(conditional.WhenFalse, model, aliases, targets, visiting);
            if (expression is PostfixUnaryExpressionSyntax postfix)
                return ReferencesAny(postfix.Operand, model, aliases, targets, visiting);
            if (expression is InvocationExpressionSyntax invocation)
                return ReferencesAny(invocation.Expression, model, aliases, targets, visiting)
                    || invocation.ArgumentList.Arguments.Any(argument =>
                        ReferencesAny(argument.Expression, model, aliases, targets, visiting));
            if (expression is MemberAccessExpressionSyntax member)
                return ReferencesAny(member.Expression, model, aliases, targets, visiting);
            if (expression is ElementAccessExpressionSyntax element)
                return ReferencesAny(element.Expression, model, aliases, targets, visiting)
                    || element.ArgumentList.Arguments.Any(argument =>
                        ReferencesAny(argument.Expression, model, aliases, targets, visiting));
            return false;
        }

        private static bool HasUnprovenLaneTransform(ExpressionSyntax expression, SemanticModel model,
            IParameterSymbol indexParameter, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases, HashSet<ISymbol> visiting)
        {
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is CastExpressionSyntax cast)
                return HasUnprovenLaneTransform(cast.Expression, model, indexParameter, aliases, visiting);
            if (expression is IdentifierNameSyntax identifier)
            {
                if (model.GetSymbolInfo(identifier).Symbol is ILocalSymbol local
                    && aliases.TryGetValue(local, out var initializer) && visiting.Add(local))
                {
                    bool found = HasUnprovenLaneTransform(initializer, model, indexParameter, aliases, visiting);
                    visiting.Remove(local);
                    return found;
                }
                return false;
            }
            if (expression is BinaryExpressionSyntax binary)
            {
                bool leftLane = ReferencesLane(binary.Left, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
                bool rightLane = ReferencesLane(binary.Right, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
                if (binary.IsKind(SyntaxKind.MultiplyExpression))
                {
                    if ((leftLane && !model.GetConstantValue(binary.Right).HasValue)
                        || (rightLane && !model.GetConstantValue(binary.Left).HasValue))
                        return true;
                }
                else if (binary.Kind() is SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression
                    or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression
                    or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression)
                {
                    if (leftLane || rightLane) return true;
                }
                return HasUnprovenLaneTransform(binary.Left, model, indexParameter, aliases, visiting)
                    || HasUnprovenLaneTransform(binary.Right, model, indexParameter, aliases, visiting);
            }
            if (expression is ConditionalExpressionSyntax conditional)
            {
                return ReferencesLane(conditional.Condition, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default))
                    || ReferencesLane(conditional.WhenTrue, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default))
                    || ReferencesLane(conditional.WhenFalse, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            }
            if (expression is PrefixUnaryExpressionSyntax prefix)
            {
                if (prefix.Kind() is SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression)
                    return HasUnprovenLaneTransform(prefix.Operand, model, indexParameter, aliases, visiting);
                return ReferencesLane(prefix.Operand, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            }
            if (expression is InvocationExpressionSyntax invocation)
            {
                if (ReferencesLane(invocation.Expression, model, indexParameter, aliases,
                        new HashSet<ISymbol>(SymbolEqualityComparer.Default))) return true;
                foreach (var argument in invocation.ArgumentList.Arguments)
                    if (ReferencesLane(argument.Expression, model, indexParameter, aliases, new HashSet<ISymbol>(SymbolEqualityComparer.Default)))
                        return true;
                return false;
            }
            if (expression is MemberAccessExpressionSyntax member)
                return ReferencesLane(member.Expression, model, indexParameter, aliases,
                    new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            if (expression is ElementAccessExpressionSyntax element)
                return ReferencesLane(element, model, indexParameter, aliases,
                    new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            if (expression is PostfixUnaryExpressionSyntax postfix)
                return ReferencesLane(postfix.Operand, model, indexParameter, aliases,
                    new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            return false;
        }

        private static bool ReferencesLane(ExpressionSyntax expression, SemanticModel model,
            IParameterSymbol indexParameter, IReadOnlyDictionary<ISymbol, ExpressionSyntax> aliases, HashSet<ISymbol> visiting)
        {
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is CastExpressionSyntax cast)
                return ReferencesLane(cast.Expression, model, indexParameter, aliases, visiting);
            if (expression is IdentifierNameSyntax identifier)
            {
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                if (SymbolEqualityComparer.Default.Equals(symbol, indexParameter)) return true;
                if (symbol is ILocalSymbol local && aliases.TryGetValue(local, out var initializer)
                    && visiting.Add(local))
                {
                    bool found = ReferencesLane(initializer, model, indexParameter, aliases, visiting);
                    visiting.Remove(local);
                    return found;
                }
                return false;
            }
            if (expression is PrefixUnaryExpressionSyntax prefix)
                return ReferencesLane(prefix.Operand, model, indexParameter, aliases, visiting);
            if (expression is BinaryExpressionSyntax binary)
                return ReferencesLane(binary.Left, model, indexParameter, aliases, visiting)
                    || ReferencesLane(binary.Right, model, indexParameter, aliases, visiting);
            if (expression is ConditionalExpressionSyntax conditional)
                return ReferencesLane(conditional.Condition, model, indexParameter, aliases, visiting)
                    || ReferencesLane(conditional.WhenTrue, model, indexParameter, aliases, visiting)
                    || ReferencesLane(conditional.WhenFalse, model, indexParameter, aliases, visiting);
            if (expression is InvocationExpressionSyntax invocation)
            {
                if (ReferencesLane(invocation.Expression, model, indexParameter, aliases, visiting)) return true;
                foreach (var argument in invocation.ArgumentList.Arguments)
                    if (ReferencesLane(argument.Expression, model, indexParameter, aliases, visiting))
                        return true;
                return false;
            }
            if (expression is MemberAccessExpressionSyntax member)
                return ReferencesLane(member.Expression, model, indexParameter, aliases, visiting);
            if (expression is ElementAccessExpressionSyntax element)
            {
                if (ReferencesLane(element.Expression, model, indexParameter, aliases, visiting)) return true;
                foreach (var argument in element.ArgumentList.Arguments)
                    if (ReferencesLane(argument.Expression, model, indexParameter, aliases, visiting)) return true;
                return false;
            }
            if (expression is PostfixUnaryExpressionSyntax postfix)
                return ReferencesLane(postfix.Operand, model, indexParameter, aliases, visiting);
            return false;
        }

        internal static bool ElementIsWritten(ElementAccessExpressionSyntax element)
        {
            SyntaxNode node = element;
            while (true)
            {
                if (node.Parent is ParenthesizedExpressionSyntax parenthesized)
                {
                    node = parenthesized;
                    continue;
                }
                if (node.Parent is MemberAccessExpressionSyntax member && member.Expression == node)
                {
                    node = member;
                    continue;
                }
                break;
            }
            var parent = node.Parent;
            if (parent is AssignmentExpressionSyntax assignment && assignment.Left == node) return true;
            if (parent is PrefixUnaryExpressionSyntax prefix
                && prefix.Kind() is Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression
                    or Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression) return true;
            if (parent is PostfixUnaryExpressionSyntax postfix
                && postfix.Kind() is Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression
                    or Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression) return true;
            if (parent is ArgumentSyntax argument
                && !argument.RefOrOutKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None))
                return true;
            return false;
        }

        internal static bool IsSimpleAssignment(ElementAccessExpressionSyntax element)
        {
            SyntaxNode node = element;
            while (true)
            {
                if (node.Parent is ParenthesizedExpressionSyntax parenthesized)
                {
                    node = parenthesized;
                    continue;
                }
                if (node.Parent is MemberAccessExpressionSyntax member && member.Expression == node)
                {
                    node = member;
                    continue;
                }
                break;
            }
            return node.Parent is AssignmentExpressionSyntax assignment
                && assignment.Left == node
                && assignment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression);
        }
    }

    internal sealed class SimdBatchAliasGuard
    {
        public SimdBatchAliasGuard(IFieldSymbol left, IFieldSymbol right, bool sameViewSafe,
            bool leftIsList = false, bool rightIsList = false)
        {
            Left = left;
            Right = right;
            SameViewSafe = sameViewSafe;
            LeftIsList = leftIsList;
            RightIsList = rightIsList;
        }

        public IFieldSymbol Left { get; }
        public IFieldSymbol Right { get; }
        public bool SameViewSafe { get; }
        public bool LeftIsList { get; }
        public bool RightIsList { get; }
    }

    /// <summary>
    /// Builds the runtime alias guard obligations for a per-index batch body. Only a pair whose
    /// accesses all use the same injective lane index may share one backing view; every other
    /// read/write pair must be disjoint before the vector loop may run.
    /// </summary>
    internal static class SimdBatchAliasAnalysis
    {
        public static IReadOnlyList<SimdBatchAliasGuard> Analyze(BlockSyntax body, SemanticModel model,
            INamedTypeSymbol jobStruct, IParameterSymbol indexParameter,
            ISet<ISymbol>? strictAliases = null)
        {
            var fields = new Dictionary<IFieldSymbol, List<(ExpressionSyntax Index, bool Read, bool Written)>>(
                SymbolEqualityComparer.Default);
            foreach (var element in body.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (element.ArgumentList.Arguments.Count != 1) continue;
                if (!SimdStorageFacts.TryResolveElementStorage(element, model, jobStruct, body,
                        out var storage, out _)) continue;
                if (storage is not IFieldSymbol field) continue;
                bool isArray = NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeArray);
                bool isList = NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeList);
                if (!isArray && !isList) continue;
                if (!fields.TryGetValue(field, out var list))
                {
                    list = new List<(ExpressionSyntax, bool, bool)>();
                    fields[field] = list;
                }
                bool written = SimdBatchDependencies.ElementIsWritten(element);
                bool read = !written || !SimdBatchDependencies.IsSimpleAssignment(element);
                list.Add((SimdIndexExpression.Unwrap(element.ArgumentList.Arguments[0].Expression), read, written));
            }

            var guards = new List<SimdBatchAliasGuard>();
            var ordered = fields.Keys.ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                for (int j = i + 1; j < ordered.Count; j++)
                {
                    var left = ordered[i];
                    var right = ordered[j];
                    var leftAccesses = fields[left];
                    var rightAccesses = fields[right];
                    if (!leftAccesses.Any(a => a.Written) && !rightAccesses.Any(a => a.Written)) continue;
                    bool strict = strictAliases != null && (strictAliases.Contains(left) || strictAliases.Contains(right));
                    bool sameView = !strict
                        && HasSameInjectiveIndex(leftAccesses, indexParameter, model)
                        && HasSameInjectiveIndex(rightAccesses, indexParameter, model)
                        && IndexText(leftAccesses, indexParameter, model) == IndexText(rightAccesses, indexParameter, model)
                        && SymbolEqualityComparer.Default.Equals(
                            NativeTranspiler.GetContainerElementType(left.Type),
                            NativeTranspiler.GetContainerElementType(right.Type));
                    guards.Add(new SimdBatchAliasGuard(left, right, sameView,
                        NativeTranspiler.IsEntJoyContainerNamed(left.Type, Config.NativeList),
                        NativeTranspiler.IsEntJoyContainerNamed(right.Type, Config.NativeList)));
                }
            }
            return guards;
        }

        private static bool HasSameInjectiveIndex(
            List<(ExpressionSyntax Index, bool Read, bool Written)> accesses,
            IParameterSymbol indexParameter, SemanticModel model)
        {
            if (accesses.Count == 0) return false;
            string? text = null;
            foreach (var access in accesses)
            {
                if (!SimdIndexExpression.IsInjectiveCounterIndex(access.Index, indexParameter, model, out var current))
                    return false;
                if (text == null) text = current;
                else if (text != current) return false;
            }
            return text != null;
        }

        private static string? IndexText(
            List<(ExpressionSyntax Index, bool Read, bool Written)> accesses,
            IParameterSymbol indexParameter, SemanticModel model)
        {
            if (!HasSameInjectiveIndex(accesses, indexParameter, model)) return null;
            SimdIndexExpression.IsInjectiveCounterIndex(accesses[0].Index, indexParameter, model, out var text);
            return text;
        }
    }
}
