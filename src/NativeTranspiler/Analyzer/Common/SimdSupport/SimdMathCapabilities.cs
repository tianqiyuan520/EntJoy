using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// System.Math/MathF capability facts shared by admission and lowering.
    /// Name tables live here; emitters still own their exact code shape.
    /// </summary>
    internal static class SimdMathCapabilities
    {
        private static readonly HashSet<string> MathLibraryNames = new(StringComparer.Ordinal)
        {
            "Acos", "Asin", "Atan", "Atan2", "Cos", "Cosh", "Exp", "Log", "Log10",
            "Pow", "Sin", "Sinh", "Tan", "Tanh"
        };

        private static readonly HashSet<string> EntJoyMathCallNames = new(StringComparer.Ordinal)
        {
            "min", "max", "clamp", "abs", "sqrt", "floor", "ceil", "round", "trunc", "lerp",
            "sin", "cos", "tan", "atan", "atan2", "asin", "acos", "exp", "log", "log2", "log10",
            "pow", "sign", "dot", "distancesq", "length", "distance", "normalize", "saturate",
            "step", "smoothstep", "fma", "mad", "rsqrt", "rcp", "frac", "mod", "fmod", "hypot",
            "deg2rad", "rad2deg", "IsNaN", "IsInfinity", "CountBits", "CountLeadingZeros",
            "CountTrailingZeros", "ReverseBits", "RotateLeft", "RotateRight", "DivRem",
            "BitIncrement", "BitDecrement", "CopySign", "FusedMultiplyAdd", "ScaleB", "Cbrt",
            "Sinh", "Cosh", "Tanh", "Asinh", "Acosh", "Atanh", "SinCos", "IEEERemainder"
        };

        internal static bool IsMapped(IMethodSymbol method) =>
            NativeApiSurface.TryGetMappedKind(
                method.ContainingType.ToDisplayString() + "." + method.Name, out var kind)
            && kind == NativeApiSurface.ApiKind.SystemMath;

        internal static bool IsEntJoyMath(IMethodSymbol? method) =>
            method?.ContainingType is { Name: "math" } type
            && type.ContainingNamespace?.ToDisplayString() == "EntJoy.Mathematics";

        internal static bool IsEntJoyMathType(ITypeSymbol? type) =>
            type is { Name: "math" } named
            && named.ContainingNamespace?.ToDisplayString() == "EntJoy.Mathematics";

        internal static bool IsSystemMathType(ITypeSymbol? type) =>
            type is { Name: "Math" or "MathF" } named
            && named.ContainingNamespace?.ToDisplayString() == "System";

        internal static bool UsesMathLibrary(string name) => MathLibraryNames.Contains(name);

        internal static bool IsEntJoyMathCall(IMethodSymbol method)
            => IsEntJoyMath(method) && EntJoyMathCallNames.Contains(method.Name);

        internal static bool SupportsVaryingOperand(IMethodSymbol method) =>
            IsMapped(method)
            && method.Parameters.Length > 0
            && (method.Parameters[0].Type.SpecialType is SpecialType.System_Double
                    or SpecialType.System_Single or SpecialType.System_Int32
                || method.Name is "Min" or "Max" or "Clamp"
                    && method.Parameters[0].Type.SpecialType is SpecialType.System_Byte
                        or SpecialType.System_SByte or SpecialType.System_Int16
                        or SpecialType.System_UInt16 or SpecialType.System_UInt32
                || (method.Name == "Sign"
                    && method.Parameters[0].Type.SpecialType is SpecialType.System_SByte
                        or SpecialType.System_Int16)
                || (method.Name == "Abs"
                    && method.Parameters[0].Type.SpecialType is SpecialType.System_SByte
                        or SpecialType.System_Int16));

        internal static bool IsSignedInteger(SpecialType type) =>
            type is SpecialType.System_SByte or SpecialType.System_Int16
                or SpecialType.System_Int32 or SpecialType.System_Int64;

        internal static bool HasUnsupportedType(IMethodSymbol method) =>
            method.Parameters.Length > 0
            && method.Parameters[0].Type.SpecialType is SpecialType.System_Decimal
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

        internal static bool CanThrow(IInvocationOperation call)
        {
            var method = call.TargetMethod;
            if (method.Parameters.Length == 0) return false;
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
                case "Sign" when type is not (SpecialType.System_Int32
                    or SpecialType.System_SByte or SpecialType.System_Int16):
                    return true;
            }
            return false;
        }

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
                    return $"EntJoy::Mathematics::Simd::scalar<{CppVectorKernel(name, tier)}>";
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
                "Clamp" when type != SpecialType.System_Single && type != SpecialType.System_Double
                    && type != SpecialType.System_Int32
                    => BuildScalarClampLambda(NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type)),
                "Clamp" => math + "clampOrdered<" + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "Abs" when IsSignedInteger(type) => math + "absSigned<" + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "Sign" when IsSignedInteger(type) || type is SpecialType.System_Single or SpecialType.System_Double
                    => math + "sign<" + NativeTranspiler.MapCSharpTypeToCpp(method.Parameters[0].Type) + ">",
                "IEEERemainder" => "std::remainder",
                "Log" when method.Parameters.Length == 2 => math + (type == SpecialType.System_Single ? "logBase<float>" : "logBase<double>"),
                "Ceiling" => "std::ceil",
                "Truncate" => "std::trunc",
                "IsInfinity" => "std::isinf",
                _ => "std::" + name.ToLowerInvariant()
            };
        }

        private static string BuildScalarClampLambda(string cppType)
            => "([](" + cppType + " value, " + cppType + " minimum, " + cppType + " maximum) -> " + cppType
                + " { if (minimum > maximum) throw EntJoy::ExecutionError{ EntJoy::ExecutionErrorKind::Argument, "
                + "\"Minimum cannot be greater than maximum.\" }; return value < minimum ? minimum "
                + ": (value > maximum ? maximum : value); })";

        internal static string CppVectorKernel(string name, NativeTranspiler.SimdMathPrecision precision)
        {
            string tier = precision switch
            {
                NativeTranspiler.SimdMathPrecision.Fastest => "Fastest",
                NativeTranspiler.SimdMathPrecision.High => "High",
                _ => "IEEE"
            };
            return $"EntJoy::Mathematics::Simd::{tier}::{name.ToLowerInvariant()}";
        }
    }
}
