using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>Rejects batch vectorization when one collection is read at an index different from its writes.</summary>
    internal static class SimdBatchDependencies
    {
        private readonly struct Access
        {
            public Access(ExpressionSyntax index, bool isRead)
            {
                Index = index;
                IsRead = isRead;
            }

            public ExpressionSyntax Index { get; }
            public bool IsRead { get; }
        }

        public static bool TryValidate(BlockSyntax body, SemanticModel model, INamedTypeSymbol jobStruct,
            IParameterSymbol indexParameter, out string? reason)
        {
            var accesses = new Dictionary<ISymbol, List<Access>>(SymbolEqualityComparer.Default);
            foreach (var element in body.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (element.ArgumentList.Arguments.Count != 1) continue;
                var symbol = ResolveField(element.Expression, model, jobStruct);
                if (symbol == null) continue;
                if (!accesses.TryGetValue(symbol, out var list))
                {
                    list = new List<Access>();
                    accesses[symbol] = list;
                }
                var index = SimdIndexExpression.Unwrap(element.ArgumentList.Arguments[0].Expression);
                bool written = ElementIsWritten(element);
                bool read = !written || !IsSimpleAssignment(element);
                if (read) list.Add(new Access(index, true));
                if (written) list.Add(new Access(index, false));
            }

            foreach (var pair in accesses)
            {
                Access? firstWrite = null;
                foreach (var access in pair.Value)
                    if (!access.IsRead) { firstWrite = access; break; }
                if (firstWrite == null) continue;
                foreach (var access in pair.Value)
                {
                    if (!access.IsRead) continue;
                    if (!IsSafeReadWrite(access.Index, firstWrite.Value.Index, indexParameter, model))
                    {
                        reason = $"cross-index read/write dependency on {pair.Key.Name} requires scalar execution";
                        return false;
                    }
                }
            }

            reason = null;
            return true;
        }

        private static bool IsSafeReadWrite(ExpressionSyntax read, ExpressionSyntax write, IParameterSymbol indexParameter,
            SemanticModel model)
        {
            if (TryAffine(read, indexParameter, model, out var readSlope, out var readOffset)
                && TryAffine(write, indexParameter, model, out var writeSlope, out var writeOffset))
            {
                if (readSlope == 0 || readSlope != writeSlope) return false;
                if (readOffset == writeOffset) return true;
                long stride = readSlope < 0 ? -readSlope : readSlope;
                long left = ((readOffset % stride) + stride) % stride;
                long right = ((writeOffset % stride) + stride) % stride;
                return left != right;
            }
            return read.WithoutTrivia().ToString() == write.WithoutTrivia().ToString();
        }

        private static bool TryAffine(ExpressionSyntax expression, IParameterSymbol indexParameter, SemanticModel model,
            out long slope, out long offset)
        {
            slope = 0;
            offset = 0;
            expression = SimdIndexExpression.Unwrap(expression);
            if (expression is ParenthesizedExpressionSyntax parenthesized)
                return TryAffine(parenthesized.Expression, indexParameter, model, out slope, out offset);
            if (expression is CastExpressionSyntax cast)
                return TryAffine(cast.Expression, indexParameter, model, out slope, out offset);
            var constant = model.GetConstantValue(expression);
            if (constant.HasValue && constant.Value is int value)
            {
                slope = 0;
                offset = value;
                return true;
            }
            if (expression is IdentifierNameSyntax
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(expression).Symbol, indexParameter))
            {
                slope = 1;
                offset = 0;
                return true;
            }
            if (expression is PrefixUnaryExpressionSyntax prefix && prefix.Kind() == Microsoft.CodeAnalysis.CSharp.SyntaxKind.UnaryMinusExpression
                && TryAffine(prefix.Operand, indexParameter, model, out slope, out offset))
            {
                slope = -slope;
                offset = -offset;
                return true;
            }
            if (expression is not BinaryExpressionSyntax binary) return false;
            if (!TryAffine(binary.Right, indexParameter, model, out var rightSlope, out var rightOffset)) return false;
            if (binary.Kind() == Microsoft.CodeAnalysis.CSharp.SyntaxKind.MultiplyExpression)
            {
                if (!TryAffine(binary.Left, indexParameter, model, out var leftSlope, out var leftOffset)) return false;
                if (leftSlope == 0)
                {
                    slope = rightSlope * leftOffset;
                    offset = rightOffset * leftOffset;
                    return true;
                }
                if (rightSlope == 0)
                {
                    slope = leftSlope * rightOffset;
                    offset = leftOffset * rightOffset;
                    return true;
                }
                return false;
            }
            if (binary.Kind() is not (Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddExpression
                or Microsoft.CodeAnalysis.CSharp.SyntaxKind.SubtractExpression)) return false;
            if (!TryAffine(binary.Left, indexParameter, model, out var leftAddSlope, out var leftAddOffset)) return false;
            bool subtract = binary.Kind() == Microsoft.CodeAnalysis.CSharp.SyntaxKind.SubtractExpression;
            slope = leftAddSlope + (subtract ? -rightSlope : rightSlope);
            offset = leftAddOffset + (subtract ? -rightOffset : rightOffset);
            return true;
        }

        private static ISymbol? ResolveField(ExpressionSyntax expression, SemanticModel model,
            INamedTypeSymbol jobStruct)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            if (expression is not IdentifierNameSyntax && expression is not MemberAccessExpressionSyntax) return null;
            if (model.GetSymbolInfo(expression).Symbol is not IFieldSymbol field) return null;
            return SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct) ? field : null;
        }

        private static bool ElementIsWritten(ElementAccessExpressionSyntax element)
        {
            SyntaxNode node = element;
            while (node.Parent is ParenthesizedExpressionSyntax parenthesized) node = parenthesized;
            var parent = node.Parent;
            if (parent is AssignmentExpressionSyntax assignment && assignment.Left == node) return true;
            if (parent is PrefixUnaryExpressionSyntax prefix
                && prefix.Kind() is Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression
                    or Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression) return true;
            if (parent is PostfixUnaryExpressionSyntax postfix
                && postfix.Kind() is Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression
                    or Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression) return true;
            return false;
        }

        private static bool IsSimpleAssignment(ElementAccessExpressionSyntax element)
        {
            SyntaxNode node = element;
            while (node.Parent is ParenthesizedExpressionSyntax parenthesized) node = parenthesized;
            return node.Parent is AssignmentExpressionSyntax assignment
                && assignment.Left == node
                && assignment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression);
        }
    }
}
