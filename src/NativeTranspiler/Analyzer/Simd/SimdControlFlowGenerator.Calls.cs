using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class SimdControlFlowGenerator
    {

        private string TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, invocation) as IMethodSymbol;
            if (symbol == null)
            {
                return $"/*{UnsupportedMarkers.Expr}SIMD_UnresolvedCall*/ 0";
            }

            string containingType = symbol.ContainingType?.ToDisplayString() ?? "";
            string methodName = symbol.Name;

            // EntJoy.Mathematics.math functions
            if (containingType == "EntJoy.Mathematics.math")
            {
                return TranslateMathFunction(symbol, invocation);
            }

            // System.MathF / System.Math
            if (SystemMathCall.IsMapped(symbol))
            {
                return TranslateSystemMathCall(symbol, invocation);
            }

            // NativeArray.GetUnsafePtr
            if (NativeTranspiler.IsEntJoyContainerNamed(symbol.ContainingType, Config.NativeArray) && methodName == Config.GetUnsafePtr)
            {
                if (invocation.Expression is MemberAccessExpressionSyntax ma
                    && ma.Expression is IdentifierNameSyntax id)
                {
                    return NativeArrayBase(id, id.Identifier.Text);
                }
            }

            // UnsafeUtility.ArrayElementAsRef<T>(ptr, i) — 求值上下文（写上下文在 TranslateAssignment）
            if (InvocationName(invocation) == Config.ArrayElementAsRef && TryGetArrayElementAsRef(invocation) is { } asRefRead)
                return TranslateArrayElementAsRefValue(asRefRead.ElemType, asRefRead.PtrExpr, asRefRead.IdxExpr);

            // Fallback: emit as regular function call
            string funcCall = "";
            if (invocation.Expression is MemberAccessExpressionSyntax member)
            {
                funcCall = $"{TranslateExpression(member.Expression)}.{methodName}(";
            }
            else
            {
                funcCall = $"{methodName}(";
            }

            for (int i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
            {
                if (i > 0) funcCall += ", ";
                funcCall += TranslateExpression(invocation.ArgumentList.Arguments[i].Expression);
            }
            funcCall += ")";
            return funcCall;
        }

        private string TranslateMathFunction(IMethodSymbol method, InvocationExpressionSyntax invocation)
            => TranslateMathArguments(method, invocation,
                (_, values) => $"EntJoy::Mathematics::{method.Name}({string.Join(", ", values)})");

        private string TranslateMathArguments(IMethodSymbol method, InvocationExpressionSyntax invocation,
            System.Func<ArgumentSyntax[], string[], string> emit)
        {
            var source = invocation.ArgumentList.Arguments;
            var args = SourceSyntax.ParameterOrder(method, invocation);
            var values = args.Select((arg, i) =>
            {
                var constant = SourceSyntax.Constant(_semanticModel, arg.Expression);
                return method.Parameters[i].Type.TypeKind == TypeKind.Enum && constant.HasValue
                    ? System.Convert.ToInt32(constant.Value).ToString()
                    : TranslateEntJoyMathArgument(arg.Expression);
            }).ToArray();
            if (source.Count <= 1 || !source.Any(arg => StatementTranslator.HasSideEffects(arg.Expression)))
                return emit(args, values);

            var result = new StringBuilder("([&] { ");
            var temporaries = new string[values.Length];
            for (int i = 0; i < source.Count; ++i)
            {
                int ordinal = System.Array.IndexOf(args, source[i]);
                temporaries[ordinal] = "__ej_arg_" + i;
                result.Append("const auto ").Append(temporaries[ordinal]).Append(" = (").Append(values[ordinal]).Append("); ");
            }
            return result.Append("return ").Append(emit(args, temporaries)).Append("; }())").ToString();
        }

        private string TranslateEntJoyMathArgument(ExpressionSyntax expression)
        {
            string value = TranslateExpression(expression);
            if (SourceSyntax.Original(_semanticModel, expression) is not ExpressionSyntax source)
                return value;
            var type = _semanticModel.GetTypeInfo(source);
            if (type.ConvertedType == null || SymbolEqualityComparer.Default.Equals(type.Type, type.ConvertedType))
                return value;
            string target = NativeTranspiler.MapCSharpTypeToCpp(type.ConvertedType);
            if (_varAnalyzer.ClassifyExpression(expression) < VarKind.Varying)
                return $"static_cast<{target}>({value})";
            if (type.ConvertedType.SpecialType == SpecialType.System_Double)
                return ToDoubleVector(value, expression);
            if (type.ConvertedType.SpecialType == SpecialType.System_Single)
                return $"static_cast<simd_value<float>>({value})";
            return value;
        }

        private string TranslateSystemMathCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            return TranslateMathArguments(method, invocation, (args, values) =>
            {
                bool anyVarying = args.Any(arg => _varAnalyzer.ClassifyExpression(arg.Expression) >= VarKind.Varying);
                if (!anyVarying)
                    return $"{SystemMathCall.CppFunction(method, useFastMath: false, _simdMathPrecision)}({string.Join(", ", values)})";

                var type = method.Parameters[0].Type.SpecialType;
                string name = method.Name;
                string a = values[0];
                if (type == SpecialType.System_Double)
                {
                    if (name == "Sqrt") return $"simd_value<double>({a}).sqrt()";
                    string function = SystemMathCall.CppFunction(method, useFastMath: false);
                    var lanes = method.Parameters.Select((parameter, i) =>
                        parameter.Type.SpecialType == SpecialType.System_Double ? i : -1).Where(i => i >= 0).ToArray();
                    var arguments = values.Select((value, i) => lanes.Contains(i) ? $"__ej_lane_{i}" : value);
                    var parameters = lanes.Select(i => $"double __ej_lane_{i}");
                    var vectors = lanes.Select(i => $"simd_value<double>({values[i]})");
                    return $"map_simd_double([&]({string.Join(", ", parameters)}) {{ return {function}({string.Join(", ", arguments)}); }}, {string.Join(", ", vectors)})";
                }
                if (name is "Min" or "Max")
                {
                    string function = name.ToLowerInvariant();
                    return type == SpecialType.System_Single
                        ? $"EntJoy::Mathematics::{function}IeeeF({a}, {values[1]})"
                        : $"simd_{function}({a}, {values[1]})";
                }
                if (name == "Clamp")
                {
                    string elementType = type == SpecialType.System_Single ? "float" : "int";
                    return $"EntJoy::Mathematics::clampOrdered<{elementType}>({a}, {values[1]}, {values[2]})";
                }
                if (name == "Round" && values.Length > 1)
                    return $"{SystemMathCall.CppFunction(method, useFastMath: false)}({string.Join(", ", values)})";

                string registers = string.Join(", ", values.Select(value => $"simd_value<float>({value}).v"));
                if (name == "IsNaN") return $"simd_mask{{ n_is_nan_ps({registers}) }}";
                if (name == "IsInfinity") return $"(simd_value<float>{{ n_fabs_ps({registers}) }} == INFINITY)";
                if (name == "Log" && values.Length == 2)
                    return $"simd_value<float>{{ entjoy_simd_math::map_lanes<EntJoy::Mathematics::logBase<float>>({registers}) }}";
                if (SystemMathCall.UsesMathLibrary(name))
                    return $"simd_value<float>{{ {SystemMathCall.CppVectorKernel(name, _simdMathPrecision)}({registers}) }}";
                string native = name switch
                {
                    "Abs" => "fabs",
                    "Ceiling" => "ceil",
                    "Truncate" => "trunc",
                    _ => name.ToLowerInvariant()
                };
                return $"simd_value<float>{{ n_{native}_ps({registers}) }}";
            });
        }

        /// <summary>取被调用方法名（`X.M(...)` 或 `M(...)`）。</summary>
        private static string InvocationName(ExpressionSyntax expr) => expr switch
        {
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
            IdentifierNameSyntax id => id.Identifier.Text,
            _ => ""
        };

        /// <summary>Check if an invocation is a gather/gathf call (produces clamped indices).</summary>
        private static bool IsGatherCall(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is IdentifierNameSyntax id)
                return id.Identifier.Text == "gather" || id.Identifier.Text == "gathf";
            if (inv.Expression is MemberAccessExpressionSyntax ma)
                return ma.Name.Identifier.Text == "gather" || ma.Name.Identifier.Text == "gathf";
            return false;
        }
    }
}
