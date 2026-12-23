using Xunit;
using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Tests;

public class AutoSimdGenericEntryTests
{
    [Fact]
    public void IJobEarlyReturnStagesWritesAcrossAllControlFlow()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericJobReturnJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] + 1;
            if (Output[i] > 5) return;
            Output[i] += 2;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("autosimd_early_returned", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticLoopEarlyReturnStagesWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class GenericEarlyReturnStatic
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyBeforeReturn(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++)
        {
            output[i] = input[i] * 2;
            if (input[i] > 5) return;
            output[i] += 3;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_1", result.Cpp);
        Assert.Contains("autosimd_early_returned", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkLoopVaryingSelectorSwitchVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkVaryingSwitchJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            switch (values[index])
            {
                case 0: values[index] = 10; break;
                case 1: values[index] = 20; break;
                default: values[index] = 30; break;
            }
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobContinueAndEarlyReturnStageWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericContinueReturnJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            if ((Input[i] & 1) != 0) continue;
            Output[i] = Input[i] + 1;
            if (Output[i] > 5) return;
            Output[i] += 2;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__iteration_continue_lanes_", result.Cpp);
        Assert.Contains("__after_if_continue_lanes_", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticContinueAndEarlyReturnStageWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class GenericContinueReturnStatic
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void FilterBeforeReturn(NativeArray<int> output, NativeArray<int> input, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if ((input[i] & 1) != 0) continue;
            output[i] = input[i] + 1;
            if (output[i] > 5) return;
            output[i] += 2;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__iteration_continue_lanes_", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkLoopContinueVectorizesWithPerLaneSkipMask()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ContinueChunkValue : IComponentData { public int Number; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkContinueJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ContinueChunkValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if ((value.Number & 1) != 0) continue;
            value.Number = value.Number * 2;
            values[index] = value;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__iteration_continue_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobSwitchContinueVectorizesForVaryingAndUniformSwitches()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericSwitchContinueJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            if (Mode == 0)
            {
                switch (Input[i] & 3)
                {
                    case 0: Output[i] = 10; break;
                    case 1: Output[i] = 20; continue;
                    default: Output[i] = 30; break;
                }
                Output[i] += 5;
            }
            else
            {
                switch (Mode)
                {
                    case 1: Output[i] = 40; continue;
                    default: Output[i] = 50; break;
                }
                Output[i] += 5;
            }
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__iteration_continue_lanes_", result.Cpp);
        Assert.Contains("__after_switch_continue_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobMultipleReturnsStageWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericMultipleReturnJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] + 1;
            if (Input[i] < 0) return;
            Output[i] += 2;
            if (Input[i] > 5) return;
            Output[i] += 4;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("prefix_through_first", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticMultipleReturnsStageWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class GenericMultipleReturnStatic
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void MultipleReturnStage(NativeArray<int> output, NativeArray<int> input, int count)
    {
        for (int i = 0; i < count; i++)
        {
            output[i] = input[i] + 1;
            if (input[i] < 0) return;
            output[i] += 2;
            if (input[i] > 5) return;
            output[i] += 4;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkMultipleReturnsStageWrites()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct MultiReturnLimit : IComponentData { public int Limit; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkMultiReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<MultiReturnLimit>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] + 1;
            if (limits[index].Limit == 3) return;
            values[index] += 2;
            if (limits[index].Limit == 7) return;
            values[index] += 4;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobStructCopyBeforeReturnUsesPerLaneStaging()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericCopyValue { public int A; public int B; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericStructCopyReturnJob : IJob
{
    public NativeArray<GenericCopyValue> Input;
    public NativeArray<GenericCopyValue> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i];
            if (Limits[i] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0[NSIMD_WIDTH]", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobStructFieldCopyBeforeReturnUsesPerLaneStaging()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericNestedCopy { public int A; public int B; }
public struct GenericCopyHolder { public GenericNestedCopy Left; public GenericNestedCopy Right; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericStructFieldCopyReturnJob : IJob
{
    public NativeArray<GenericCopyHolder> Input;
    public NativeArray<GenericCopyHolder> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i].Left = Input[i].Right;
            if (Limits[i] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0[NSIMD_WIDTH]", result.Cpp);
        Assert.Contains("prefix_through_first_return", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobUintArrayStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericUintStagedJob : IJob
{
    public NativeArray<uint> Input;
    public NativeArray<uint> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] + 1u;
            if (Limits[i] == 5) return;
            Output[i] += 2u;
            Output[i] >>= 1;
            if (Output[i] > 100u) return;
            Output[i] *= 3u;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("simd_value<int>", result.Cpp);
        Assert.Contains("logical_right_shift", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkUintArrayStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUintStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] + 1u;
            if (limits[index] == 5) return;
            values[index] >>= 1;
            values[index] += 2u;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobNarrowIntegerStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericNarrowStagedJob : IJob
{
    public NativeArray<byte> Bytes;
    public NativeArray<sbyte> Sbytes;
    public NativeArray<short> Shorts;
    public NativeArray<ushort> Ushorts;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Bytes[i] += 1;
            Sbytes[i] -= 1;
            Shorts[i] *= 2;
            Ushorts[i] >>= 1;
            if (Limits[i] == 5) return;
            Bytes[i] <<= 1;
            Shorts[i] += 300;
            if (Bytes[i] == 0) return;
            Ushorts[i] += 7;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_trunc_u8", result.Cpp);
        Assert.Contains("simd_trunc_s8", result.Cpp);
        Assert.Contains("simd_trunc_s16", result.Cpp);
        Assert.Contains("simd_trunc_u16", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkNarrowIntegerStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var bytes = chunk.GetComponentDataNativeArray<byte>();
        var shorts = chunk.GetComponentDataNativeArray<short>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < bytes.Length; index++)
        {
            bytes[index] += 1;
            shorts[index] >>= 1;
            if (limits[index] == 5) return;
            bytes[index] <<= 1;
            shorts[index] += 300;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_trunc_u8", result.Cpp);
        Assert.Contains("simd_trunc_s16", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobBoolStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericBoolStagedJob : IJob
{
    public NativeArray<bool> Flags;
    public NativeArray<bool> OutFlags;
    public NativeArray<int> Input;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            OutFlags[i] = Input[i] > 10;
            if (Limits[i] == 5) return;
            OutFlags[i] |= Input[i] < 0;
            OutFlags[i] ^= Flags[i];
            OutFlags[i] &= Input[i] != 7;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("blend(simd_value<int>(0), simd_value<int>(1)", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkBoolStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkBoolStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var input = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < flags.Length; index++)
        {
            flags[index] = input[index] > 10;
            if (limits[index] == 5) return;
            flags[index] |= (input[index] & 1) != 0;
            flags[index] ^= input[index] == 3;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkStructFieldCompoundStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkFieldOpsValue
{
    public int Count;
    public float Value;
    public double Weight;
    public ushort Flags;
    public uint Bits;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldCompoundStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkFieldOpsValue>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 3;
            values[index].Value %= 1.5f;
            values[index].Weight *= 0.5;
            values[index].Flags = 300;
            values[index].Bits >>= 1;
            if (limits[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("entjoy_simd_fmod", result.Cpp);
        Assert.Contains("simd_trunc_u16", result.Cpp);
        Assert.Contains("logical_right_shift", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobStructFieldCompoundStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericFieldOpsValue
{
    public int Count;
    public uint Bits;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericFieldCompoundStagedJob : IJob
{
    public NativeArray<GenericFieldOpsValue> Values;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Values[i].Count += 3;
            if (Limits[i] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobUintDivModStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericUintDivModStagedJob : IJob
{
    public NativeArray<uint> Input;
    public NativeArray<uint> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] + 1u;
            if (Limits[i] == 5) return;
            Output[i] /= 3u;
            Output[i] %= 7u;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("simd_div_u32", result.Cpp);
        Assert.Contains("simd_mod_u32", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkFieldIncrementAndUintDivModStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkFieldIncrementValue
{
    public int Count;
    public float Value;
    public uint Bits;
    public uint Quotient;
    public uint Remainder;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldIncrementStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkFieldIncrementValue>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count++;
            values[index].Value += 0.5f;
            values[index].Bits++;
            values[index].Quotient /= 3u;
            values[index].Remainder %= 7u;
            if (limits[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.Contains("simd_div_u32", result.Cpp);
        Assert.Contains("simd_mod_u32", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkFieldReadAfterStagedWriteVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkFieldReadValue
{
    public int Count;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldReadStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkFieldReadValue>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 1;
            values[index].Count *= 2;
            if (limits[index] == 5) return;
            if (values[index].Count > 100) return;
            values[index].Count -= 3;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_2", result.Cpp);
        Assert.Contains("blend(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobFieldReadAfterStagedWriteVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericFieldReadValue
{
    public int Count;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericFieldReadStagedJob : IJob
{
    public NativeArray<GenericFieldReadValue> Values;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Values[i].Count += 1;
            Values[i].Count *= 2;
            if (Limits[i] == 5) return;
            if (Values[i].Count > 100) return;
            Values[i].Count -= 3;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_2", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkNarrowBoolFieldCompoundStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkNarrowBoolFields
{
    public ushort Count;
    public byte Flags;
    public sbyte Delta;
    public bool Enabled;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowBoolFieldJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkNarrowBoolFields>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 300;
            values[index].Flags -= 5;
            values[index].Delta -= 1;
            values[index].Enabled ^= (values[index].Flags & 1) != 0;
            if (values[index].Count > 100) return;
            values[index].Count += 1;
            if (limits[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("entjoy_gather_field", result.Cpp);
        Assert.Contains("simd_trunc_u16", result.Cpp);
        Assert.Contains("simd_trunc_u8", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobNarrowBoolFieldCompoundStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericNarrowBoolFields
{
    public ushort Count;
    public bool Enabled;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericNarrowBoolFieldJob : IJob
{
    public NativeArray<GenericNarrowBoolFields> Values;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Values[i].Count += 300;
            if (Values[i].Count > 100) return;
            Values[i].Enabled ^= Values[i].Count < 500;
            Values[i].Count += 1;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("entjoy_gather_field", result.Cpp);
        Assert.Contains("simd_trunc_u16", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobSwitchExpressionStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericSwitchExpressionJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] switch { < 0 => -Input[i], 0 => 10, > 0 and <= 5 => 20, _ => 30 };
            if (Limits[i] == 5) return;
            Output[i] += Input[i] switch { 1 or 2 => 7, _ => 3 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkSwitchExpressionStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchExpressionJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] switch { < 0 => -1, 0 => 0, > 0 and <= 5 => 1, _ => 2 };
            if (limits[index] == 5) return;
            values[index] += values[index] switch { 1 or 2 => 7, _ => 3 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobParallelForSwitchExpressionVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ParallelSwitchExpressionJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Input[index] switch { < 0 => -1, 0 => 0, > 0 and <= 5 => 1, _ => 2 };
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobParallelForGeneralizedMathAndExhaustiveSwitchVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericParallelGeneralizedMathJob : IJobParallelFor
{
    public NativeArray<int> Values, Outputs;
    public NativeArray<bool> Flags;
    public NativeArray<uint> UInts;
    public NativeArray<float> Floats;
    public NativeArray<short> Shorts;
    public NativeArray<char> Chars;
    public void Execute(int index)
    {
        Outputs[index] = Values[index] switch { not (>= 0 and <= 10) => 43, >= 0 and <= 10 => 47 };
        Outputs[index] += Flags[index] switch { true or false => 11 };
        Outputs[index] += Values[index] switch { int y and >= 0 => y + 71, int y and < 0 => 73 };
        Outputs[index] += Chars[index] switch { >= 'a' and <= 'z' => 3, < 'a' or > 'z' => 4 };
        Outputs[index] += (int)(Math.Min(UInts[index], 100u) + Math.Max(UInts[index], 20u));
        Outputs[index] += (int)MathF.Round(Floats[index], 2) + Math.Clamp(Shorts[index], (short)-100, (short)100);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("map_simd_float", result.Cpp);
        Assert.Contains("simd_lt_u32", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobDoubleModuloStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericDoubleModJob : IJob
{
    public NativeArray<double> Input;
    public NativeArray<double> Output;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Output[i] = Input[i] + 0.5;
            if (Limits[i] == 5) return;
            Output[i] %= 2.25;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkDoubleFieldModuloStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkDoubleModValue
{
    public double Value;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleModJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkDoubleModValue>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Value %= 2.25;
            if (limits[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_0", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobTypedSwitchExpressionsWithMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericTypedSwitchExpressionJob : IJob
{
    public NativeArray<int> Values;
    public NativeArray<float> FloatInput, FloatOutput;
    public NativeArray<double> DoubleInput, DoubleOutput;
    public NativeArray<uint> UintInput, UintOutput;
    public NativeArray<bool> Flags;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            FloatOutput[i] = Values[i] switch { < 0 => Math.Max(Values[i], -10) + 0.5f, 0 => 1.25f, > 0 and <= 5 => 2.5f, _ => 3.75f };
            DoubleOutput[i] = Values[i] switch { < 0 => -Values[i] * 0.25, 0 => 0.5, _ => Values[i] + 0.125 };
            UintOutput[i] = UintInput[i] switch { 0u => 1u, > 100u => UintInput[i] - 100u, _ => 7u };
            Flags[i] = Values[i] switch { < 0 => true, 0 => false, _ when Values[i] > 5 => true, _ => false };
            if (Limits[i] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkTypedSwitchExpressionsWithMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkTypedSwitchExpressionJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var floats = chunk.GetComponentDataNativeArray<float>();
        var doubles = chunk.GetComponentDataNativeArray<double>();
        var uints = chunk.GetComponentDataNativeArray<uint>();
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            floats[index] = values[index] switch { < 0 => Math.Max(values[index], -10) + 0.5f, 0 => 1.25f, > 0 and <= 5 => 2.5f, _ => 3.75f };
            doubles[index] = values[index] switch { < 0 => -values[index] * 0.25, 0 => 0.5, _ => values[index] + 0.125 };
            uints[index] = (uint)values[index] switch { 0u => 1u, > 100u => (uint)values[index] - 100u, _ => 7u };
            flags[index] = values[index] switch { < 0 => true, 0 => false, _ when values[index] > 5 => true, _ => false };
            if (limits[index] == 5) return;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobFieldIncrementAsValueStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct GenericFieldIncrementValue
{
    public int Count;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public unsafe struct GenericFieldIncrementValueJob : IJob
{
    public NativeArray<GenericFieldIncrementValue> Values;
    public NativeArray<int> Outputs;
    public NativeArray<int> Prefix;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        GenericFieldIncrementValue* valuePtr = (GenericFieldIncrementValue*)Values.GetUnsafePtr();
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = valuePtr[i].Count++;
            if (Limits[i] == 5) return;
            Prefix[i] = ++valuePtr[i].Count;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_old_", result.Cpp);
        Assert.Contains("__autosimd_staged_new_", result.Cpp);
        Assert.DoesNotContain("__ej_view_valuePtr", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkFieldIncrementAsValueStagedWritesVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public struct ChunkFieldIncrementValue
{
    public int Count;
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldIncrementValueJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkFieldIncrementValue>();
        var outputs = chunk.GetComponentDataSpan<int>();
        var prefixes = chunk.GetComponentDataSpan<int>();
        var limits = chunk.GetComponentDataSpan<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index].Count++;
            if (limits[index] == 5) return;
            prefixes[index] = ++values[index].Count;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_old_", result.Cpp);
        Assert.Contains("__autosimd_staged_new_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobSwitchExpressionDeclarationPatternsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericSwitchPatternJob : IJob
{
    public NativeArray<int> Values, Outputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Values[i] switch { int y and > 5 => y * 2, int y and < -5 => y - 1, int y when y == 0 => 100, _ => 0 };
            if (Limits[i] == 5) return;
            Outputs[i] += Values[i] switch { int y when y > 100 => 1, _ => 0 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkSwitchExpressionDeclarationPatternsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchPatternJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { int y and > 5 => y * 2, int y and < -5 => y - 1, int y when y == 0 => 100, _ => 0 };
            if (limits[index] == 5) return;
            outputs[index] += values[index] switch { int y when y > 100 => 1, _ => 0 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobSwitchExpressionEnumBoolNarrowSelectorsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public enum GenericSwitchMode : byte { Zero = 0, One = 1, Two = 2, High = 255 }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericSwitchSelectorJob : IJob
{
    public NativeArray<GenericSwitchMode> Modes;
    public NativeArray<byte> Bytes;
    public NativeArray<uint> UInts;
    public NativeArray<bool> Bools;
    public NativeArray<int> Outputs, BoolOutputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Modes[i] switch { GenericSwitchMode.Zero => 10, GenericSwitchMode.One or GenericSwitchMode.Two => 20, GenericSwitchMode.High => 30, _ => 40 };
            Outputs[i] += Bytes[i] switch { 0 => 1, > 100 and <= 200 => 2, _ => 3 };
            BoolOutputs[i] = Bools[i] switch { true => 5, _ => 7 };
            if (Limits[i] == 5) return;
            Outputs[i] += Modes[i] switch { GenericSwitchMode.Zero => 1, _ => 2 };
            Outputs[i] += Bytes[i] switch { > 127 => 31, not > 127 => 37 };
            Outputs[i] += UInts[i] switch { > 2147483647u => 41, <= 2147483647u => 43 };
            Outputs[i] += Bytes[i] switch { 0 or >= 200 => 47, > 0 and < 200 => 53 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkSwitchExpressionEnumBoolNarrowSelectorsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
public enum ChunkSwitchMode : byte { Zero = 0, One = 1, Two = 2, High = 255 }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchSelectorJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var modes = chunk.GetComponentDataNativeArray<ChunkSwitchMode>();
        var bytes = chunk.GetComponentDataNativeArray<byte>();
        var uints = chunk.GetComponentDataNativeArray<uint>();
        var bools = chunk.GetComponentDataNativeArray<bool>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var boolOutputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < modes.Length; index++)
        {
            outputs[index] = modes[index] switch { ChunkSwitchMode.Zero => 10, ChunkSwitchMode.One or ChunkSwitchMode.Two => 20, ChunkSwitchMode.High => 30, _ => 40 };
            outputs[index] += bytes[index] switch { 0 => 1, > 100 and <= 200 => 2, _ => 3 };
            boolOutputs[index] = bools[index] switch { true => 5, _ => 7 };
            if (limits[index] == 5) return;
            outputs[index] += modes[index] switch { ChunkSwitchMode.Zero => 1, _ => 2 };
            outputs[index] += bytes[index] switch { > 127 => 31, not > 127 => 37 };
            outputs[index] += uints[index] switch { > 2147483647u => 41, <= 2147483647u => 43 };
            outputs[index] += bytes[index] switch { 0 or >= 200 => 47, > 0 and < 200 => 53 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobCharOrderedRangeSwitchVectorizes()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericCharRangeJob : IJob
{
    public NativeArray<char> Chars;
    public NativeArray<int> Outputs;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Outputs[i] = Chars[i] switch { >= 'a' and <= 'z' => 1, < 'a' or > 'z' => 2 };
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobSwitchExpressionEntJoyPureMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericSwitchMathJob : IJob
{
    public NativeArray<int> Values, Outputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Values[i] switch { < 0 => math.max(Values[i], -Values[i] + 7), 0 => math.max(Values[i], Values[i] + 4), > 0 and <= 10 => math.clamp(Values[i] + 8, Values[i], Values[i] + 2), _ => math.min(Values[i], Values[i] - 5) };
            if (Limits[i] == 5) return;
            Outputs[i] += Values[i] switch { < 0 => math.max(Values[i], -Values[i]) - Values[i], 0 => math.max(Values[i], Values[i] + 1), _ => math.max(Values[i], Values[i] - 4) - Values[i] };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkSwitchExpressionEntJoyPureMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchMathJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { < 0 => math.max(values[index], -values[index] + 7), 0 => math.max(values[index], values[index] + 4), > 0 and <= 10 => math.clamp(values[index] + 8, values[index], values[index] + 2), _ => math.min(values[index], values[index] - 5) };
            if (limits[index] == 5) return;
            outputs[index] += values[index] switch { < 0 => math.max(values[index], -values[index]) - values[index], 0 => math.max(values[index], values[index] + 1), _ => math.max(values[index], values[index] - 4) - values[index] };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobMixedEntJoyMathSwitchAndBodyVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericMixedMathJob : IJob
{
    public NativeArray<int> Values, Outputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Values[i] switch { < 0 => math.max(Values[i], 10), 0 => math.clamp(Values[i], 3, 7), > 0 and <= 10 => math.max(Values[i], 5), _ => math.min(Values[i], 100) };
            if (Limits[i] == 5) return;
            Outputs[i] += math.min(Values[i], 50) - math.max(Values[i], 5);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int>(10)", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkMixedEntJoyMathSwitchAndBodyVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkMixedMathJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { < 0 => math.max(values[index], 10), 0 => math.clamp(values[index], 3, 7), > 0 and <= 10 => math.max(values[index], 5), _ => math.min(values[index], 100) };
            if (limits[index] == 5) return;
            outputs[index] += math.min(values[index], 50) - math.max(values[index], 5);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int>(10)", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobExhaustiveSwitchWithoutDiscardVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericExhaustiveSwitchJob : IJob
{
    public NativeArray<bool> Flags;
    public NativeArray<int> Values, Outputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Flags[i] switch { true => 5, false => 7 };
            if (Limits[i] == 5) return;
            Outputs[i] += Values[i] switch { int y => y * 2 + 1 };
            Outputs[i] += Flags[i] switch { true or false => 11 };
            Outputs[i] += Flags[i] switch { not true => 13, not false => 17 };
            Outputs[i] += Values[i] switch { > 0 => 23, not > 0 => 29 };
            Outputs[i] += Values[i] switch { not (>= 0 and <= 10) => 43, >= 0 and <= 10 => 47 };
            Outputs[i] += Values[i] switch { < 0 => 53, >= 0 and <= 10 => 59, > 10 => 61 };
            Outputs[i] += Values[i] switch { int y and >= 0 => y + 71, int y and < 0 => 73 };
            Outputs[i] += Flags[i] switch { bool flagValue and true => 1, bool flagValue and not true => 0 };
            Outputs[i] += Values[i] switch { int x and int y and >= 0 => x + y + 83, int x and int y and < 0 => 89 };
            Outputs[i] += Values[i] switch { int y and >= 0 when true => y + 67, int y and < 0 when true => 71 };
            Outputs[i] += Flags[i] switch { bool flagValue and true when true => 3, bool flagValue and not true when true => 5 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkExhaustiveSwitchWithoutDiscardVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkExhaustiveSwitchJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = flags[index] switch { true => 5, false => 7 };
            if (limits[index] == 5) return;
            outputs[index] += values[index] switch { int y => y * 2 + 1 };
            outputs[index] += flags[index] switch { true or false => 11 };
            outputs[index] += flags[index] switch { not true => 13, not false => 17 };
            outputs[index] += values[index] switch { > 0 => 23, not > 0 => 29 };
            outputs[index] += values[index] switch { not (>= 0 and <= 10) => 43, >= 0 and <= 10 => 47 };
            outputs[index] += values[index] switch { < 0 => 53, >= 0 and <= 10 => 59, > 10 => 61 };
            outputs[index] += values[index] switch { int y and >= 0 => y + 71, int y and < 0 => 73 };
            outputs[index] += flags[index] switch { bool flagValue and true => 1, bool flagValue and not true => 0 };
            outputs[index] += values[index] switch { int x and int y and >= 0 => x + y + 83, int x and int y and < 0 => 89 };
            outputs[index] += values[index] switch { int y and >= 0 when true => y + 67, int y and < 0 when true => 71 };
            outputs[index] += flags[index] switch { bool flagValue and true when true => 3, bool flagValue and not true when true => 5 };
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_value_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobUnsignedNarrowSystemMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericUnsignedMathJob : IJob
{
    public NativeArray<uint> Values, Outputs;
    public NativeArray<byte> Bytes, ByteOutputs;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Math.Min(Values[i], 100u) + Math.Max(Values[i], 20u);
            Outputs[i] += Values[i] switch { > 100u => Math.Clamp(Values[i], 50u, 200u), > 20u => Math.Min(Values[i], 80u), _ => Math.Max(Values[i], 30u) };
            ByteOutputs[i] = Math.Max(Bytes[i], (byte)50);
            if (Limits[i] == 5) return;
            Outputs[i] += (uint)Math.Min(Bytes[i], (byte)8);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_lt_u32", result.Cpp);
        Assert.Contains("simd_gt_u32", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkUnsignedNarrowSystemMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUnsignedMathJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<uint>();
        var outputs = chunk.GetComponentDataNativeArray<uint>();
        var bytes = chunk.GetComponentDataNativeArray<byte>();
        var byteOutputs = chunk.GetComponentDataNativeArray<byte>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = Math.Min(values[index], 100u) + Math.Max(values[index], 20u);
            outputs[index] += values[index] switch { > 100u => Math.Clamp(values[index], 50u, 200u), > 20u => Math.Min(values[index], 80u), _ => Math.Max(values[index], 30u) };
            byteOutputs[index] = Math.Max(bytes[index], (byte)50);
            if (limits[index] == 5) return;
            outputs[index] += (uint)Math.Min(bytes[index], (byte)8);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_lt_u32", result.Cpp);
        Assert.Contains("simd_gt_u32", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobNarrowSignedSystemMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericNarrowSignedMathJob : IJob
{
    public NativeArray<sbyte> Sbytes;
    public NativeArray<short> Shorts;
    public NativeArray<ushort> Words;
    public NativeArray<int> Outputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Math.Sign(Sbytes[i]) + Math.Clamp(Shorts[i], (short)-100, (short)100);
            Outputs[i] += Math.Sign(Shorts[i]) * 2 + Math.Clamp(Sbytes[i], (sbyte)-30, (sbyte)30);
            if (Limits[i] == 5) return;
            Outputs[i] += Math.Min(Words[i], (ushort)50000) - Math.Max(Words[i], (ushort)40000);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkNarrowSignedSystemMathVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowSignedMathJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var sbytes = chunk.GetComponentDataNativeArray<sbyte>();
        var shorts = chunk.GetComponentDataNativeArray<short>();
        var words = chunk.GetComponentDataNativeArray<ushort>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < sbytes.Length; index++)
        {
            outputs[index] = Math.Sign(sbytes[index]) + Math.Clamp(shorts[index], (short)-100, (short)100);
            outputs[index] += Math.Sign(shorts[index]) * 2 + Math.Clamp(sbytes[index], (sbyte)-30, (sbyte)30);
            if (limits[index] == 5) return;
            outputs[index] += Math.Min(words[index], (ushort)50000) - Math.Max(words[index], (ushort)40000);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_staged_chunk_write_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobFloatRoundingVariantsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericFloatRoundingJob : IJob
{
    public NativeArray<float> Values, Outputs;
    public NativeArray<int> Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = MathF.Round(Values[i], 2) + MathF.Round(Values[i], MidpointRounding.AwayFromZero) + MathF.Round(Values[i], 1, MidpointRounding.ToZero);
            if (Limits[i] == 5) return;
            Outputs[i] += MathF.Floor(Values[i]) + MathF.Ceiling(Values[i]) + MathF.Truncate(Values[i]);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("map_simd_float", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.Contains("roundMode", result.Cpp);
        Assert.Contains("roundDigitsMode", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ChunkFloatRoundingVariantsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.ECS; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatRoundingJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<float>();
        var outputs = chunk.GetComponentDataNativeArray<float>();
        var limits = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = MathF.Round(values[index], 2) + MathF.Round(values[index], MidpointRounding.AwayFromZero) + MathF.Round(values[index], 1, MidpointRounding.ToZero);
            if (limits[index] == 5) return;
            outputs[index] += MathF.Floor(values[index]) + MathF.Ceiling(values[index]) + MathF.Truncate(values[index]);
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("map_simd_float", result.Cpp);
        Assert.Contains("roundDigits", result.Cpp);
        Assert.Contains("roundMode", result.Cpp);
        Assert.Contains("roundDigitsMode", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void IJobMultiDeclarationAndChainSwitchVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GenericMultiDeclJob : IJob
{
    public NativeArray<int> Values, Outputs;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Outputs[i] = Values[i] switch { int x and int y and > 0 => x + y, _ => 0 };
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
    }
}
