using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace NativeTranspiler.Analyzer.Common
{
    internal static class SystemMathCall
    {
        private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<ISymbol, bool>> ScalarRequirements = new();

        internal static bool IsMapped(IMethodSymbol method) =>
            NativeApiSurface.TryGetMappedKind(method.ContainingType.ToDisplayString() + "." + method.Name, out var kind)
            && kind == NativeApiSurface.ApiKind.SystemMath;

        internal static string RoundVariant(IMethodSymbol method)
        {
            if (method.Parameters.Length == 1) return "";
            if (method.Parameters.Length == 3) return "digits_mode";
            return method.Parameters[1].Type.SpecialType == SpecialType.System_Int32 ? "digits" : "mode";
        }

        internal static string CppFunction(IMethodSymbol method, bool useFastMath,
            NativeTranspiler.SimdMathPrecision? precision = null)
        {
            var name = method.Name;
            var type = method.Parameters[0].Type.SpecialType;
            if (type == SpecialType.System_Single && !(name == "Log" && method.Parameters.Length == 2))
            {
                if (useFastMath && (name == "Sqrt" || precision == null && name is "Sin" or "Cos" or "Log" or "Log10"))
                    return "EntJoy::FastMath::" + name;
                var tier = precision ?? (useFastMath ? NativeTranspiler.SimdMathPrecision.Fastest : NativeTranspiler.SimdMathPrecision.IEEE);
                if (tier != NativeTranspiler.SimdMathPrecision.IEEE && UsesMathLibrary(name))
                    return $"entjoy_simd_math::scalar<{CppVectorKernel(name, tier)}>";
            }
            const string math = "EntJoy::Mathematics::";
            return name switch
            {
                "Min" or "Max" when type == SpecialType.System_Single => math + name.ToLowerInvariant() + "IeeeF",
                "Min" or "Max" when type == SpecialType.System_Double => math + name.ToLowerInvariant() + "Ieee",
                "Min" or "Max" => "std::" + name.ToLowerInvariant() + "<"
                    + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "Round" => math + (RoundVariant(method) switch
                {
                    "digits" => "roundDigits",
                    "mode" => "roundMode",
                    "digits_mode" => "roundDigitsMode",
                    _ => "roundToEven"
                }),
                "Clamp" => math + "clampOrdered<" + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "Abs" when IsSignedInteger(type) => math + "absSigned<" + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "Log" when method.Parameters.Length == 2 => math + (type == SpecialType.System_Single ? "logBase<float>" : "logBase<double>"),
                "Ceiling" => "std::ceil",
                "Truncate" => "std::trunc",
                "IsInfinity" => "std::isinf",
                _ => "std::" + name.ToLowerInvariant()
            };
        }

        internal static string CppVectorKernel(string name, NativeTranspiler.SimdMathPrecision precision)
        {
            string tier = precision switch
            {
                NativeTranspiler.SimdMathPrecision.Fastest => "Fastest",
                NativeTranspiler.SimdMathPrecision.High => "High",
                _ => "IEEE"
            };
            return $"entjoy_simd_math::{tier}::{name.ToLowerInvariant()}";
        }

        internal static bool UsesMathLibrary(string name) => name is "Acos" or "Asin" or "Atan" or "Atan2"
            or "Cos" or "Cosh" or "Exp" or "Log" or "Log10" or "Pow" or "Sin" or "Sinh" or "Tan" or "Tanh";

        internal static bool HasUnsupportedType(IMethodSymbol method)
            => method.Parameters[0].Type.SpecialType is SpecialType.System_Decimal
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

        private static bool IsSignedInteger(SpecialType type)
            => type is SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64;

        // Fallible expressions require scalar execution so a failing element exits before subsequent writes.
        internal static bool RequiresScalar(ISymbol entry, Compilation compilation)
            => ScalarRequirements.GetValue(compilation, _ => new(SymbolEqualityComparer.Default))
                .GetOrAdd(entry, symbol => ContainsFallibleMath(symbol, compilation));

        private static bool ContainsFallibleMath(ISymbol entry, Compilation compilation)
        {
            var pending = new Stack<IMethodSymbol>();
            var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            if (entry is IMethodSymbol method)
                pending.Push(method);
            else if (entry is INamedTypeSymbol job)
            {
                var execute = SymbolHelper.FindExecuteMethod(job);
                if (execute != null) pending.Push(execute);
            }

            while (pending.Count != 0)
            {
                var current = pending.Pop();
                if (!visited.Add(current)) continue;
                var syntax = SymbolHelper.GetMethodSyntax(current);
                var body = (SyntaxNode?)syntax?.Body ?? syntax?.ExpressionBody?.Expression;
                if (body == null) continue;
                var model = compilation.GetSemanticModel(body.SyntaxTree);
                foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target) continue;
                    if (IsMapped(target) && model.GetOperation(invocation) is IInvocationOperation call && CanThrow(call))
                        return true;
                    if (target.IsStatic && SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, compilation.Assembly)
                        && !NativeApiSurface.SkipsEmission(target.ContainingType?.ToDisplayString()))
                        pending.Push(target);
                }
            }
            return false;
        }

        private static bool CanThrow(IInvocationOperation call)
        {
            var method = call.TargetMethod;
            var type = method.Parameters[0].Type.SpecialType;

            object? Constant(int ordinal)
            {
                var value = call.Arguments.First(arg => arg.Parameter?.Ordinal == ordinal).Value.ConstantValue;
                return value.HasValue ? value.Value : null;
            }

            switch (method.Name)
            {
                case "Round":
                    for (int i = 1; i < method.Parameters.Length; i++)
                    {
                        bool digits = method.Parameters[i].Type.SpecialType == SpecialType.System_Int32;
                        int max = digits ? (type == SpecialType.System_Single ? 6 : 15) : 4;
                        if (Constant(i) is not int value || value < 0 || value > max)
                            return true;
                    }
                    break;
                case "Clamp":
                    if (Constant(1) is not IComparable lo || Constant(2) is not object hi)
                        return true;
                    return lo switch
                    {
                        float f => f > (float)hi,
                        double d => d > (double)hi,
                        _ => lo.CompareTo(hi) > 0
                    };
                case "Abs" when IsSignedInteger(type):
                    long minimum = type switch
                    {
                        SpecialType.System_SByte => sbyte.MinValue,
                        SpecialType.System_Int16 => short.MinValue,
                        SpecialType.System_Int32 => int.MinValue,
                        _ => long.MinValue
                    };
                    return Constant(0) is not object number || Convert.ToInt64(number) == minimum;
            }
            return false;
        }
    }
}
