using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdBatchFallbackTests
{
    [Fact]
    public void BatchWhileLoopFallsBackToControlFlowLowering()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct BatchControlFlowFallbackJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public int Limit;
    public void Execute(int index)
    {
        int k = 0;
        int sum = 0;
        while (k < Limit)
        {
            sum += (index & 7) + k;
            k++;
        }
        Output[index] = sum;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int>", result.Cpp);
        Assert.DoesNotContain("// AutoSIMD: scalar fallback:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }
}
