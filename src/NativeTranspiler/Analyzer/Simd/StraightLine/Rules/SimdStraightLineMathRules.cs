using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    internal enum SimdMathSurface
    {
        System,
        EntJoy
    }

    /// <summary>从调用语法与 Roslyn 模型识别 StraightLine 支持的数学面；不持有 lowering 状态。</summary>
    internal static class SimdStraightLineMathRules
    {
        internal static ArgumentSyntax[]? OrderedInvocationArguments(SemanticModel? model, InvocationExpressionSyntax invocation)
        {
            var arguments = invocation.ArgumentList.Arguments;
            if (!arguments.Any(argument => argument.NameColon != null)) return null;
            if (model?.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return null;
            var ordered = new ArgumentSyntax?[arguments.Count];
            var nextPositional = 0;
            foreach (var argument in arguments)
            {
                int index;
                if (argument.NameColon == null)
                {
                    while (nextPositional < ordered.Length && ordered[nextPositional] != null) nextPositional++;
                    if (nextPositional >= ordered.Length) return null;
                    index = nextPositional++;
                }
                else
                {
                    var argumentName = argument.NameColon.Name.Identifier.Text;
                    index = -1;
                    for (var parameterIndex = 0; parameterIndex < method.Parameters.Length; parameterIndex++)
                    {
                        if (method.Parameters[parameterIndex].Name != argumentName) continue;
                        index = parameterIndex;
                        break;
                    }
                    if (index < 0 || index >= ordered.Length || ordered[index] != null) return null;
                }
                ordered[index] = argument;
            }
            var result = new ArgumentSyntax[ordered.Length];
            for (var index = 0; index < ordered.Length; index++)
            {
                if (ordered[index] == null) return null;
                result[index] = ordered[index]!;
            }
            return result;
        }

        internal static bool TryGetMinMaxMathName(SemanticModel? model, InvocationExpressionSyntax invocation, out string name)
        {
            name = "";
            var method = model?.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            if (method != null)
            {
                name = method.Name;
                if (SimdMathCapabilities.IsEntJoyMath(method))
                    return name is "min" or "max";
                return SimdMathCapabilities.IsMapped(method) && name is "Min" or "Max";
            }
            if (invocation.Expression is not MemberAccessExpressionSyntax member) return false;
            if (!SimdMathCapabilities.IsEntJoyMathType(model?.GetTypeInfo(member.Expression).Type)) return false;
            name = member.Name.Identifier.Text;
            return name is "min" or "max";
        }

        internal static bool TryGetPredicateMathCall(SemanticModel? model, InvocationExpressionSyntax invocation,
            out SimdStraightLineBaseKind baseKind, out string name)
        {
            baseKind = default;
            name = "";
            var method = model?.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            if (method == null || !SimdMathCapabilities.IsMapped(method)
                || method.Parameters.Length != 1 || method.Name is not ("IsNaN" or "IsInfinity")) return false;
            if (method.Parameters[0].Type.SpecialType == SpecialType.System_Single)
                baseKind = SimdStraightLineBaseKind.Float;
            else if (method.Parameters[0].Type.SpecialType == SpecialType.System_Double)
                baseKind = SimdStraightLineBaseKind.Double;
            else return false;
            name = method.Name == "IsNaN" ? "isNaN" : "isInfinity";
            return true;
        }

        internal static bool TryClassifyMathCall(SemanticModel? model, InvocationExpressionSyntax invocation, out SimdMathSurface surface)
        {
            surface = default;
            var method = model?.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            if (method != null)
            {
                if (SimdMathCapabilities.IsMapped(method))
                {
                    surface = SimdMathSurface.System;
                    return true;
                }
                if (SimdMathCapabilities.IsEntJoyMath(method))
                {
                    surface = SimdMathSurface.EntJoy;
                    return true;
                }
            }
            if (invocation.Expression is not MemberAccessExpressionSyntax member) return false;
            var receiverType = model?.GetTypeInfo(member.Expression).Type;
            if (SimdMathCapabilities.IsEntJoyMathType(receiverType))
            {
                surface = SimdMathSurface.EntJoy;
                return true;
            }
            if (SimdMathCapabilities.IsSystemMathType(receiverType))
            {
                surface = SimdMathSurface.System;
                return true;
            }
            return false;
        }
    }
}
