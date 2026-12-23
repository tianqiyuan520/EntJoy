using System.Text;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>SIMD lowering for a static int sum loop over one NativeArray parameter.</summary>
    internal static class CppStaticSumGenerator
    {
        internal const string ProvenanceMarker = AutoSimdProvenance.IntegerSumHeader;

        public static bool TryGenerate(MethodDeclarationSyntax syntax, SemanticModel model, IMethodSymbol method,
            CppPointerStatementTranslator translator, out string code)
        {
            code = "";
            if (!method.IsStatic || method.ReturnType.SpecialType != SpecialType.System_Int32
                || syntax.Body is not { Statements.Count: 3 } body) return false;
            if (body.Statements[0] is not LocalDeclarationStatementSyntax declaration
                || declaration.Declaration.Variables.Count != 1
                || !IsInt32Type(declaration.Declaration.Type, model)
                || declaration.Declaration.Variables[0].Initializer?.Value is not { } initializer
                || model.GetConstantValue(initializer).Value is not int initialValue) return false;
            var sumVariable = declaration.Declaration.Variables[0];
            if (model.GetDeclaredSymbol(sumVariable) is not ILocalSymbol sumSymbol) return false;
            var arrayParameters = method.Parameters
                .Where(parameter => NativeTranspiler.IsEntJoyContainerNamed(parameter.Type, Config.NativeArray)
                    && parameter.RefKind == RefKind.None
                    && NativeTranspiler.GetContainerElementType(parameter.Type).SpecialType == SpecialType.System_Int32)
                .ToArray();
            if (arrayParameters.Length != 1) return false;
            foreach (var parameter in method.Parameters)
            {
                if (SymbolEqualityComparer.Default.Equals(parameter, arrayParameters[0])) continue;
                if (parameter.RefKind != RefKind.None
                    || parameter.Type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Single
                        or SpecialType.System_Double or SpecialType.System_Boolean)) return false;
            }
            if (body.Statements[1] is not ForStatementSyntax loop
                || loop.Declaration is not { Variables.Count: 1 } loopDeclaration
                || !IsInt32Type(loopDeclaration.Type, model)
                || loopDeclaration.Variables[0] is not { } loopVariable
                || model.GetDeclaredSymbol(loopVariable) is not ILocalSymbol loopSymbol
                || !IntForLoop.TryAnalyze(loop, model, out var control)
                || control.Step != 1 || control.Comparison != SyntaxKind.LessThanExpression
                || model.GetConstantValue(control.Start).Value is not int start || start != 0
                || control.Bound is not IdentifierNameSyntax boundName
                || model.GetSymbolInfo(boundName).Symbol is not IParameterSymbol boundSymbol
                || boundSymbol.Type.SpecialType != SpecialType.System_Int32
                || !method.Parameters.Contains(boundSymbol, SymbolEqualityComparer.Default)
                || loop.Incrementors.Count != 1
                || loop.Incrementors[0] is not PostfixUnaryExpressionSyntax increment
                || !increment.IsKind(SyntaxKind.PostIncrementExpression)
                || SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(increment.Operand).Symbol, loopSymbol) == false)
                return false;
            if (loop.Statement is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                || !assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                || assignment.Left is not IdentifierNameSyntax accumulated
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(accumulated).Symbol, sumSymbol)
                || assignment.Right is not ElementAccessExpressionSyntax read
                || read.Expression is not IdentifierNameSyntax arrayName
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(arrayName).Symbol, arrayParameters[0])
                || read.ArgumentList.Arguments.Count != 1
                || read.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax loopIndex
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(loopIndex).Symbol, loopSymbol))
                return false;
            if (body.Statements[2] is not ReturnStatementSyntax { Expression: { } returnExpression }
                || !IsPureReturn(returnExpression, model, sumSymbol))
                return false;

            string sumName = sumVariable.Identifier.Text;
            string indexName = loopVariable.Identifier.Text;
            string boundNameText = boundSymbol.Name;
            string arrayNameText = arrayParameters[0].Name;
            string initialText = initialValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string returnText = translator.TranslateExpressionToString(returnExpression).Trim();
            var sb = new StringBuilder();
            void Line(string text) => sb.Append("    ").AppendLine(text);

            Line(ProvenanceMarker);
            Line($"int {sumName} = {initialText};");
            Line($"int __entjoy_sum_end = g_simdWidthInt == NSIMD_WIDTH ? {boundNameText} - ({boundNameText} % NSIMD_WIDTH) : 0;");
            Line("if (__entjoy_sum_end > 0)");
            Line("{");
            Line("    simd_value<int> __entjoy_sum_vec = simd_value<int>::broadcast(0);");
            Line("    for (int __entjoy_sum_offset = 0; __entjoy_sum_offset < __entjoy_sum_end; __entjoy_sum_offset += NSIMD_WIDTH)");
            Line("        __entjoy_sum_vec = __entjoy_sum_vec + simd_value<int>::load(" + arrayNameText + "_ptr + __entjoy_sum_offset);");
            Line($"    {sumName} = {initialText} + hsum(__entjoy_sum_vec);");
            Line("}");
            Line($"for (int {indexName} = __entjoy_sum_end; {indexName} < {boundNameText}; ++{indexName})");
            Line($"    {sumName} += {arrayNameText}_ptr[{indexName}];");
            Line($"return {returnText};");
            code = sb.ToString();
            return true;
        }

        private static bool IsPureReturn(ExpressionSyntax expression, SemanticModel model, ISymbol sumSymbol)
        {
            switch (expression)
            {
                case LiteralExpressionSyntax literal:
                    return literal.IsKind(SyntaxKind.NumericLiteralExpression);
                case IdentifierNameSyntax identifier:
                    var symbol = model.GetSymbolInfo(identifier).Symbol;
                    return SymbolEqualityComparer.Default.Equals(symbol, sumSymbol)
                        || symbol is IParameterSymbol { RefKind: RefKind.None } parameter
                            && parameter.Type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Single
                                or SpecialType.System_Double or SpecialType.System_Boolean;
                case ParenthesizedExpressionSyntax parenthesized:
                    return IsPureReturn(parenthesized.Expression, model, sumSymbol);
                case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.UnaryMinusExpression)
                    || prefix.IsKind(SyntaxKind.UnaryPlusExpression) || prefix.IsKind(SyntaxKind.BitwiseNotExpression):
                    return IsPureReturn(prefix.Operand, model, sumSymbol);
                case CastExpressionSyntax cast when IsInt32Type(cast.Type, model):
                    return IsPureReturn(cast.Expression, model, sumSymbol);
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression)
                    || binary.IsKind(SyntaxKind.SubtractExpression) || binary.IsKind(SyntaxKind.MultiplyExpression)
                    || binary.IsKind(SyntaxKind.DivideExpression) || binary.IsKind(SyntaxKind.ModuloExpression)
                    || binary.IsKind(SyntaxKind.BitwiseAndExpression) || binary.IsKind(SyntaxKind.BitwiseOrExpression)
                    || binary.IsKind(SyntaxKind.ExclusiveOrExpression) || binary.IsKind(SyntaxKind.LeftShiftExpression)
                    || binary.IsKind(SyntaxKind.RightShiftExpression):
                    return IsPureReturn(binary.Left, model, sumSymbol) && IsPureReturn(binary.Right, model, sumSymbol);
                default:
                    return false;
            }
        }

        private static bool IsInt32Type(TypeSyntax type, SemanticModel model)
            => model.GetTypeInfo(type).Type?.SpecialType == SpecialType.System_Int32
                || type is PredefinedTypeSyntax predefined
                    && predefined.Keyword.IsKind(SyntaxKind.IntKeyword);
    }
}
