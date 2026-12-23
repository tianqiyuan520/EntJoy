using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdChunkAdmissionTests
{
    private static string Source(string loopBody) => @"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkCaseValue : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkCaseJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkCaseValue>();
        " + loopBody + @"
    }
}";

    private static EmitResult Emit(string loopBody) => GeneratorHarness.EmitFor(Source(loopBody));

    private static void AssertVectorized(EmitResult result)
    {
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.True(result.Cpp.Contains("// AutoSIMD: vectorized"),
            string.Join("\n", result.Diagnostics) + "\n" + result.Cpp);
        Assert.Contains("simd_value<", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void EquivalentInclusiveBoundVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i <= values.Length - 1; ++i) values[i].Value += 1;"));
    }

    [Fact]
    public void ColumnReadAfterCopyWriteBackVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Value += 1;
            values[i] = value;
            var updated = values[i];
            updated.Value += updated.Value;
            values[i] = updated;
        }"));
    }

    [Fact]
    public void LocalUniformSwitchVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            int mode = 1;
            switch (mode)
            {
                case 0: value.Value += 1; break;
                default: value.Value += 2; break;
            }
            values[i] = value;
        }"));
    }

    [Fact]
    public void VaryingSwitchVectorizes()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            switch (value.Value)
            {
                case 0: value.Value += 1; break;
                default: value.Value += 2; break;
            }
            values[i] = value;
        }");

        AssertVectorized(result);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
    }

    [Fact]
    public void DirectFloatSignVectorizesWithNaNGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkFloatSignValue : IComponentData { public float Value; public int Result; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatSignJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkFloatSignValue>();
        for (int i = 0; i < values.Length; i++)
            values[i].Result = Math.Sign(values[i].Value);
    }
}");
        AssertVectorized(result);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("std::isnan(__ej_view_values.Data[__autosimd_nan_scan].Value)", result.Cpp);
    }

    [Fact]
    public void DirectColumnWriteBeforeEarlyReturnVectorizesWithStagedCommit()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            if (limits[index] == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("__autosimd_staged_chunk_write", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
    }

    [Fact]
    public void DoubleColumnWriteBeforeEarlyReturnVectorizesWithStagedCommit()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleWriteReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<double>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10.5;
            values[index] += 2.5;
            if (limits[index] == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("simd_value<double> __autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
    }

    [Fact]
    public void DoubleFieldWriteBeforeEarlyReturnVectorizesWithStagedCommit()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkDoubleFieldValue : IComponentData { public double Value; public double Other; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleFieldReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkDoubleFieldValue>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Value = values[index].Other;
            if (limits[index] == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("simd_value<double> __autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
    }

    [Fact]
    public void StructColumnCopyBeforeEarlyReturnVectorizesWithPerLaneStaging()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkCopyValue : IComponentData { public int Value; public int Other; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkStructCopyReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkCopyValue>();
        var sources = chunk.GetComponentDataNativeArray<ChunkCopyValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = sources[index];
            if (sources[index].Value == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("__autosimd_staged_chunk_write_0[", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
    }

    [Fact]
    public void StructFieldCopyBeforeEarlyReturnVectorizesWithPerLaneStaging()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkCopyNested { public int A; public int B; }
public struct ChunkCopyHolder : IComponentData { public ChunkCopyNested Left; public ChunkCopyNested Right; }
public struct ChunkCopyLimit : IComponentData { public int Limit; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkStructFieldCopyReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkCopyHolder>();
        var limits = chunk.GetComponentDataSpan<ChunkCopyLimit>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Left = values[index].Right;
            if (limits[index].Limit == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("__autosimd_staged_chunk_write_0[", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
    }

    [Fact]
    public void DirectColumnWriteBeforeEarlyReturnWithLaterReadVectorizesWithStagedRead()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteReadReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            if (values[index] == 15) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("blend(", result.Cpp);
    }

    [Fact]
    public void DirectColumnWriteBeforeEarlyReturnWithSameColumnLaterStagedWriteVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteTwiceReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] = values[index] + 5;
            if (values[index] == 20) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnWriteBeforeEarlyReturnWithSameColumnCompoundAddVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkCompoundAddReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] += 5;
            if (values[index] == 20) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnIncrementBeforeEarlyReturnVectorizesWithStagedWrite()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkPostIncrementReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index;
            values[index]++;
            if (values[index] == 6) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnPostIncrementValueBeforeEarlyReturnVectorizesWithStagedWrite()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkPostIncrementValueReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index;
            if (values[index]++ == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_old_", result.Cpp);
    }

    [Fact]
    public void DirectColumnPreIncrementValueBeforeEarlyReturnVectorizesWithStagedWrite()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkPreIncrementValueReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index;
            if (++values[index] == 6) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_new_", result.Cpp);
    }

    [Fact]
    public void DirectColumnRemainderBeforeEarlyReturnVectorizesWithStagedWrite()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkModuloCompoundReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] %= 3;
            if (values[index] == 0) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnShiftBeforeEarlyReturnVectorizesWithStagedWrite()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkShiftCompoundReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] <<= 1;
            if (values[index] == 20) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnVaryingLeftShiftBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkVaryingShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] <<= limits[index];
            if (values[index] == 0) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnVaryingRightShiftBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkVaryingRightShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] >>= limits[index];
            if (values[index] == 0) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnUnsignedRightShiftBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUnsignedRightShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index - 10;
            values[index] >>>= limits[index];
            if (index == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("logical_right_shift", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnFloatRemainderBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatRemainderReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<float>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] %= 3f;
            if (values[index] == 0f) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("entjoy_simd_fmod", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnFloatDivideBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatDivideReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<float>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] /= 2f;
            if (values[index] == 7.5f) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void DirectColumnIntDivideBeforeEarlyReturnVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkIntDivideReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] /= 2;
            if (values[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void MultipleDirectColumnWritesBeforeEarlyReturnVectorizeWithStagedCommits()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkMultiWriteReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var extras = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            extras[index] = index + 20;
            if (limits[index] == 5) return;
        }
    }
}");
        AssertVectorized(result);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
    }

    [Fact]
    public void MappedMathCallVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i < values.Length; i++) values[i].Value = Math.Sign(values[i].Value);"));
    }

    [Fact]
    public void DirectFieldIntAbsVectorizesWithOverflowGuard()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++) values[i].Value = Math.Abs(values[i].Value);");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("bool __autosimd_no_abs_overflow = true;", result.Cpp);
        Assert.Contains("__ej_view_values.Data[__autosimd_abs_scan].Value == (-2147483647 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void DirectFieldShortAbsVectorizesWithOverflowGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkNarrowAbsValue : IComponentData { public short Value; public int Result; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowAbsJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkNarrowAbsValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Result = Math.Abs(values[i].Value);
            values[i] = value;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("bool __autosimd_no_abs_overflow_short = true;", result.Cpp);
        Assert.Contains("__ej_view_values.Data[__autosimd_abs_scan].Value == (-32767 - 1)", result.Cpp);
        Assert.Contains("if (__autosimd_no_abs_overflow_short)", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::abs(", result.Cpp);
    }

    [Fact]
    public void RuntimeClampBoundsFromJobFieldsVectorizeWithUniformGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkRuntimeClampValue : IComponentData { public int Value; public int Result; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkRuntimeClampJob : IJobChunk
{
    public int Min;
    public int Max;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkRuntimeClampValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Result = Math.Clamp(values[i].Value, Min, Max);
            values[i] = value;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("bool __autosimd_runtime_math_ok = true;", result.Cpp);
        Assert.Contains("if (Min > Max) __autosimd_runtime_math_ok = false;", result.Cpp);
        Assert.Contains("if (__autosimd_runtime_math_ok)", result.Cpp);
        Assert.Contains("clampOrdered<int>", result.Cpp);
    }

    [Fact]
    public void ReadOnlyCounterAliasVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            var value = values[index];
            value.Value += 1;
            values[index] = value;
        }"));
    }

    [Fact]
    public void MutatedIndexUsesFlowSensitiveAffineOffsets()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            var value = values[index];
            value.Value += 1;
            values[index] = value;
            index++;
            var second = values[index - 1];
            second.Value += value.Value;
            values[index - 1] = second;
        }");

        AssertVectorized(result);
    }

    [Fact]
    public void MutatedIndexVectorizesWithMultiFieldComponent()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct IndexLoopValue : IComponentData { public int Id, Limit, Count; public float Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct IndexLoopJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<IndexLoopValue>();
        for (int entity = 0; entity < values.Length; entity++)
        {
            int index = entity;
            var value = values[index];
            value.Value += 1;
            values[index] = value;
            index++;
            var second = values[index - 1];
            second.Value += value.Value;
            values[index - 1] = second;
        }
    }
}");

        AssertVectorized(result);
    }

    [Fact]
    public void ReassignedIndexUsesRangeAfterShortening()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length - 1; i++)
        {
            int index = i;
            index = i + 1;
            values[index].Value += 1;
        }");

        AssertVectorized(result);
        Assert.Contains("autosimdTripCount", result.Cpp);
    }

    [Fact]
    public void IndexMutationInsideConditionFallsBackToScalar()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            if (values[i].Value > 0) index++;
            index--;
            values[index].Value += 1;
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IndexMutationAfterOutOfRangeUseCannotHideViolation()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            index++;
            values[index].Value += 1;
            index--;
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void MultiScalarSlotComponentVectorizesThroughGeneralEmitter()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct MultiSlotValue : IComponentData { public int First; public int Second; public int Third; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MultiSlotJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var rows = chunk.GetComponentDataNativeArray<MultiSlotValue>();
        for (int position = 0; position < rows.Length; position++)
        {
            var row = rows[position];
            row.First += 1;
            row.Second += 2;
            row.Third += 3;
            rows[position] = row;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_row_First", result.Cpp);
        Assert.Contains("__ej_copy_row_Third", result.Cpp);
    }

    [Fact]
    public void ArbitraryLocalNamesVectorizeWithIndependentSymbols()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct NamedRow : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NamedRowJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var componentColumn = chunk.GetComponentDataNativeArray<NamedRow>();
        for (int cursor = 0; cursor < componentColumn.Length; cursor++)
        {
            var element = componentColumn[cursor];
            var elementSaved = element;
            element.Value += elementSaved.Value + 1;
            componentColumn[cursor] = element;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_element_Value", result.Cpp);
        Assert.Contains("__ej_copy_elementSaved_Value", result.Cpp);
    }

    [Fact]
    public void LocalsShadowingJobFieldsBindBySymbolAndVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ShadowedRow : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ShadowedNamesJob : IJobChunk
{
    public int chunk;
    public int cursor;
    public int element;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ShadowedRow>();
        for (int cursor = 0; cursor < values.Length; cursor++)
        {
            var element = values[cursor];
            var elementSaved = element;
            element.Value += elementSaved.Value + 1;
            values[cursor] = element;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_element_Value", result.Cpp);
        Assert.Contains("__ej_copy_elementSaved_Value", result.Cpp);
    }

    [Fact]
    public void GeneratedPrefixLikeLocalNamesStaySemantic()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PrefixNamedValuesJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int __uni_bias = 3;
        int n_lane = Input[index] + __uni_bias;
        int v_result = n_lane > __uni_bias ? n_lane : 0;
        Output[index] = v_result;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkLoopInsidePlainLexicalBlockVectorizes()
    {
        var result = Emit(@"
        {
            {
                for (int i = 0; i < values.Length; i++)
                {
                    var value = values[i];
                    value.Value += 1;
                    values[i] = value;
                }
            }
        }");

        AssertVectorized(result);
    }

    [Fact]
    public void ChunkLoopInsideConditionalBlockFallsBackToScalar()
    {
        var result = Emit(@"
        if (values.Length > 0)
        {
            for (int i = 0; i < values.Length; i++)
            {
                var value = values[i];
                value.Value += 1;
                values[i] = value;
            }
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void RenamedCounterAndColumnVectorizeThroughSymbolFacts()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct RenamedCaseRow : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RenamedCaseJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var rows = chunk.GetComponentDataNativeArray<RenamedCaseRow>();
        for (int position = 0; position < rows.Length; position++)
        {
            var row = rows[position];
            row.Value += 1;
            rows[position] = row;
        }
    }
}");

        AssertVectorized(result);
    }

    [Fact]
    public void AffineEntityBoundOffsetNormalizes()
    {
        AssertVectorized(Emit(@"
        for (int position = 0; position <= values.Length + (-1); position++)
            values[position].Value += 1;"));
    }

    [Fact]
    public void WholeValueAliasWriteBackVectorizesThroughWholeStructSnapshot()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var copy = value;
            values[i] = copy;
        }");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_value_Value", result.Cpp);
        Assert.Contains("__ej_copy_copy_Value", result.Cpp);
    }

    [Fact]
    public void BoundedNonzeroOffsetReadUsesShortenedTripCount()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct OffsetInput : IComponentData { public int Value; }
public struct OffsetOutput : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct OffsetReadJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var input = chunk.GetComponentDataNativeArray<OffsetInput>();
        var output = chunk.GetComponentDataNativeArray<OffsetOutput>();
        for (int i = 0; i < input.Length - 1; i++)
            output[i].Value = input[i + 1].Value;
    }
}");

        AssertVectorized(result);
        Assert.Contains("autosimdTripCount", result.Cpp);
    }

    [Fact]
    public void UnboundedOffsetReadFallsBackToScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct OffsetInput : IComponentData { public int Value; }
