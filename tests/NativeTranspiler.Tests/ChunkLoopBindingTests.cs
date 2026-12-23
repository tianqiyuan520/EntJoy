using System.IO;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class ChunkLoopBindingTests
{
    private static EmitResult Emit(string body, string prelude = "")
        => GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.ECS;
public struct LoopValue { public float Value; public int Limit; public byte Flag; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct BoundChunkJob : IJobChunk {
    public int Iterations;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<LoopValue>();
        " + prelude + @"
        for (int index = 0; index < values.Length; index++) {
            var value = values[index];
            " + body + @"
            values[index] = value;
        }
    }
}");

    [Theory]
    [InlineData("for (int k = 0; k < 3; k++) { var delta = 0.25f; value.Value += delta; }")]
    [InlineData("for (int k = 0; k < Iterations; k += 2) { value.Value += k; }")]
    [InlineData("var end = value.Limit; for (int k = 0; k < end; k++) { value.Value += k; end--; }")]
    [InlineData("for (int k = value.Limit; k >= 0; k -= 2) { value.Value += k; }")]
    [InlineData("for (int k = 0; k < chunk.Count; k++) { if (k == value.Limit) break; value.Value += k; }")]
    [InlineData("var delta = value.Limit > 2 ? 0.5f : 0.25f; for (int k = 0; k < 3; k++) value.Value += delta;")]
    [InlineData("value.Value += 1; var snapshot = values[index].Value; for (int k = 0; k < 3; k++) value.Value += snapshot;")]
    [InlineData("for (int k = 0; k < 3; k++) { if (value.Limit == k) return; value.Value += 1; }")]
    public void LoweredInnerLoop_UsesCompleteAutoSimdVectorBody(string body)
    {
        var result = Emit(body);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.Contains("simd_value<", result.Cpp);
        Assert.Contains("simd_value<int>::sequence", result.Cpp);
        Assert.Contains("chunk", result.Cpp.ToLowerInvariant());
    }

    [Fact]
    public void CopyTemporaryNamesAvoidLocalRenames()
    {
        var result = Emit("var copy_value_Value = value.Value; value.Value += copy_value_Value;");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("__ej_copy_value_Value_2", result.Cpp);
    }

    [Theory]
    [InlineData("for (int k = 0; k < 3; k++) value.Flag++;")]
    [InlineData("for (int k = 0; k < 3; k++) Iterations += k;")]
    [InlineData("for (int k = 0; k < 3; k++) value.Value += k; var copy = (values[index] = value);")]
    public void ChunkExitAndObservableStructCopiesKeepScalarBody(string body)
    {
        var result = Emit(body);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("simd_value<", result.Cpp);
        Assert.Contains("SharpNative_Job_g_BoundChunkJob_Execute", result.Cpp);
    }

    [Fact]
    public void ChunkReturnVectorizesWithPrefixTermination()
    {
        var result = Emit("value.Value += 1; if (value.Value > 3) return; value.Value += 2; values[index] = value;");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("simd_value<", result.Cpp);
        Assert.Contains("EntJoy::Simd::prefix_through_first(", result.Cpp);
        Assert.Contains("__autosimd_chunk_returned", result.Cpp);
        Assert.Contains("__entjoy_chunk_done: ;", result.Cpp);
    }

    [Fact]
    public void ChunkReturnWithPrecedingColumnWriteStaysScalar()
    {
        var result = Emit("values[index].Value += 1; if (value.Limit == 0) return;");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("simd_value<", result.Cpp);
        Assert.Contains("// AutoSIMD: scalar fallback: chunk early-return with preceding column writes requires transactional scalar semantics", result.Cpp);
    }

    [Fact]
    public void ChunkSideEffectsOutsideEntityLoopExecuteAtChunkScope()
    {
        var result = Emit("for (int k = 0; k < 3; k++) value.Value += k;", "Iterations++;");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("simd_value<", result.Cpp);
        var start = result.Cpp.IndexOf("GENERATED_API void CALLINGCONVENTION SharpNative_Job_g_BoundChunkJob_Execute");
        Assert.True(start >= 0);
        var function = result.Cpp.Substring(start);
        Assert.True(function.IndexOf("Iterations++;", System.StringComparison.Ordinal) < function.IndexOf("for (int index = 0; index < __ej_view_values.Length; index++)", System.StringComparison.Ordinal));
    }

    [Fact]
    public void ConditionalWriteBackRemainsAtItsSourceBranch()
    {
        var result = Emit("for (int k = 0; k < 3; k++) value.Value += k; if (value.Limit > 0) values[index] = value;");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("Scalar chunk body:", result.Cpp);
    }

    [Fact]
    public void SnapshotReadBeforeWritebackVectorizesAndChunkReturnIsIsolated()
    {
        var snapshot = Emit("value.Value += 1; var saved = values[index].Value; for (int k = 0; k < 3; k++) value.Value += saved;");
        Assert.Contains("simd_value<", snapshot.Cpp);
        Assert.Contains("LoopValue value = __ej_view_values.Data[index];", snapshot.Cpp);
        var exit = Emit("for (int k = 0; k < 3; k++) { if (value.Limit == k) return; value.Value += k; }");
        Assert.Contains("simd_value<", exit.Cpp);
        Assert.Contains("EntJoy::Simd::prefix_through_first(", exit.Cpp);
        Assert.Contains("__autosimd_chunk_returned", exit.Cpp);
    }

    [Fact]
    public void ScalarChunkBodyIsEmittedOnce()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.ECS;
public struct Value { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct ScalarChunkJob : IJobChunk {
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataSpan<Value>();
        values[0].Count++;
        if (chunk.Count == 1) return;
        values[1].Count++;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        const string snapshot = "const int __chunk_entity_count = __chunkData->entityCount;";
        Assert.Single(result.Cpp.Split(new[] { snapshot }, System.StringSplitOptions.None)[1..]);
    }
}
