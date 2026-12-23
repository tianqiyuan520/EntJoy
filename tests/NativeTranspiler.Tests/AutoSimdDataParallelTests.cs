using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

/// <summary>
/// AutoSIMD 的统一功能实现覆盖 IJob 顶层数据并行循环；跨迭代依赖、归约和共享元素仍需保持标量语义。
/// </summary>
public class AutoSimdDataParallelTests
{
    private static string Emit(string body) =>
        GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DataLoopJob : IJob {
    public NativeArray<float> A;
    public NativeArray<float> B;
    public NativeArray<float> Result;
    public int Count;
    public void Execute() {
        " + body + @"
    }
}").Cpp;

    [Fact]
    public void ElementwiseLoopUsesCompleteVectorBody()
    {
        var cpp = Emit("for (int i = 0; i < Count; i++) Result[i] = A[i] * B[i];");
        Assert.Contains("simdBegin", cpp);
        Assert.Contains("vectorEnd", cpp);
        Assert.Contains("simd_value<", cpp);
        Assert.Contains("simd_value<int>::sequence", cpp);
    }

    [Fact]
    public void SameTypeSameIndexViewsUseReadWriteAwareGuard()
    {
        var cpp = Emit("for (int i = 0; i < Count; i++) Result[i] = A[i] + B[i];");
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(__ej_view_A.Data, __ej_view_A.Length, __ej_view_Result.Data, __ej_view_Result.Length)", cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(__ej_view_B.Data, __ej_view_B.Length, __ej_view_Result.Data, __ej_view_Result.Length)", cpp);
    }

    [Fact]
    public void ShiftedReadViewStillRequiresDisjointRanges()
    {
        var cpp = Emit("for (int i = 0; i < Count; i++) Result[i] = A[i + 1];");
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(__ej_view_A.Data, __ej_view_A.Length, __ej_view_Result.Data, __ej_view_Result.Length)", cpp);
        Assert.DoesNotContain("ranges_disjoint_or_same_view(__ej_view_A.Data", cpp);
    }

    [Fact]
    public void StaticShiftedReadViewUsesDisjointGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class StaticShiftProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyShifted(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = input[i + 1];
    }
}");
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(input_ptr, input_length, output_ptr, output_length)", result.Cpp);
        Assert.DoesNotContain("ranges_disjoint_or_same_view(input_ptr", result.Cpp);
    }

    [Fact]
    public void StaticStridedSameIndexViewsUseSameViewGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class StaticStrideProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyStrided(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i += 2) output[i] = input[i] + 1;
    }
}");
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(input_ptr, input_length, output_ptr, output_length)", result.Cpp);
    }

    [Fact]
    public void StaticStridedReadOnlyPairDoesNotRequireDisjointGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class StaticStrideSumProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyStridedSum(NativeArray<int> a, NativeArray<int> b, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i += 2) output[i] = a[i] + b[i];
    }
}");
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(a_ptr, a_length, output_ptr, output_length)", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(b_ptr, b_length, output_ptr, output_length)", result.Cpp);
        Assert.DoesNotContain("ranges_disjoint(a_ptr, a_length, b_ptr, b_length)", result.Cpp);
        Assert.DoesNotContain("ranges_disjoint_or_same_view(a_ptr, a_length, b_ptr, b_length)", result.Cpp);
    }

    [Fact]
    public void StaticStridedShiftedSameIndexViewsUseSameViewGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class StaticShiftedStrideProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyShiftedStrided(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i += 2) output[i + 1] = input[i + 1] + 1;
    }
}");
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(input_ptr, input_length, output_ptr, output_length)", result.Cpp);
    }

    [Fact]
    public void StepOneShiftedSameIndexViewsUseSameViewGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ShiftedIndexJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i + 1] = Input[i + 1] + 1;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(", result.Cpp);
    }

    [Fact]
    public void CrossIterationDependencyKeepsScalarLoop()
    {
        // a[i] 读 a[i-1]：跨迭代依赖，摊到 SIMD 会算错。
        var cpp = Emit("for (int i = 1; i < Count; i++) A[i] = A[i - 1] + 1.0f;");
        Assert.DoesNotContain("vectorEnd", cpp);
        Assert.Contains("for (int i = 1; i < Count;", cpp);
    }

    [Fact]
    public void BatchCrossIndexRecurrenceStaysScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct IndexedRecurrenceJob : IJobParallelFor {
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) {
        int previous = index == 0 ? 1 : Output[index - 1];
        Output[index] = previous + Input[index];
    }
}");
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
        Assert.Contains("Output.Data[index - 1]", result.Cpp);
    }

    [Fact]
    public void BatchDisjointAffineIndexesStayVectorized()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DisjointAffineJob : IJobParallelFor {
    public NativeList<double> Values;
    public void Execute(int index) {
        Values[index * 2] += Values[index * 2 + 1];
    }
}");
        Assert.DoesNotContain("// AutoSIMD: scalar fallback", result.Cpp);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
    }

    [Fact]
    public void ReductionToOuterScalarKeepsScalarLoop()
    {
        var cpp = Emit("float sum = 0.0f; for (int i = 0; i < Count; i++) sum += A[i]; Result[0] = sum;");
        Assert.DoesNotContain("vectorEnd", cpp);
    }

    [Theory]
    [InlineData("A[0]++;")]
    [InlineData("++A[0];")]
    public void IncrementOfSharedElementKeepsScalarLoop(string body)
    {
        var cpp = Emit("for (int i = 0; i < Count; i++) " + body);
        Assert.DoesNotContain("vectorEnd", cpp);
        Assert.Contains("for (int i = 0; i < Count;", cpp);
    }
}
