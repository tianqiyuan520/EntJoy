using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdReturnMaskRegressionTests
{
    [Fact]
    public void StoreAfterReturnInWhileLoopStaysGuardedByReturnedMask()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ReturnThenStoreJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int k = 0;
        while (k < 3)
        {
            k++;
            if (k == 2) return;
            Output[index] = k;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("& ~__finished_lanes_", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[", result.Cpp);
        Assert.Contains(" = ", result.Cpp);
    }

    [Fact]
    public void ContiguousStoreAfterEarlyReturnKeepsTargetAndReturnedMaskGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ReturnThenContiguousStoreJob : IJobParallelFor
{
    public NativeArray<int> Limits;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        if (Limits[index] < 0) return;
        Output[index] = Limits[index] + 1;
        int k = 0;
        while (k < 2) k++;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[simdIndex.lane(__l)]=", result.Cpp);
    }
}
