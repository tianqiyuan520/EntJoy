using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdSwitchLocalLoopTests
{
    [Fact]
    public void SwitchSectionsCanContainIndependentVectorLoops()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SwitchLocalLoopJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        switch (Mode)
        {
            case 0:
                for (int i = 0; i < Count; i++) Output[i] = Input[i] + 1;
                break;
            case 1:
                int absolute = Math.Abs(Input[0]);
                for (int j = 0; j < Count; j++) Output[j] = Input[j] * 2 + absolute;
                break;
            default:
                Output[0] = Input[0];
                break;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("switch (Mode)", result.Cpp);
        Assert.Contains("absSigned<int>", result.Cpp);
        Assert.Contains("case 0:", result.Cpp);
        Assert.Contains("case 1:", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }
}
