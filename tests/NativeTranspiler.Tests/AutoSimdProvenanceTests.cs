using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdProvenanceTests
{
    private const string Marker = "// AutoSIMD: vectorized";

    [Fact]
    public void BatchJobUsesUnifiedMarker()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MarkerBatchJob : IJobParallelFor {
    public NativeArray<float> Values;
    public void Execute(int index) { Values[index] += 1; }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Marker, result.Cpp);
        Assert.DoesNotContain("AutoSIMD (SIMD IR)", result.Cpp);
    }

    [Fact]
    public void DataParallelIJobUsesUnifiedMarker()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MarkerIJob : IJob {
    public NativeArray<float> Values;
    public int Count;
    public void Execute() { for (int index = 0; index < Count; index++) Values[index] += 1; }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Marker, result.Cpp);
        Assert.Contains("vectorEnd", result.Cpp);
    }

    [Fact]
    public void ChunkJobUsesUnifiedMarker()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.ECS;
public struct MarkerValue { public float Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MarkerChunkJob : IJobChunk {
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<MarkerValue>();
        for (int index = 0; index < values.Length; index++) {
            var value = values[index];
            value.Value += 1;
            values[index] = value;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains(Marker, result.Cpp);
        Assert.Contains("simd_value<", result.Cpp);
    }
}
