using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeTranspiler.Analyzer.Common
{
    internal static class SimdIndexExpression
    {
        public static ExpressionSyntax Unwrap(ExpressionSyntax expression)
        {
            while (true)
            {
                if (expression is ParenthesizedExpressionSyntax parenthesized)
                {
                    expression = parenthesized.Expression;
                    continue;
                }
                if (expression is CheckedExpressionSyntax checkedExpression)
                {
                    expression = checkedExpression.Expression;
                    continue;
                }
                break;
            }
            return expression;
        }

        public static bool IsInjectiveCounterIndex(ExpressionSyntax expression, ISymbol counter, SemanticModel model,
            out string? indexText)
        {
            expression = Unwrap(expression);
            indexText = expression.WithoutTrivia().ToFullString();
            if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(expression).Symbol, counter)) return true;
            if (expression is not BinaryExpressionSyntax binary
                || !(binary.IsKind(SyntaxKind.AddExpression) || binary.IsKind(SyntaxKind.SubtractExpression)))
                return false;
            var left = Unwrap(binary.Left);
            var right = Unwrap(binary.Right);
            bool leftCounter = SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(left).Symbol, counter);
            bool rightCounter = SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(right).Symbol, counter);
            return binary.IsKind(SyntaxKind.AddExpression)
                ? leftCounter && model.GetConstantValue(right).HasValue
                    || rightCounter && model.GetConstantValue(left).HasValue
                : leftCounter && model.GetConstantValue(right).HasValue;
        }
    }
}