public struct OffsetOutput : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UnboundedOffsetJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var input = chunk.GetComponentDataNativeArray<OffsetInput>();
        var output = chunk.GetComponentDataNativeArray<OffsetOutput>();
        for (int i = 0; i < input.Length; i++)
            output[i].Value = input[i + 1].Value;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void UniformOffsetWriteVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct OffsetInput : IComponentData { public int Value; }
public struct OffsetOutput : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct OffsetWriteJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var input = chunk.GetComponentDataNativeArray<OffsetInput>();
        var output = chunk.GetComponentDataNativeArray<OffsetOutput>();
        for (int i = 0; i < input.Length - 1; i++)
            output[i + 1].Value = input[i].Value;
    }
}");

        AssertVectorized(result);
        Assert.Contains("autosimdTripCount", result.Cpp);
    }

    [Fact]
    public void MixedOffsetsOnSameComponentFallBackToScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct OffsetInput : IComponentData { public int Value; }
public struct OffsetOutput : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MixedOffsetJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var input = chunk.GetComponentDataNativeArray<OffsetInput>();
        var output = chunk.GetComponentDataNativeArray<OffsetOutput>();
        for (int i = 0; i < input.Length - 1; i++)
        {
            output[i].Value = input[i].Value;
            output[i + 1].Value = input[i + 1].Value;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void NonzeroEntityStartUsesOffsetLaneBaseAndTripCount()
    {
        var result = Emit(@"
        for (int seed = 1; seed < values.Length; seed++)
            values[seed].Value += 1;");

        AssertVectorized(result);
        Assert.Contains("simd_value<int>::sequence(1)", result.Cpp);
        Assert.Contains("autosimdTripCount", result.Cpp);
    }

    [Fact]
    public void NegativeCounterStartNormalizesThroughEntityOffset()
    {
        var result = Emit(@"
        for (int cursor = -1; cursor < values.Length - 1; cursor++)
            values[cursor + 1].Value += 1;");

        AssertVectorized(result);
        Assert.Contains("simd_value<int>::sequence(-1)", result.Cpp);
        Assert.Contains("__entity_count - 1 + 1", result.Cpp);
    }

    [Fact]
    public void CopyInsidePlainNestedBlockVectorizes()
    {
        AssertVectorized(Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            {
                var value = values[i];
                value.Value += 1;
                values[i] = value;
            }
        }"));
    }

    [Fact]
    public void ValueProducingIncrementNeverLeavesUnsupportedCode()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            int previous = value.Value++;
            values[i] = value;
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ReadOnlyComponentMayUseMultipleOffsetsInOneExpression()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct StencilInput : IComponentData { public int Value; }
public struct StencilOutput : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StencilReadJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var input = chunk.GetComponentDataNativeArray<StencilInput>();
        var output = chunk.GetComponentDataNativeArray<StencilOutput>();
        for (int i = 0; i < input.Length - 1; i++)
        {
            var value = output[i];
            value.Value = input[i].Value + input[i + 1].Value;
            output[i] = value;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("autosimdTripCount", result.Cpp);
    }

    [Fact]
    public void UserMethodWithMathLikeNameFallsBackToScalarWithoutCrash()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct NamedMathInput : IComponentData { public int Value; }
public static class NamedMathHelpers { public static int abs(int value) => value < 0 ? -value : value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NamedMathJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<NamedMathInput>();
        for (int i = 0; i < values.Length; i++)
            values[i].Value = NamedMathHelpers.abs(values[i].Value);
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void MultipleStructCopiesInOneDeclarationVectorize()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var first = values[i], second = values[i];
            first.Value += 1;
            second.Value += 2;
            values[i] = first;
            values[i] = second;
        }");

        AssertVectorized(result);
    }

    [Fact]
    public void MutableRootWithReadOnlyAliasVectorizesIndependentSlots()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            value.Value += 1;
            values[i] = value;
            var write = values[i];
            write.Value += snapshot.Value;
            values[i] = write;
        }");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_value_Value", result.Cpp);
        Assert.Contains("__ej_copy_snapshot_Value", result.Cpp);
    }

    [Fact]
    public void ReadOnlyAliasVectorizesWithMultiFieldComponent()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct AliasLoopValue : IComponentData { public int Id, Limit, Count; public float Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AliasLoopJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<AliasLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            var snapshot = value;
            value.Value += 1;
            values[index] = value;
            var write = values[index];
            write.Value += snapshot.Value;
            values[index] = write;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_value_Value", result.Cpp);
        Assert.Contains("__ej_copy_snapshot_Value", result.Cpp);
    }

    [Fact]
    public void MutableRootWithSnapshotAliasWriteBackVectorizes()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            value.Value += 1;
            values[i] = snapshot;
            values[i] = value;
        }");

        AssertVectorized(result);
    }

    [Fact]
    public void MutableAliasWithoutWriteBackVectorizesIndependentSnapshot()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            snapshot.Value += 1;
            var write = values[i];
            write.Value = snapshot.Value + value.Value;
            values[i] = write;
        }");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_snapshot_Value", result.Cpp);
    }

    [Fact]
    public void ChainedReadOnlyAliasesSnapshotBeforeRootMutation()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var first = value;
            var second = first;
            value.Value += 1;
            values[i] = value;
            var write = values[i];
            write.Value += second.Value;
            values[i] = write;
        }");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_second_Value", result.Cpp);
    }

    [Fact]
    public void MutatedAliasWriteBackVectorizesWhenFieldsAreFullyCovered()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            snapshot.Value += 1;
            values[i] = snapshot;
        }");

        AssertVectorized(result);
    }

    [Fact]
    public void AliasWriteBackCommitsUncoveredFieldsThroughWholeStructSnapshot()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct PartialAliasValue : IComponentData { public int Id; public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PartialAliasJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<PartialAliasValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            snapshot.Value += 1;
            values[i] = snapshot;
        }
    }
}");

        AssertVectorized(result);
        Assert.Contains("__ej_copy_snapshot_Id", result.Cpp);
    }

    [Fact]
    public void MultiFieldAliasWriteBackWithRootWriteVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct AliasMixedValue : IComponentData { public int Id; public float Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AliasMixedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<AliasMixedValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            value.Value += 1;
            values[i] = snapshot;
            values[i] = value;
        }
    }
}");

        AssertVectorized(result);
    }

    [Fact]
    public void CrossComponentStructCopyCommitsWholeStructFields()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct CopySource : IComponentData { public int Value; }
public struct CopyTarget : IComponentData { public int Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct CrossComponentCopyJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var source = chunk.GetComponentDataNativeArray<CopySource>();
        var target = chunk.GetComponentDataNativeArray<CopyTarget>();
        for (int i = 0; i < source.Length; i++)
        {
            var value = source[i];
            value.Value += 1;
            target[i] = value;
        }
    }
}");

        AssertVectorized(result);
    }

    [Fact]
    public void WholeCopyWriteBackWithoutFieldReadVectorizesThroughWholeStructFields()
    {
        var result = Emit(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            values[i] = value;
        }");

        AssertVectorized(result);
    }
}
