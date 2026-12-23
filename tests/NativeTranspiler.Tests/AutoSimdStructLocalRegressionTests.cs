using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdStructLocalRegressionTests
{
    [Fact]
    public void ControlFlowStructLocalFieldMutationFallsBackWithCopySemanticsReason()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct CountedValue { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralStructNoReturnJob : IJobParallelFor
{
    public NativeArray<CountedValue> Items;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        var value = Items[index];
        int k = 0;
        while (k < 2) k++;
        value.Count++;
        int observed = Items[index].Count;
        Items[index] = value;
        Output[index] = observed;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback: struct-local field mutation requires copy semantics", result.Cpp);
        Assert.DoesNotContain("v_value.Count", result.Cpp);
    }

    [Fact]
    public void ControlFlowSimpleStructLocalFieldMutationVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct CountedValue { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimpleStructLocalJob : IJob
{
    public NativeArray<CountedValue> Items;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++)
        {
            var value = Items[index];
            value.Count++;
            Items[index] = value;
            Output[index] = value.Count;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("v_value.Count", result.Cpp);
    }

    [Fact]
    public void ControlFlowStructLocalFieldMutationWithReturnFallsBack()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct CountedValue { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ReturnStructLocalJob : IJob
{
    public NativeArray<CountedValue> Items;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++)
        {
            var value = Items[index];
            value.Count++;
            if (value.Count > 5) return;
            Items[index] = value;
            Output[index] = value.Count;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
    }
}
