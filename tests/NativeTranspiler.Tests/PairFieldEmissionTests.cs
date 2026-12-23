using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class PairFieldEmissionTests
{
    [Fact]
    public void ScalarPairFieldsEmitMutableLValues()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct PairFieldWriteJob : IJob {
    public NativeArray<float2> Values;
    public NativeArray<float2> Output;
    public void Execute() {
        float2 p = Values[0];
        p.x = p.x + 1f;
        p.y += 2f;
        p.x++;
        Output[0] = p;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("p.x = ", result.Cpp);
        Assert.Contains("p.y += ", result.Cpp);
        Assert.Contains("p.x++", result.Cpp);
        Assert.DoesNotContain(".x()", result.Cpp);
        Assert.DoesNotContain(".y()", result.Cpp);
        Assert.DoesNotContain(".xr()", result.Cpp);
        Assert.DoesNotContain(".yr()", result.Cpp);
    }

    [Fact]
    public void UniformPairFieldHoistEmitsFieldAccess()
    {
        var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformPairHoistJob : IJobParallelFor {
    public NativeArray<int> Values;
    public NativeArray<int> Output;
    public int2 Offset;
    public void Execute(int index) {
        Output[index] = Values[index] + Offset.x + Offset.y;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("simd_value<int>::broadcast(Offset.x)", result.Cpp);
        Assert.Contains("simd_value<int>::broadcast(Offset.y)", result.Cpp);
        Assert.DoesNotContain(".x()", result.Cpp);
        Assert.DoesNotContain(".y()", result.Cpp);
    }
}
