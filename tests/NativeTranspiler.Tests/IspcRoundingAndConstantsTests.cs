using Xunit;

namespace NativeTranspiler.Tests;

public class IspcRoundingAndConstantsTests
{
    [Fact]
    public void MathRound_UsesBankersRounding()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct RoundJob : IJobParallelFor {
    public NativeArray<float> Output;
    public void Execute(int index) { Output[index] = (float)System.Math.Round((double)index * 0.5); }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Matches(@"\bround\(", result.Cpp);
        Assert.DoesNotMatch(@"\brint\(", result.Cpp);
    }

    [Fact]
    public void MathRound_ConstantPrecisionOverload_IsTranslated()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct RoundJob : IJobParallelFor {
    public NativeArray<float> Output;
    public void Execute(int index) { Output[index] = (float)System.Math.Round((double)index * 0.5, 1); }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("entjoy_round_digits", result.Cpp);
    }

    [Theory]
    [InlineData("System.Math.Round((double)index, index)")]
    [InlineData("System.MathF.Round(index, 7)")]
    [InlineData("System.Math.Round((double)index, (System.MidpointRounding)5)")]
    [InlineData("System.Math.Clamp(index, 10, 2)")]
    [InlineData("System.Math.Abs(index)")]
    public void FallibleMathInExpressionBodiedHelpers_UsesScalarCode(string expression)
    {
        var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct MathJob : IJobParallelFor {{
    public NativeArray<double> Output;
    public void Execute(int index) {{ Output[index] = Helper(index); }}
    private static double Helper(int index) => {expression};
}}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.DoesNotContain("export void SharpNative_MathJob", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::", result.Cpp);
    }

    [Fact]
    public void FallibleMathInUnusedExecuteOverload_DoesNotDisableIspc()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct OverloadedMathJob : IJobParallelFor {
    public NativeArray<float> Output;
    public void Execute(int index) { Output[index] = index * 0.5f; }
    private static double Execute(double index) => System.Math.Round(index, (int)index);
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("SharpNative_Job_g_OverloadedMathJob_Execute", result.Cpp);
    }

    [Fact]
    public void NonFiniteConstants_KeepTheirIspcTypeAndBits()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct InfinityJob : IJobParallelFor {
    public NativeArray<float> Output;
    public void Execute(int index) {
        float pos = float.PositiveInfinity;
        float neg = float.NegativeInfinity;
        double nan = double.NaN;
        double inf = double.PositiveInfinity;
        Output[index] = double.IsNaN(nan) && double.IsInfinity(inf) && pos > neg ? pos : neg;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("floatbits(0x7F800000u)", result.Cpp);
        Assert.Contains("floatbits(0xFF800000u)", result.Cpp);
        Assert.Contains("doublebits(0xFFF8000000000000ull)", result.Cpp);
        Assert.Contains("doublebits(0x7FF0000000000000ull)", result.Cpp);
    }
}
