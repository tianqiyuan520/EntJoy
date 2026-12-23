using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdMathGateTests
{
    [Fact]
    public void IJobLocalLoopVectorizesBesideFallibleMathSibling()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FallibleSiblingJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        int absolute = Math.Abs(Input[0]);
        for (int i = 1; i < Count; i++) Output[i] = Input[i] * 2 + 1;
        Output[0] = absolute;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.Contains("int absolute =", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobCandidateLoopWithDirectIntAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FallibleLoopJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Abs(Input[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("== (-2147483647 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticLocalLoopVectorizesBesideFallibleMathSibling()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class FallibleSiblingStatic
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Run(NativeArray<int> input, NativeArray<int> output, int count)
    {
        int absolute = Math.Abs(input[0]);
        for (int i = 1; i < count; i++) output[i] = input[i] * 2 + 1;
        output[0] = absolute;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ParallelForBatchWithDirectIntAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FallibleBatchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Abs(Input[index]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticDirectIntAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticIntAbsProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ApplyAbs(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Abs(input[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("input_ptr[__autosimd_abs_scan] == (-2147483647 - 1)", result.Cpp);
        Assert.Contains("if (arraysDisjoint && __autosimd_no_abs_overflow)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void DirectIntAbsMixedWithFloatSignVectorizesWithCombinedGuards()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MixedFallibleJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<float> Other;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Abs(Input[i]) + Math.Sign(Other[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_nan = true;", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("std::isnan(", result.Cpp);
        Assert.Contains("== (-2147483647 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_nan && __autosimd_no_abs_overflow)", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobDirectSByteAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SByteAbsJob : IJob
{
    public NativeArray<sbyte> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Abs(Input[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow_sbyte = true;", result.Cpp);
        Assert.Contains("== (-127 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow_sbyte)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ParallelForBatchDirectShortAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ShortAbsBatchJob : IJobParallelFor
{
    public NativeArray<short> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Abs(Input[index]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow_short = true;", result.Cpp);
        Assert.Contains("== (-32767 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow_short)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void MixedSignedAbsKindsVectorizeWithCombinedOverflowGuards()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MixedNarrowAbsJob : IJob
{
    public NativeArray<sbyte> Narrow;
    public NativeArray<short> Words;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Abs(Narrow[i]) + Math.Abs(Words[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow_sbyte = true;", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow_short = true;", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow_sbyte && __autosimd_no_abs_overflow_short)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void DirectAbsAndRuntimeRoundDigitsVectorizeWithCombinedGuards()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MixedDirectRuntimeMathJob : IJob
{
    public NativeArray<int> Values;
    public NativeArray<float> Floats;
    public NativeArray<int> Output;
    public int Digits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Abs(Values[i]) + (int)MathF.Round(Floats[i], Digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Digits < 0 || Digits > 6) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow && __autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticDirectSByteAbsStaysScalarOutsideStraightLineElementTypes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticSByteAbsProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ApplyAbs(NativeArray<sbyte> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Abs(input[i]);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobRuntimeIntClampVectorizesWithUniformBoundsGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RuntimeClampJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Min;
    public int Max;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Clamp(Input[i], Min, Max);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Min > Max) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("clampOrdered<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ParallelForBatchRuntimeRoundDigitsVectorizesWithUniformDigitsGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RuntimeRoundBatchJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public void Execute(int index)
    {
        Output[index] = MathF.Round(Input[index], Digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Digits < 0 || Digits > 6) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticRuntimeIntClampVectorizesWithUniformBoundsGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticRuntimeClampProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Apply(NativeArray<int> input, NativeArray<int> output, int count, int min, int max)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Clamp(input[i], min, max);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (min > max) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("clampOrdered<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticRuntimeRoundDigitsVectorizesWithUniformDigitsGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticRuntimeRoundProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Apply(NativeArray<float> input, NativeArray<float> output, int count, int digits)
    {
        for (int i = 0; i < count; i++) output[i] = MathF.Round(input[i], digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (digits < 0 || digits > 6) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeRoundDigitsThroughReadOnlyLocalAliasVectorizesWithSourceGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AliasedDigitsJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public int Count;
    public void Execute()
    {
        int digits = Digits;
        for (int i = 0; i < Count; i++) Output[i] = MathF.Round(Input[i], digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Digits < 0 || Digits > 6) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeRoundDigitsThroughMutatedLocalAliasStaysScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MutatedAliasDigitsJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public int Count;
    public void Execute()
    {
        int digits = Digits;
        digits += 1;
        for (int i = 0; i < Count; i++) Output[i] = MathF.Round(Input[i], digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeClampBoundsMutatedInLoopStaysScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MutatedBoundsJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Min;
    public int Max;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Min++;
            Output[i] = Math.Clamp(Input[i], Min, Max);
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeClampMixedConstantAndFieldBoundVectorizesWithGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MixedBoundClampJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Max;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Clamp(Input[i], 0, Max);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (static_cast<int>(0) > Max) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("clampOrdered<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeDoubleRoundDigitsVectorizesWithFifteenDigitGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RuntimeDoubleRoundJob : IJob
{
    public NativeArray<double> Input;
    public NativeArray<double> Output;
    public int Digits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Round(Input[i], Digits);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Digits < 0 || Digits > 15) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeMidpointRoundingFromIntFieldVectorizesWithModeGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RuntimeRoundModeJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Mode;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = MathF.Round(Input[i], (MidpointRounding)Mode);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Mode < 0 || Mode > 4) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundMode", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RuntimeEnumFieldDigitsAndModeVectorizeWithCombinedChecks()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RuntimeRoundDigitsModeJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public MidpointRounding Mode;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = MathF.Round(Input[i], Digits, Mode);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Digits < 0 || Digits > 6) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (Mode < 0 || Mode > 4) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundDigitsMode", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticRuntimeEnumModeVectorizesWithModeGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticRuntimeModeProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Apply(NativeArray<float> input, NativeArray<float> output, int count, MidpointRounding mode)
    {
        for (int i = 0; i < count; i++) output[i] = MathF.Round(input[i], mode);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (mode < 0 || mode > 4) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("roundMode", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void CandidateLoopCallingFallibleStaticHelperStaysScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class FallibleHelperProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Run(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Absolute(input[i]);
    }
    [NativeTranspile]
    public static int Absolute(int value) => Math.Abs(value);
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
    }
}
