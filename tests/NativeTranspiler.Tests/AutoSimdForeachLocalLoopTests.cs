using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdForeachLocalLoopTests
{
    [Fact]
    public void ForEachBodyCanContainVectorizedLocalLoop()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ForEachLocalLoopJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        foreach (int item in Input)
        {
            for (int i = 0; i < Count; i++) Output[i] = item + i;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("for (int __entjoy_foreach_index = 0; __entjoy_foreach_index < __ej_view_Input.Length; ++__entjoy_foreach_index)", result.Cpp);
        Assert.Contains("int item = __ej_view_Input.Data[__entjoy_foreach_index];", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }
}
