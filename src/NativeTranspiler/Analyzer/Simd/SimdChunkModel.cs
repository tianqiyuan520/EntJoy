using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer
{
    internal sealed class SimdChunkColumn
    {
        public SimdChunkColumn(string name, string cppElementType, int componentIndex)
        {
            Name = name;
            CppElementType = cppElementType;
            ComponentIndex = componentIndex;
        }

        public string Name { get; }
        public string CppElementType { get; }
        public int ComponentIndex { get; }
    }

    internal sealed class SimdChunkAccess
    {
        public SimdChunkAccess(SimdChunkColumn column, ElementAccessExpressionSyntax syntax,
            bool isRead, bool isWritten, IReadOnlyList<IFieldSymbol> fields, int indexOffset)
        {
            Column = column;
            Syntax = syntax;
            IsRead = isRead;
            IsWritten = isWritten;
            Fields = fields;
            IndexOffset = indexOffset;
        }

        public SimdChunkColumn Column { get; }
        public ElementAccessExpressionSyntax Syntax { get; }
        public bool IsRead { get; }
        public bool IsWritten { get; }
        public IReadOnlyList<IFieldSymbol> Fields { get; }
        public int IndexOffset { get; }
    }

    internal sealed class SimdChunkCopy
    {
        public SimdChunkCopy(ILocalSymbol local, SimdChunkColumn source, ElementAccessExpressionSyntax read,
            bool mutated, bool hasWriteBack, bool isDirectLoopBodyDeclaration, bool hasWholeValueUse,
            bool hasFieldUse, bool canDecompose)
        {
            Local = local;
            Source = source;
            Read = read;
            Mutated = mutated;
            HasWriteBack = hasWriteBack;
            IsDirectLoopBodyDeclaration = isDirectLoopBodyDeclaration;
            HasWholeValueUse = hasWholeValueUse;
            HasFieldUse = hasFieldUse;
            CanDecompose = canDecompose;
        }

        public ILocalSymbol Local { get; }
        public SimdChunkColumn Source { get; }
        public ElementAccessExpressionSyntax Read { get; }
        public bool Mutated { get; }
        public bool HasWriteBack { get; }
        public bool IsDirectLoopBodyDeclaration { get; }
        public bool HasWholeValueUse { get; }
        public bool HasFieldUse { get; }
        public bool CanDecompose { get; }
    }

    /// <summary>
    /// Source-level facts for one IJobChunk entity loop. Component columns are storage,
    /// element accesses carry field paths and read/write effects, and local copies carry their source.
    /// </summary>
    internal sealed partial class SimdChunkModel
    {
        private SimdChunkModel(ForStatementSyntax loop, IReadOnlyList<SimdChunkColumn> columns,
            IReadOnlyList<SimdChunkAccess> accesses, IReadOnlyList<SimdChunkCopy> copies,
            bool canDecomposeCopies, int entityStart, int entityExclusiveEndOffset)
        {
            Loop = loop;
            Columns = columns;
            Accesses = accesses;
            Copies = copies;
            CanDecomposeCopies = canDecomposeCopies;
            EntityStart = entityStart;
            EntityExclusiveEndOffset = entityExclusiveEndOffset;
        }

        public ForStatementSyntax Loop { get; }
        public IReadOnlyList<SimdChunkColumn> Columns { get; }
        public IReadOnlyList<SimdChunkAccess> Accesses { get; }
        public IReadOnlyList<SimdChunkCopy> Copies { get; }
        public bool CanDecomposeCopies { get; }
        public int EntityStart { get; }
        public int EntityExclusiveEndOffset { get; }

        public static SimdChunkModel? TryAnalyze(MethodDeclarationSyntax method, ForStatementSyntax loop,
            SemanticModel model, List<(string name, string elemType, int compIndex)> arrays)
        {
            var columnModels = arrays.Select(array =>
                new SimdChunkColumn(array.name, array.elemType, array.compIndex)).ToArray();
            var byName = columnModels.ToDictionary(column => column.Name);
            var columnBySymbol = new Dictionary<ISymbol, SimdChunkColumn>(SymbolEqualityComparer.Default);
            var methodStatements = PlainBlockStatements(method.Body!);
            foreach (var declaration in methodStatements.OfType<LocalDeclarationStatementSyntax>())
                foreach (var variable in declaration.Declaration.Variables)
                    if (byName.TryGetValue(variable.Identifier.Text, out var column)
                        && model.GetDeclaredSymbol(variable) is ILocalSymbol local)
                        columnBySymbol[local] = column;
            if (columnBySymbol.Count != arrays.Count) return null;

            if (!IntForLoop.TryAnalyze(loop, model, out var control) || control.Step != 1
                || model.GetConstantValue(control.Start).Value is not int start || start == int.MinValue)
                return null;
            if (!TryGetEntityRange(control, model, columnBySymbol, method, out int exclusiveEndOffset)) return null;
            if (methodStatements.Any(statement => statement != loop
                && !(statement is LocalDeclarationStatementSyntax declaration
                    && declaration.Declaration.Variables.All(variable =>
                        model.GetDeclaredSymbol(variable) is ILocalSymbol local && columnBySymbol.ContainsKey(local)))))
                return null;

            var counter = model.GetDeclaredSymbol(loop.Declaration!.Variables[0]);
            var nodes = loop.Statement.DescendantNodesAndSelf().ToArray();
            var jobType = model.GetDeclaredSymbol(method)?.ContainingType;
            bool WritesJob(ExpressionSyntax target) => target.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(expression =>
                model.GetSymbolInfo(expression).Symbol is IFieldSymbol field
                && SymbolEqualityComparer.Default.Equals(field.ContainingType, jobType));
            if (nodes.OfType<AssignmentExpressionSyntax>().Any(assignment => WritesJob(assignment.Left))) return null;
            foreach (var increment in nodes.OfType<ExpressionSyntax>().Where(expression =>
                expression.IsKind(SyntaxKind.PreIncrementExpression) || expression.IsKind(SyntaxKind.PreDecrementExpression)
                || expression.IsKind(SyntaxKind.PostIncrementExpression) || expression.IsKind(SyntaxKind.PostDecrementExpression)))
                if (WritesJob(increment)) return null;

            if (nodes.Any(node => node is RefExpressionSyntax
                || node.IsKind(SyntaxKind.PointerMemberAccessExpression)
                || node is ArgumentSyntax argument && argument.RefOrOutKeyword.RawKind != 0
                || node is PrefixUnaryExpressionSyntax prefix
                    && (prefix.IsKind(SyntaxKind.AddressOfExpression) || prefix.IsKind(SyntaxKind.PointerIndirectionExpression))))
                return null;
            foreach (var transfer in nodes.Where(node => node is BreakStatementSyntax || node is ContinueStatementSyntax))
            {
                if (transfer.Ancestors().FirstOrDefault(node => node is ForStatementSyntax
                    || node is WhileStatementSyntax || node is DoStatementSyntax) != loop) continue;
                if (transfer is BreakStatementSyntax
                    && transfer.Ancestors().TakeWhile(ancestor => ancestor != loop)
                        .Any(ancestor => ancestor is SwitchStatementSyntax)) continue;
                if (transfer is BreakStatementSyntax) return null;
            }
            var counterOffsets = CollectCounterIndexOffsets(nodes, model, counter);
            var flowAccessOffsets = CollectMutableIndexAccessOffsets(loop.Statement, model, counterOffsets);
            var accessDetails = new List<(ElementAccessExpressionSyntax Syntax, SimdChunkColumn Column,
                int Offset, bool Written)>();
            foreach (var access in nodes.OfType<ElementAccessExpressionSyntax>())
            {
                if (access.Expression is not IdentifierNameSyntax array
                    || model.GetSymbolInfo(array).Symbol is not ISymbol owner || !columnBySymbol.ContainsKey(owner)
                    || access.ArgumentList.Arguments.Count != 1
                    || (!flowAccessOffsets.TryGetValue(access, out int indexOffset)
                        && !TryGetCounterIndexOffset(access.ArgumentList.Arguments[0].Expression,
                            counterOffsets, model, out indexOffset))
                    || indexOffset < -start || indexOffset > -exclusiveEndOffset)
                    return null;
                bool written = IsWriteTarget(access);
                accessDetails.Add((access, columnBySymbol[owner], indexOffset, written));
            }
            foreach (var component in accessDetails.GroupBy(detail => detail.Column.ComponentIndex))
            {
                int shift = component.First().Offset;
                if (component.Any(detail => detail.Written)
                    && component.Any(detail => detail.Offset != shift)) return null;
            }
            var accesses = accessDetails.Select(detail =>
            {
                var (access, column, indexOffset, written) = detail;
                bool simpleWrite = written && access.Parent is AssignmentExpressionSyntax assignment
                    && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression);
                return new SimdChunkAccess(column, access, !simpleWrite, written,
                    FieldPath(access, model), indexOffset);
            }).ToArray();
            var copies = CollectCopies(nodes, columnBySymbol, model, loop);
            bool canDecomposeCopies = copies.All(copy => copy.CanDecompose);
            return new SimdChunkModel(loop, columnModels, accesses, copies, canDecomposeCopies,
                start, exclusiveEndOffset);
        }
    }
}
