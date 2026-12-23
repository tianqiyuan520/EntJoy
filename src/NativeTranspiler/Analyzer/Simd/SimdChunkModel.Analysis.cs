using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer
{
    internal sealed partial class SimdChunkModel
    {

        private static bool TryGetEntityRange(IntForLoop control, SemanticModel model,
            Dictionary<ISymbol, SimdChunkColumn> columns, MethodDeclarationSyntax method, out int exclusiveOffset)
        {
            exclusiveOffset = 0;
            int boundAdjust = control.Comparison switch
            {
                SyntaxKind.LessThanExpression => 0,
                SyntaxKind.LessThanOrEqualExpression => -1,
                _ => int.MinValue
            };
            if (boundAdjust == int.MinValue || control.Step != 1) return false;
            if (!TryGetEntityCountOffset(control.Bound, method, model, columns, out int boundOffset)) return false;
            long end = (long)boundOffset + (control.Comparison == SyntaxKind.LessThanOrEqualExpression ? 1 : 0);
            if (end > 0 || end <= int.MinValue) return false;
            exclusiveOffset = (int)end;
            return true;
        }

        private static bool TryGetEntityCountOffset(ExpressionSyntax expression, MethodDeclarationSyntax method,
            SemanticModel model, Dictionary<ISymbol, SimdChunkColumn> columns, out int offset)
        {
            offset = 0;
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is MemberAccessExpressionSyntax bound && bound.Expression is IdentifierNameSyntax owner)
            {
                var ownerSymbol = model.GetSymbolInfo(owner).Symbol;
                if (model.GetSymbolInfo(bound).Symbol is IPropertySymbol property)
                {
                    if (NativeApiSurface.IsLengthProperty(property) && columns.ContainsKey(ownerSymbol!)) return true;
                    if (NativeApiSurface.IsChunkCount(property) && method.ParameterList.Parameters.Count > 0
                        && SymbolEqualityComparer.Default.Equals(ownerSymbol,
                            model.GetDeclaredSymbol(method.ParameterList.Parameters[0]))) return true;
                }
                return false;
            }
            if (expression is not BinaryExpressionSyntax binary
                || (!binary.IsKind(SyntaxKind.AddExpression) && !binary.IsKind(SyntaxKind.SubtractExpression))) return false;
            int sign = binary.IsKind(SyntaxKind.SubtractExpression) ? -1 : 1;
            if (TryGetEntityCountOffset(binary.Left, method, model, columns, out int left)
                && model.GetConstantValue(binary.Right).Value is int right)
            {
                long result = (long)left + sign * (long)right;
                if (result < int.MinValue || result > int.MaxValue) return false;
                offset = (int)result;
                return true;
            }
            if (sign > 0 && model.GetConstantValue(binary.Left).Value is int constant
                && TryGetEntityCountOffset(binary.Right, method, model, columns, out int rightOffset))
            {
                long result = (long)constant + rightOffset;
                if (result < int.MinValue || result > int.MaxValue) return false;
                offset = (int)result;
                return true;
            }
            return false;
        }

        private static Dictionary<ISymbol, int> CollectCounterIndexOffsets(SyntaxNode[] nodes,
            SemanticModel model, ISymbol? counter)
        {
            var offsets = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
            if (counter != null) offsets[counter] = 0;
            bool changed;
            do
            {
                changed = false;
                foreach (var variable in nodes.OfType<VariableDeclaratorSyntax>())
                {
                    if (model.GetDeclaredSymbol(variable) is not ILocalSymbol local || offsets.ContainsKey(local)
                        || variable.Initializer?.Value is not ExpressionSyntax initializer
                        || WritesLocal(nodes, local, model)
                        || !TryGetCounterIndexOffset(initializer, offsets, model, out int offset)) continue;
                    offsets[local] = offset;
                    changed = true;
                }
            } while (changed);
            return offsets;
        }

        private static bool TryGetCounterIndexOffset(ExpressionSyntax expression,
            IReadOnlyDictionary<ISymbol, int> offsets, SemanticModel model, out int offset)
        {
            offset = 0;
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is IdentifierNameSyntax identifier)
            {
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                return symbol != null && offsets.TryGetValue(symbol, out offset);
            }
            if (expression is not BinaryExpressionSyntax binary
                || (!binary.IsKind(SyntaxKind.AddExpression) && !binary.IsKind(SyntaxKind.SubtractExpression))) return false;
            int sign = binary.IsKind(SyntaxKind.SubtractExpression) ? -1 : 1;
            if (TryGetCounterIndexOffset(binary.Left, offsets, model, out int left)
                && model.GetConstantValue(binary.Right).Value is int right)
            {
                long result = (long)left + sign * (long)right;
                if (result < int.MinValue || result > int.MaxValue) return false;
                offset = (int)result;
                return true;
            }
            if (sign > 0 && model.GetConstantValue(binary.Left).Value is int constant
                && TryGetCounterIndexOffset(binary.Right, offsets, model, out int rightOffset))
            {
                long result = (long)constant + rightOffset;
                if (result < int.MinValue || result > int.MaxValue) return false;
                offset = (int)result;
                return true;
            }
            return false;
        }

        private static bool WritesLocal(SyntaxNode[] nodes, ISymbol local, SemanticModel model)
        {
            foreach (var id in nodes.OfType<IdentifierNameSyntax>().Where(identifier =>
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, local)))
            {
                if (id.Parent is AssignmentExpressionSyntax assignment && assignment.Left == id) return true;
                if (id.Parent is PrefixUnaryExpressionSyntax prefix
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                    && prefix.Operand == id) return true;
                if (id.Parent is PostfixUnaryExpressionSyntax postfix
                    && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                    && postfix.Operand == id) return true;
            }
            return false;
        }

        private static Dictionary<ElementAccessExpressionSyntax, int> CollectMutableIndexAccessOffsets(
            StatementSyntax loopBody, SemanticModel model, IReadOnlyDictionary<ISymbol, int> baseOffsets)
        {
            var offsetsByAccess = new Dictionary<ElementAccessExpressionSyntax, int>();
            var env = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
            foreach (var pair in baseOffsets) env[pair.Key] = pair.Value;
            var declaredLocals = new HashSet<ISymbol>(loopBody.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .Select(variable => model.GetDeclaredSymbol(variable)).OfType<ILocalSymbol>(),
                SymbolEqualityComparer.Default);

            void RecordAccesses(SyntaxNode node)
            {
                foreach (var access in node.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
                    if (access.ArgumentList.Arguments.Count == 1
                        && TryGetCounterIndexOffset(access.ArgumentList.Arguments[0].Expression,
                            env, model, out int offset))
                        offsetsByAccess[access] = offset;
            }

            void InvalidateWrites(SyntaxNode node)
            {
                foreach (var identifier in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    ISymbol? symbol = model.GetSymbolInfo(identifier).Symbol;
                    if (symbol == null || !env.ContainsKey(symbol)) continue;
                    bool written = identifier.Parent is AssignmentExpressionSyntax assignment
                            && assignment.Left == identifier
                        || identifier.Parent is PrefixUnaryExpressionSyntax prefix
                            && (prefix.IsKind(SyntaxKind.PreIncrementExpression)
                                || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                            && prefix.Operand == identifier
                        || identifier.Parent is PostfixUnaryExpressionSyntax postfix
                            && (postfix.IsKind(SyntaxKind.PostIncrementExpression)
                                || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                            && postfix.Operand == identifier;
                    if (written) env.Remove(symbol);
                }
            }

            bool TryApplyLocalUpdate(ExpressionSyntax expression)
            {
                if (expression is PostfixUnaryExpressionSyntax postfix
                    && postfix.Operand is IdentifierNameSyntax postName
                    && model.GetSymbolInfo(postName).Symbol is ISymbol postSymbol
                    && declaredLocals.Contains(postSymbol) && env.TryGetValue(postSymbol, out int postOffset))
                {
                    if (postfix.IsKind(SyntaxKind.PostIncrementExpression)) env[postSymbol] = postOffset + 1;
                    else if (postfix.IsKind(SyntaxKind.PostDecrementExpression)) env[postSymbol] = postOffset - 1;
                    else return false;
                    return true;
                }
                if (expression is PrefixUnaryExpressionSyntax prefix
                    && prefix.Operand is IdentifierNameSyntax preName
                    && model.GetSymbolInfo(preName).Symbol is ISymbol preSymbol
                    && declaredLocals.Contains(preSymbol) && env.TryGetValue(preSymbol, out int preOffset))
                {
                    if (prefix.IsKind(SyntaxKind.PreIncrementExpression)) env[preSymbol] = preOffset + 1;
                    else if (prefix.IsKind(SyntaxKind.PreDecrementExpression)) env[preSymbol] = preOffset - 1;
                    else return false;
                    return true;
                }
                if (expression is not AssignmentExpressionSyntax assignment
                    || assignment.Left is not IdentifierNameSyntax leftName
                    || model.GetSymbolInfo(leftName).Symbol is not ISymbol symbol
                    || !declaredLocals.Contains(symbol)
                    || assignment.Right.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any()) return false;
                RecordAccesses(assignment.Right);
                if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
                {
                    if (TryGetCounterIndexOffset(assignment.Right, env, model, out int assigned))
                        env[symbol] = assigned;
                    else env.Remove(symbol);
                    return true;
                }
                if (assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.SubtractAssignmentExpression))
                {
                    if (env.TryGetValue(symbol, out int current)
                        && model.GetConstantValue(assignment.Right).Value is int delta)
                        env[symbol] = current + (assignment.IsKind(SyntaxKind.AddAssignmentExpression) ? delta : -delta);
                    else env.Remove(symbol);
                    return true;
                }
                return false;
            }

            bool WalkStatements(SyntaxList<StatementSyntax> statements)
            {
                foreach (var statement in statements)
                    if (!WalkStatement(statement)) return false;
                return true;
            }

            bool WalkStatement(StatementSyntax statement)
            {
                if (statement is BlockSyntax block) return WalkStatements(block.Statements);
                if (statement is LocalDeclarationStatementSyntax declaration)
                {
                    foreach (var variable in declaration.Declaration.Variables)
                    {
                        if (variable.Initializer == null
                            || model.GetDeclaredSymbol(variable) is not ILocalSymbol local) continue;
                        if (variable.Initializer.Value.DescendantNodesAndSelf()
                            .OfType<AssignmentExpressionSyntax>().Any()) continue;
                        RecordAccesses(variable.Initializer.Value);
                        if (TryGetCounterIndexOffset(variable.Initializer.Value, env, model, out int value))
                            env[local] = value;
                        else env.Remove(local);
                    }
                    return true;
                }
                if (statement is ExpressionStatementSyntax expressionStatement)
                {
                    var expression = expressionStatement.Expression;
                    if (TryApplyLocalUpdate(expression)) return true;
                    bool writesAffineLocal = expression.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                        .Any(assignment => RootSymbol(assignment.Left, model) is ISymbol target && env.ContainsKey(target))
                        || expression.DescendantNodesAndSelf().OfType<PrefixUnaryExpressionSyntax>().Any(prefix =>
                            (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                            && RootSymbol(prefix.Operand, model) is ISymbol target && env.ContainsKey(target))
                        || expression.DescendantNodesAndSelf().OfType<PostfixUnaryExpressionSyntax>().Any(postfix =>
                            (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                            && RootSymbol(postfix.Operand, model) is ISymbol target && env.ContainsKey(target));
                    if (writesAffineLocal)
                    {
                        InvalidateWrites(expression);
                        return true;
                    }
                    RecordAccesses(expression);
                    return true;
                }
                InvalidateWrites(statement);
                return true;
            }

            if (loopBody is BlockSyntax body) WalkStatements(body.Statements);
            else WalkStatement(loopBody);
            return offsetsByAccess;
        }

        private static IReadOnlyList<IFieldSymbol> FieldPath(ElementAccessExpressionSyntax access, SemanticModel model)
        {
            var fields = new List<IFieldSymbol>();
            SyntaxNode current = access;
            while (current.Parent is MemberAccessExpressionSyntax member && member.Expression == current)
            {
                if (model.GetSymbolInfo(member).Symbol is IFieldSymbol field) fields.Add(field);
                current = member;
            }
            return fields;
        }

        private static IReadOnlyList<SimdChunkCopy> CollectCopies(SyntaxNode[] nodes,
            Dictionary<ISymbol, SimdChunkColumn> columns, SemanticModel model, ForStatementSyntax entityLoop)
        {
            var copies = new List<SimdChunkCopy>();
            var rootByLocal = new Dictionary<ILocalSymbol, (VariableDeclaratorSyntax Variable, ILocalSymbol Local,
                SimdChunkColumn Column, ElementAccessExpressionSyntax Read, bool Direct, bool Mutated, bool WriteBack)>(
                SymbolEqualityComparer.Default);
            foreach (var variable in nodes.OfType<VariableDeclaratorSyntax>())
            {
                if (variable.Initializer?.Value is not ElementAccessExpressionSyntax read
                    || read.Expression is not IdentifierNameSyntax array
                    || model.GetDeclaredSymbol(variable) is not ILocalSymbol local) continue;
                var source = model.GetSymbolInfo(array).Symbol;
                if (source == null || !columns.TryGetValue(source, out var column)) continue;
                bool mutated = CopyIsMutated(nodes, local, model);
                bool writeBack = CopyHasWriteBack(nodes, local, column, columns, model);
                bool directDeclaration = variable.Parent is VariableDeclarationSyntax declaration
                    && declaration.Parent is LocalDeclarationStatementSyntax localDeclaration
                    && IsPlainBlockNested(localDeclaration, entityLoop.Statement);
                rootByLocal[local] = (variable, local, column, read, directDeclaration, mutated, writeBack);
            }

            var aliasCandidates = new List<(VariableDeclaratorSyntax Variable, ILocalSymbol Local, ILocalSymbol Source)>();
            foreach (var variable in nodes.OfType<VariableDeclaratorSyntax>())
            {
                if (variable.Initializer?.Value is not IdentifierNameSyntax aliasSource
                    || model.GetSymbolInfo(aliasSource).Symbol is not ILocalSymbol sourceLocal
                    || model.GetDeclaredSymbol(variable) is not ILocalSymbol aliasLocal) continue;
                aliasCandidates.Add((variable, aliasLocal, sourceLocal));
            }

            var aliasRootByLocal = new Dictionary<ILocalSymbol, ILocalSymbol>(SymbolEqualityComparer.Default);
            bool progressed;
            do
            {
                progressed = false;
                foreach (var candidate in aliasCandidates)
                {
                    if (aliasRootByLocal.ContainsKey(candidate.Local)) continue;
                    ILocalSymbol rootLocal;
                    if (rootByLocal.ContainsKey(candidate.Source)) rootLocal = candidate.Source;
                    else if (!aliasRootByLocal.TryGetValue(candidate.Source, out rootLocal)) continue;
                    aliasRootByLocal[candidate.Local] = rootLocal;
                    progressed = true;
                }
            } while (progressed);
            var resolvedAliases = new Dictionary<ILocalSymbol, ILocalSymbol>(aliasRootByLocal,
                SymbolEqualityComparer.Default);
            var allAliasLocals = new HashSet<ILocalSymbol>(resolvedAliases.Keys, SymbolEqualityComparer.Default);
            var aliasFacts = new List<(VariableDeclaratorSyntax Variable, ILocalSymbol Local, ILocalSymbol Root,
                bool Direct, bool Mutated, bool WriteBack, bool Valid, bool FieldUse, bool WholeUse)>();
            var validAliasUses = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            foreach (var candidate in aliasCandidates)
            {
                if (!resolvedAliases.TryGetValue(candidate.Local, out var rootLocal)
                    || !rootByLocal.TryGetValue(rootLocal, out var root)) continue;
                bool directDeclaration = candidate.Variable.Parent is VariableDeclarationSyntax declaration
                    && declaration.Parent is LocalDeclarationStatementSyntax localDeclaration
                    && IsPlainBlockNested(localDeclaration, entityLoop.Statement);
                bool mutated = CopyIsMutated(nodes, candidate.Local, model);
                bool writeBack = CopyHasWriteBack(nodes, candidate.Local, root.Column, columns, model);
                bool fieldUse = CopyHasFieldUse(nodes, candidate.Local, model);
                bool aliasSourceUse = aliasCandidates.Any(other =>
                    SymbolEqualityComparer.Default.Equals(other.Source, candidate.Local));
                bool wholeUse = CopyHasWholeValueUse(nodes, candidate.Local, model, allAliasLocals, columns, root.Column);
                bool valid = directDeclaration && (fieldUse || aliasSourceUse || writeBack) && !wholeUse
                    ;
                if (valid)
                    validAliasUses.Add(candidate.Local);
                aliasFacts.Add((candidate.Variable, candidate.Local, rootLocal, directDeclaration,
                    mutated, writeBack, valid, fieldUse || aliasSourceUse, wholeUse));
            }

            foreach (var root in rootByLocal.Values)
            {
                bool hasWholeValueUse = CopyHasWholeValueUse(nodes, root.Local, model, validAliasUses, columns, root.Column);
                bool hasFieldUse = CopyHasFieldUse(nodes, root.Local, model);
                bool hasAlias = validAliasUses.Any(aliasLocal =>
                    resolvedAliases.TryGetValue(aliasLocal, out var aliasRoot)
                    && SymbolEqualityComparer.Default.Equals(aliasRoot, root.Local));
                bool canDecompose = root.Direct && !hasWholeValueUse && (hasFieldUse || hasAlias || root.WriteBack);
                copies.Add(new SimdChunkCopy(root.Local, root.Column, root.Read, root.Mutated, root.WriteBack,
                    root.Direct, hasWholeValueUse, hasFieldUse, canDecompose));
            }
            foreach (var alias in aliasFacts)
            {
                var root = rootByLocal[alias.Root];
                copies.Add(new SimdChunkCopy(alias.Local, root.Column, root.Read, alias.Mutated, alias.WriteBack,
                    alias.Direct, alias.WholeUse, alias.FieldUse, alias.Valid));
            }
            return copies;
        }

        private static bool CopyIsMutated(IEnumerable<SyntaxNode> nodes, ILocalSymbol local, SemanticModel model)
            => nodes.OfType<AssignmentExpressionSyntax>().Any(assignment => SymbolEqualityComparer.Default.Equals(RootSymbol(assignment.Left, model), local))
                || nodes.OfType<PrefixUnaryExpressionSyntax>().Any(prefix =>
                    (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                    && SymbolEqualityComparer.Default.Equals(RootSymbol(prefix.Operand, model), local))
                || nodes.OfType<PostfixUnaryExpressionSyntax>().Any(postfix =>
                    (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                    && SymbolEqualityComparer.Default.Equals(RootSymbol(postfix.Operand, model), local));

        private static bool CopyHasWriteBack(IEnumerable<SyntaxNode> nodes, ILocalSymbol copy,
            SimdChunkColumn source, Dictionary<ISymbol, SimdChunkColumn> columns, SemanticModel model)
            => nodes.OfType<AssignmentExpressionSyntax>().Any(assignment =>
                assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && assignment.Left is ElementAccessExpressionSyntax target
                && target.Expression is IdentifierNameSyntax targetName
                && columns.ContainsKey(model.GetSymbolInfo(targetName).Symbol!)
                && SymbolEqualityComparer.Default.Equals(RootSymbol(assignment.Right, model), copy));

        private static bool CopyHasFieldUse(IEnumerable<SyntaxNode> nodes, ILocalSymbol local, SemanticModel model)
            => nodes.OfType<MemberAccessExpressionSyntax>().Any(member =>
                member.Expression is IdentifierNameSyntax owner
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(owner).Symbol, local)
                && model.GetSymbolInfo(member).Symbol is IFieldSymbol);

        private static bool CopyHasWholeValueUse(IEnumerable<SyntaxNode> nodes, ILocalSymbol local, SemanticModel model,
            HashSet<ILocalSymbol> allowedAliasUses, Dictionary<ISymbol, SimdChunkColumn> columns,
            SimdChunkColumn source)
            => nodes.OfType<IdentifierNameSyntax>().Where(use =>
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(use).Symbol, local)).Any(use =>
                !(use.Parent is MemberAccessExpressionSyntax member && member.Expression == use
                    && model.GetSymbolInfo(member).Symbol is IFieldSymbol)
                && !(use.Parent is AssignmentExpressionSyntax assignment && assignment.Right == use
                    && assignment.Left is ElementAccessExpressionSyntax writeTarget
                    && writeTarget.Expression is IdentifierNameSyntax writeTargetName
                    && columns.ContainsKey(model.GetSymbolInfo(writeTargetName).Symbol!)
                    && assignment.Parent is ExpressionStatementSyntax)
                && !(use.Parent is EqualsValueClauseSyntax equals
                    && equals.Parent is VariableDeclaratorSyntax alias
                    && model.GetDeclaredSymbol(alias) is ILocalSymbol targetAlias
                    && allowedAliasUses.Contains(targetAlias)));

        private static bool IsPlainBlockNested(StatementSyntax statement, StatementSyntax loopBody)
        {
            SyntaxNode? current = statement.Parent;
            while (current != null && current != loopBody)
            {
                if (current is not BlockSyntax) return false;
                current = current.Parent;
            }
            return current == loopBody;
        }

        private static List<StatementSyntax> PlainBlockStatements(BlockSyntax block)
        {
            var result = new List<StatementSyntax>();
            foreach (var statement in block.Statements)
            {
                if (statement is BlockSyntax nested)
                    result.AddRange(PlainBlockStatements(nested));
                else
                    result.Add(statement);
            }
            return result;
        }

        private static ISymbol? RootSymbol(ExpressionSyntax expression, SemanticModel model)
        {
            while (expression is MemberAccessExpressionSyntax member) expression = member.Expression;
            while (expression is ParenthesizedExpressionSyntax parens) expression = parens.Expression;
            return model.GetSymbolInfo(expression).Symbol;
        }

        private static bool IsWriteTarget(ElementAccessExpressionSyntax access)
        {
            SyntaxNode target = access;
            while (target.Parent is MemberAccessExpressionSyntax || target.Parent is ParenthesizedExpressionSyntax)
                target = target.Parent!;
            return target.Parent is AssignmentExpressionSyntax assignment && assignment.Left == target
                || target.Parent is PrefixUnaryExpressionSyntax prefix
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                    && prefix.Operand == target
                || target.Parent is PostfixUnaryExpressionSyntax postfix
                    && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                    && postfix.Operand == target;
        }
    }
}
