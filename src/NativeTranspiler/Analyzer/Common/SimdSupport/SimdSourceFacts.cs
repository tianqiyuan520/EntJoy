using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace NativeTranspiler.Analyzer.Common
{
    internal sealed class SimdCandidateFacts
    {
        public SimdCandidateFacts(bool hasUnsupportedTransfer, bool writesJobState)
        {
            HasUnsupportedTransfer = hasUnsupportedTransfer;
            WritesJobState = writesJobState;
        }

        public bool HasUnsupportedTransfer { get; }
        public bool WritesJobState { get; }
    }

    internal static class SimdSourceFacts
    {
        public static SimdCandidateFacts Analyze(SyntaxNode body, SemanticModel model, INamedTypeSymbol? jobStruct)
        {
            var nodes = body.DescendantNodesAndSelf().ToArray();
            bool unsupportedTransfer = nodes.Any(node => node is ThrowStatementSyntax
                or GotoStatementSyntax or YieldStatementSyntax);
            return new SimdCandidateFacts(unsupportedTransfer,
                jobStruct != null && WritesJobState(body, model, jobStruct));
        }

        public static bool WritesJobState(SyntaxNode body, SemanticModel model, INamedTypeSymbol jobStruct)
        {
            bool IsJobField(ISymbol? symbol)
                => symbol is IFieldSymbol field
                    && (field.IsStatic || SymbolEqualityComparer.Default.Equals(field.ContainingType, jobStruct));
            foreach (var assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                if (IsJobField(model.GetSymbolInfo(assignment.Left).Symbol)) return true;
            foreach (var unary in body.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>())
                if (unary.IsKind(SyntaxKind.PreIncrementExpression) || unary.IsKind(SyntaxKind.PreDecrementExpression))
                    if (IsJobField(model.GetSymbolInfo(unary.Operand).Symbol)) return true;
            foreach (var unary in body.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>())
                if (unary.IsKind(SyntaxKind.PostIncrementExpression) || unary.IsKind(SyntaxKind.PostDecrementExpression))
                    if (IsJobField(model.GetSymbolInfo(unary.Operand).Symbol)) return true;
            foreach (var argument in body.DescendantNodes().OfType<ArgumentSyntax>())
                if (argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
                    if (IsJobField(model.GetSymbolInfo(argument.Expression).Symbol)) return true;
            return false;
        }
    }
}
