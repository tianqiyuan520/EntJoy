using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdRemainderTests
{
    [Fact]
    public void DoubleIeeeRemainderVectorizesThroughScalarMapping()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RemainderJob : IJob
{
    public NativeArray<double> Input;
    public NativeArray<double> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.IEEERemainder(Input[i], 3.0);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("std::remainder", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void FloatIeeeRemainderVectorizesThroughLaneMapping()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FloatRemainderJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = MathF.IEEERemainder(Input[i], 3.0f);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("remainderValue<float>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }
}
