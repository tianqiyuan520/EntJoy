using Xunit;

namespace NativeTranspiler.Tests;

/// <summary>
/// ISPC 后端的两处常量/取整语义：C# 的 Math.Round 是银行家舍入，ISPC 的 round() 是远离零舍入；
/// 非有限 float 常量必须走 NAN/INFINITY，而不是 ISPC 解析不了的 "NaNf"/"Infinityf"。
/// </summary>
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
        Assert.Contains("rint(", result.Cpp);
        Assert.DoesNotContain("round(", result.Cpp);
    }

    [Fact]
    public void NonFiniteFloatConstants_DoNotEmitIspcUnparsableText()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct InfinityJob : IJobParallelFor {
    public NativeArray<float> Output;
    public void Execute(int index) {
        float pos = float.PositiveInfinity;
        float neg = float.NegativeInfinity;
        Output[index] = pos > neg ? pos : neg;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.DoesNotContain("Infinityf", result.Cpp);
        Assert.DoesNotContain("NaNf", result.Cpp);
    }
}
