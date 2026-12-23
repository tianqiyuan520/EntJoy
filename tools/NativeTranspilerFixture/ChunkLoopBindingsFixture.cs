using System;
using System.Reflection;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

public struct ChunkLoopValue : IComponentData
{
    public int Id, Limit, Count;
    public float Value;
}

public struct ChunkLoopTag : IComponentData { }
public struct ChunkFloatSignValue : IComponentData { public float Value; public int Result; }
public struct ChunkIntAbsValue : IComponentData { public int Value; public int Result; }
public struct ChunkLimitValue : IComponentData { public int Limit; }
public struct ChunkCopyNested { public int A; public int B; }
public struct ChunkCopyHolder : IComponentData { public ChunkCopyNested Left; public ChunkCopyNested Right; }
public struct ChunkCopyLimit : IComponentData { public int Limit; }

public struct ChunkRangeSource : IComponentData { public int Value; }
public struct ChunkRangeTarget : IComponentData { public int Value; }
public struct ChunkContinueValue : IComponentData { public int Number; }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkRangeJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var source = chunk.GetComponentDataNativeArray<ChunkRangeSource>();
        var target = chunk.GetComponentDataNativeArray<ChunkRangeTarget>();
        for (int i = 1; i < source.Length - 1; i++)
        {
            var value = target[i];
            value.Value = source[i - 1].Value + source[i + 1].Value;
            target[i] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkPostIncrementJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkLoopValue>();
        for (int entity = 0; entity <= values.Length + (-1); ++entity)
        {
            int index = entity;
            values[index].Count++;
        }
    }
}

[NativeTranspile]
public struct ScalarChunkReturnJob : IJobChunk
{
    public NativeArray<int> Steps;
    public int StepIndex;

    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        var first = values[0];
        StepIndex++;
        first.Count += Steps[StepIndex % Steps.Length];
        StepIndex--;
        values[0] = first;
        if (values.Length > 0) return;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopJob : IJobChunk
{
    public int Mode, Iterations;

    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (Mode == 0)
            {
                var delta = value.Limit > 2 ? 0.5f : 0.25f;
                for (int k = 0; k < 3; k++) value.Value += delta;
            }
            else if (Mode == 1)
            {
                for (int k = 0; k < Iterations; k += 2)
                {
                    if ((k & 3) == 0) continue;
                    value.Count += k;
                    if (k > value.Id % 7) break;
                }
            }
            else if (Mode == 2)
            {
                var end = value.Limit;
                for (int k = 0; k < end; k++)
                {
                    if ((k & 1) == 0) continue;
                    value.Value += k + 0.5f;
                    end--;
                    if (k > value.Id % 4) break;
                }
            }
            else if (Mode == 3)
            {
                for (int y = 0; y < 2; y++)
                    for (int x = 1; x <= value.Limit; x += 2)
                    {
                        if (x == 3) continue;
                        value.Count += x + y;
                        if (x > 7) break;
                    }
                { var x = 0.5f; value.Value += x; }
            }
            else if (Mode == 4)
            {
                for (int k = value.Limit; k >= 0; k -= 2)
                {
                    value.Count += k;
                    if (k == 2) break;
                }
            }
            else
            {
                for (int k = 0; k < chunk.Count; k++)
                {
                    if (k == value.Limit) break;
                    value.Count++;
                }
            }
            if (Mode == 2)
            {
                if ((value.Id & 1) == 0) values[index] = value;
            }
            else values[index] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            for (int k = 0; k < 3; k++)
            {
                if (value.Id % 11 == 5) return;
                value.Count++;
            }
            values[index] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatSignJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkFloatSignValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Result = Math.Sign(values[i].Value);
            values[i] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkIntAbsJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkIntAbsValue>();
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Result = Math.Abs(values[i].Value);
            values[i] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteBeforeReturnJob : IJobChunk
{
    public float Bias;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var extras = chunk.GetComponentDataNativeArray<float>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            extras[index] = Bias;
            if (limits[index].Limit == 5) return;
        }
    }
}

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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteReadReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            if (values[index] == 15) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkWriteTwiceReadReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] = values[index] + 5;
            if (values[index] == 20) return;
        }
    }
}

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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkIncrementReturnJob : IJobChunk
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
}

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
}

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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkRemainderReturnJob : IJobChunk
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] >>= 1;
            if (values[index] == 10) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkVaryingLeftShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] <<= limits[index].Limit;
            if (index == 5) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkVaryingRightShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index + 10;
            values[index] >>= limits[index].Limit;
            if (index == 5) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUnsignedRightShiftReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index - 10;
            values[index] >>>= limits[index].Limit;
            if (index == 5) return;
        }
    }
}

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
            if (index == 5) return;
        }
    }
}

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
}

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
            if (values[index] == 6) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleWriteReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<double>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = index;
            values[index] += 2.5;
            if (values[index] == 5.5) return;
        }
    }
}

public struct ChunkDoubleFieldValue : IComponentData
{
    public double Value;
    public double Other;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleFieldReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkDoubleFieldValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Value = index + 0.5;
            if (index == 3) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopSnapshotJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            value.Value += 10;
            var snapshot = values[index].Value;
            for (int k = 0; k < 3; k++) value.Count++;
            value.Value = snapshot;
            values[index] = value;
            var updated = values[index];
            updated.Value += updated.Value;
            values[index] = updated;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopAliasSnapshotJob : IJobChunk
{
    public int cursor;
    public int row;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int cursor = 0; cursor < values.Length; cursor++)
        {
            var row = values[cursor];
            var rowSnapshot = row;
            row.Value += 1;
            values[cursor] = row;
            var rowWrite = values[cursor];
            rowWrite.Value += rowSnapshot.Value;
            values[cursor] = rowWrite;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkLoopVersionedIndexJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchJob : IJobChunk
{
    public int Mode;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkLoopValue>();
        for (int index = 0; index < values.Length; index++)
        {
            {
                var value = values[index];
                int mode = Mode;
                switch (mode)
                {
                    case int first and int second and 0:
                        value.Value += 1;
                        break;
                    default:
                        value.Value += 2;
                        break;
                }
                values[index] = value;
            }
        }
    }
}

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
                case int first and int second and 0: values[index] = 10; break;
                case int third and int fourth and 1: values[index] = 20; break;
                default: values[index] = 30; break;
            }
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkContinueJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkContinueValue>();
        for (int index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if ((value.Number & 1) != 0) continue;
            value.Number = value.Number * 2;
            values[index] = value;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkMultipleReturnJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] + 1;
            if (limits[index].Limit == 3) return;
            values[index] += 2;
            if (limits[index].Limit == 7) return;
            values[index] += 4;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUintStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] + 1u;
            if (limits[index].Limit == 5) return;
            values[index] += 2u;
            values[index] >>= 1;
            values[index] += 3u;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var bytes = chunk.GetComponentDataNativeArray<byte>();
        var shorts = chunk.GetComponentDataNativeArray<short>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < bytes.Length; index++)
        {
            bytes[index] += 1;
            shorts[index] >>= 1;
            if (limits[index].Limit == 5) return;
            bytes[index] <<= 1;
            shorts[index] += 300;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkBoolStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var input = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < flags.Length; index++)
        {
            flags[index] = input[index] > 10;
            if (limits[index].Limit == 5) return;
            flags[index] |= (input[index] & 1) != 0;
            flags[index] ^= input[index] == 3;
        }
    }
}

public struct ChunkFieldOpsValue
{
    public int Count;
    public float Value;
    public double Weight;
    public ushort Flags;
    public uint Bits;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldOpsStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkFieldOpsValue>();
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 3;
            values[index].Value %= 1.5f;
            values[index].Weight *= 0.5;
            values[index].Flags = 300;
            values[index].Bits >>= 1;
            if (limits[index].Limit == 5) return;
        }
    }
}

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
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count++;
            values[index].Value += 0.5f;
            values[index].Bits++;
            values[index].Quotient /= 3u;
            values[index].Remainder %= 7u;
            if (limits[index].Limit == 5) return;
        }
    }
}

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
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 1;
            values[index].Count *= 2;
            if (limits[index].Limit == 5) return;
            if (values[index].Count > 100) return;
            values[index].Count -= 3;
        }
    }
}

public struct ChunkNarrowBoolFields
{
    public ushort Count;
    public byte Flags;
    public sbyte Delta;
    public bool Enabled;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowBoolFieldStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkNarrowBoolFields>();
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Count += 300;
            values[index].Flags -= 5;
            values[index].Delta -= 1;
            values[index].Enabled ^= (values[index].Flags & 1) != 0;
            if (values[index].Count > 100) return;
            values[index].Count += 1;
            if (limits[index].Limit == 5) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchExpressionStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = values[index] switch { < 0 => -1, 0 => 0, > 0 and <= 5 => 1, _ => 2 };
            if (limits[index].Limit == 5) return;
            values[index] += values[index] switch { 1 or 2 => 7, _ => 3 };
        }
    }
}

public struct ChunkDoubleModValue
{
    public double Value;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkDoubleFieldModStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkDoubleModValue>();
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            values[index].Value %= 2.25;
            if (limits[index].Limit == 5) return;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkTypedSwitchExpressionStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var floats = chunk.GetComponentDataNativeArray<float>();
        var doubles = chunk.GetComponentDataNativeArray<double>();
        var uints = chunk.GetComponentDataNativeArray<uint>();
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            floats[index] = values[index] switch { < 0 => Math.Max(values[index], -10) + 0.5f, 0 => 1.25f, > 0 and <= 5 => 2.5f, _ => 3.75f };
            doubles[index] = values[index] switch { < 0 => -values[index] * 0.25, 0 => 0.5, _ => values[index] + 0.125 };
            uints[index] = (uint)values[index] switch { 0u => 1u, > 100u => (uint)values[index] - 100u, _ => 7u };
            flags[index] = values[index] switch { < 0 => true, 0 => false, _ when values[index] > 5 => true, _ => false };
            if (limits[index].Limit == 5) return;
        }
    }
}

public struct ChunkIncrementAsValueFields
{
    public int Count;
    public ushort Flags;
}

public struct ChunkIncrementResult
{
    public int Old;
    public int Prefix;
    public int Combined;
    public uint FlagOutput;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFieldIncrementAsValueStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<ChunkIncrementAsValueFields>();
        var results = chunk.GetComponentDataSpan<ChunkIncrementResult>();
        var limits = chunk.GetComponentDataSpan<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            results[index].Old = values[index].Count++;
            if (limits[index].Limit == 5) return;
            results[index].Prefix = ++values[index].Count;
            results[index].FlagOutput = values[index].Flags++;
            results[index].Combined = values[index].Count + values[index].Flags;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchPatternStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { int y and > 5 => y * 2, int y and < -5 => y - 1, int y when y == 0 => 100, _ => 0 };
            if (limits[index].Limit == 5) return;
            outputs[index] += values[index] switch { int y when y > 100 => 1, _ => 0 };
        }
    }
}

public enum ChunkSwitchSelectorMode : byte { Zero = 0, One = 1, Two = 2, High = 255 }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchSelectorStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var modes = chunk.GetComponentDataNativeArray<ChunkSwitchSelectorMode>();
        var bytes = chunk.GetComponentDataNativeArray<byte>();
        var bools = chunk.GetComponentDataNativeArray<bool>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < modes.Length; index++)
        {
            outputs[index] = modes[index] switch { ChunkSwitchSelectorMode.Zero => 10, ChunkSwitchSelectorMode.One or ChunkSwitchSelectorMode.Two => 20, ChunkSwitchSelectorMode.High => 30, _ => 40 };
            outputs[index] += bytes[index] switch { 0 => 1, > 100 and <= 200 => 2, _ => 3 };
            if (limits[index].Limit == 5) return;
            outputs[index] += bools[index] switch { true => 5, _ => 7 };
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkSwitchMathStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { < 0 => (uint)math.max(values[index], -values[index] + 7), 0 => (uint)math.max(values[index], values[index] + 4), > 0 and <= 10 => (uint)math.clamp(values[index] + 8, values[index], values[index] + 2), _ => (uint)math.min(values[index], values[index] - 5) };
            if (limits[index].Limit == 5) return;
            outputs[index] += values[index] switch { < 0 => (uint)(math.max(values[index], -values[index]) - values[index]), 0 => (uint)math.max(values[index], values[index] + 1), _ => (uint)(math.max(values[index], values[index] - 4) - values[index]) };
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkMixedMathStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = values[index] switch { < 0 => (uint)math.max(values[index], 10), 0 => (uint)math.clamp(values[index], 3, 7), > 0 and <= 10 => (uint)math.max(values[index], 5), _ => (uint)math.min(values[index], 100) };
            if (limits[index].Limit == 5) return;
            outputs[index] += (uint)(math.min(values[index], 50) - math.max(values[index], 5));
        }
    }
}


[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkExhaustiveSwitchStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var flags = chunk.GetComponentDataNativeArray<bool>();
        var values = chunk.GetComponentDataNativeArray<int>();
        var outputs = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = flags[index] switch { true => 5u, false => 7u };
            if (limits[index].Limit == 5) return;
            outputs[index] += values[index] switch { int y => (uint)(y * 2 + 1) };
            outputs[index] += flags[index] switch { true or false => 11u };
            outputs[index] += flags[index] switch { not true => 13u, not false => 17u };
            outputs[index] += values[index] switch { > 0 => 23u, not > 0 => 29u };
            outputs[index] += values[index] switch { not (>= 0 and <= 10) => 43u, >= 0 and <= 10 => 47u };
            outputs[index] += values[index] switch { < 0 => 53u, >= 0 and <= 10 => 59u, > 10 => 61u };
            outputs[index] += values[index] switch { int y and >= 0 => (uint)(y + 71), int y and < 0 => 73u };
            outputs[index] += flags[index] switch { bool flagValue and true => 1u, bool flagValue and not true => 0u };
            outputs[index] += values[index] switch { int x and int y and >= 0 => (uint)(x + y + 81), _ => 79u };
            outputs[index] += values[index] switch { int x and int y and >= 0 => (uint)(x + y + 83), int x and int y and < 0 => 89u };
            outputs[index] += values[index] switch { int y and >= 0 when true => (uint)(y + 67), int y and < 0 when true => 71u };
            outputs[index] += flags[index] switch { bool flagValue and true when true => 3u, bool flagValue and not true when true => 5u };
        }
    }
}

public struct ChunkUnsignedMathInput : IComponentData
{
    public uint Value;
    public byte Byte;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkUnsignedMathStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var inputs = chunk.GetComponentDataNativeArray<ChunkUnsignedMathInput>();
        var outputs = chunk.GetComponentDataNativeArray<uint>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < inputs.Length; index++)
        {
            outputs[index] = Math.Min(inputs[index].Value, 100u) + Math.Max(inputs[index].Value, 20u);
            outputs[index] += inputs[index].Value switch { > 100u => Math.Clamp(inputs[index].Value, 50u, 200u), > 20u => Math.Min(inputs[index].Value, 80u), _ => Math.Max(inputs[index].Value, 30u) };
            outputs[index] += (uint)Math.Max(inputs[index].Byte, (byte)50);
            if (limits[index].Limit == 5) return;
            outputs[index] += (uint)Math.Min(inputs[index].Byte, (byte)8);
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkNarrowSignedMathStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var sbytes = chunk.GetComponentDataNativeArray<sbyte>();
        var shorts = chunk.GetComponentDataNativeArray<short>();
        var words = chunk.GetComponentDataNativeArray<ushort>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < sbytes.Length; index++)
        {
            outputs[index] = Math.Sign(sbytes[index]) + Math.Clamp(shorts[index], (short)-100, (short)100);
            outputs[index] += Math.Sign(shorts[index]) * 2 + Math.Clamp(sbytes[index], (sbyte)-30, (sbyte)30);
            if (limits[index].Limit == 5) return;
            outputs[index] += Math.Min(words[index], (ushort)50000) - Math.Max(words[index], (ushort)40000);
        }
    }
}

public struct ChunkFloatRoundingInput : IComponentData
{
    public float Value;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkFloatRoundingStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<ChunkFloatRoundingInput>();
        var outputs = chunk.GetComponentDataNativeArray<float>();
        var limits = chunk.GetComponentDataNativeArray<ChunkLimitValue>();
        for (int index = 0; index < values.Length; index++)
        {
            outputs[index] = MathF.Round(values[index].Value, 2) + MathF.Round(values[index].Value, MidpointRounding.AwayFromZero) + MathF.Round(values[index].Value, 1, MidpointRounding.ToZero);
            if (limits[index].Limit == 5) return;
            outputs[index] += MathF.Floor(values[index].Value) + MathF.Ceiling(values[index].Value) + MathF.Truncate(values[index].Value);
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ChunkCharRangeStagedJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var chars = chunk.GetComponentDataNativeArray<char>();
        var outputs = chunk.GetComponentDataNativeArray<int>();
        for (int index = 0; index < chars.Length; index++)
            outputs[index] = chars[index] switch { >= 'a' and <= 'z' => 1, < 'a' or > 'z' => 2 };
    }
}

public static unsafe class ChunkLoopBindingsFixture
{
    // 取「只收 Chunk」的那个内部构造：ArchetypeChunk 另有一个带 QueryReadState 的重载。
    private static readonly ConstructorInfo ViewConstructor = typeof(ArchetypeChunk)
        .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(c => c.GetParameters().Length == 1);
    private static readonly MethodInfo AliasImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkLoopAliasSnapshotJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FloatSignImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFloatSignJob_", StringComparison.Ordinal));
    private static readonly MethodInfo IntAbsImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkIntAbsJob_", StringComparison.Ordinal));
    private static readonly MethodInfo WriteBeforeReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkWriteBeforeReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo StructFieldCopyReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkStructFieldCopyReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo WriteReadReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkWriteReadReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo WriteTwiceReadReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkWriteTwiceReadReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo CompoundAddReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkCompoundAddReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo IncrementReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkIncrementReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo PostIncrementValueImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkPostIncrementValueReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo PreIncrementValueImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkPreIncrementValueReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo RemainderReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkRemainderReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo ShiftReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkShiftReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo VaryingLeftShiftReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkVaryingLeftShiftReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo VaryingRightShiftReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkVaryingRightShiftReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo UnsignedRightShiftReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkUnsignedRightShiftReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FloatRemainderReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFloatRemainderReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FloatDivideReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFloatDivideReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo IntDivideReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkIntDivideReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo DoubleWriteReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkDoubleWriteReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo DoubleFieldReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkDoubleFieldReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo VaryingSwitchImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkVaryingSwitchJob_", StringComparison.Ordinal));
    private static readonly MethodInfo ContinueImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkContinueJob_", StringComparison.Ordinal));
    private static readonly MethodInfo MultipleReturnImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkMultipleReturnJob_", StringComparison.Ordinal));
    private static readonly MethodInfo UintStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkUintStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo NarrowStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkNarrowStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo BoolStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkBoolStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FieldOpsStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFieldOpsStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FieldIncrementStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFieldIncrementStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FieldReadStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFieldReadStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo NarrowBoolFieldStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkNarrowBoolFieldStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo SwitchExpressionStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkSwitchExpressionStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo DoubleFieldModStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkDoubleFieldModStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo TypedSwitchStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkTypedSwitchExpressionStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FieldIncrementAsValueStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFieldIncrementAsValueStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo SwitchPatternStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkSwitchPatternStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo SwitchSelectorStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkSwitchSelectorStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo SwitchMathStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkSwitchMathStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo MixedMathStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkMixedMathStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo ExhaustiveSwitchStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkExhaustiveSwitchStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo UnsignedMathStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkUnsignedMathStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo NarrowSignedMathStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkNarrowSignedMathStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo FloatRoundingStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkFloatRoundingStagedJob_", StringComparison.Ordinal));
    private static readonly MethodInfo CharRangeStagedImmediate = typeof(NativeTranspiler.Bindings.NativeExports)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name.StartsWith("RunImmediate_ChunkCharRangeStagedJob_", StringComparison.Ordinal));

    public static void Run()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkLoopBindings");
            var types = new ComponentType[] { typeof(ChunkLoopValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            var query = new QueryBuilder().WithAll<ChunkLoopValue>();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
            for (int scenario = 0; scenario < 9; scenario++)
            {
                Fill(world);
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    // 真实 Chunk 的托管视图直接调用原始 C# Execute，绕过原生绑定。
                    var view = (ArchetypeChunk)ViewConstructor.Invoke(new object[] { chunk });
                    if (scenario < 6) new ChunkLoopJob { Mode = scenario, Iterations = 12 }.Execute(view, default);
                    else if (scenario == 6) new ChunkLoopReturnJob().Execute(view, default);
                    else if (scenario == 7) new ChunkLoopSnapshotJob().Execute(view, default);
                    else new ChunkLoopAliasSnapshotJob().Execute(view, default);
                }
                var expected = Read(world);
                for (int path = 0; path < 3; path++)
                {
                    Fill(world);
                    if (scenario < 6)
                    {
                        var job = new ChunkLoopJob { Mode = scenario, Iterations = 12 };
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopJob_F01A619737E3BC3A(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopJob_F01A619737E3BC3A(ref job, query, default, world).Complete();
                        else RunRaw(ref job, world, query, required);
                    }
                    else if (scenario == 6)
                    {
                        var job = new ChunkLoopReturnJob();
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopReturnJob_336C878115307878(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopReturnJob_336C878115307878(ref job, query, default, world).Complete();
                        else RunRaw(ref job, world, query, required);
                    }
                    else if (scenario == 7)
                    {
                        var job = new ChunkLoopSnapshotJob();
                        if (path == 0) NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkLoopSnapshotJob_3B702621364280FA(ref job, query, world);
                        else if (path == 1) NativeTranspiler.Bindings.NativeExports.Schedule_ChunkLoopSnapshotJob_3B702621364280FA(ref job, query, default, world).Complete();
                        else RunRaw(ref job, world, query, required);
                    }
                    else
                    {
                        var job = new ChunkLoopAliasSnapshotJob();
                        if (path == 0) AliasImmediate.Invoke(null, new object[] { job, query, world });
                        else RunRaw(ref job, world, query, required);
                    }
                    var actual = Read(world);
                    for (int i = 0; i < length; i++)
                    {
                        if (actual[i].Count != expected[i].Count || actual[i].Value != expected[i].Value)
                            throw new InvalidOperationException($"Chunk loop N={length}, scenario={scenario}, path={path}, index={i}: {actual[i].Count}/{expected[i].Count}, {actual[i].Value}/{expected[i].Value}");
                        comparisons++;
                    }
                }
            }
        }
        CheckScalarRangeReturn();
        CheckColumnChangeMark();
        CheckChunkSwitch();
        CheckChunkVaryingSwitch();
        CheckChunkContinue();
        CheckChunkMultipleReturn();
        CheckChunkUintStaged();
        CheckChunkNarrowStaged();
        CheckChunkBoolStaged();
        CheckChunkFieldOpsStaged();
        CheckChunkFieldIncrementStaged();
        CheckChunkFieldReadStaged();
        CheckChunkNarrowBoolFieldStaged();
        CheckChunkSwitchExpressionStaged();
        CheckChunkDoubleFieldModStaged();
        CheckChunkTypedSwitchExpressionStaged();
        CheckChunkFieldIncrementAsValueStaged();
        CheckChunkSwitchPatternStaged();
        CheckChunkSwitchSelectorStaged();
        CheckChunkSwitchMathStaged();
        CheckChunkMixedMathStaged();
        CheckChunkExhaustiveSwitchStaged();
        CheckChunkUnsignedMathStaged();
        CheckChunkNarrowSignedMathStaged();
        CheckChunkFloatRoundingStaged();
        CheckChunkCharRangeStaged();
        CheckChunkRange();
        CheckChunkVersionedIndex();
        CheckChunkFloatSign();
        CheckChunkIntAbs();
        CheckChunkWriteBeforeReturn();
        CheckChunkStructFieldCopyBeforeReturn();
        CheckChunkWriteReadBeforeReturn();
        CheckChunkWriteTwiceReadBeforeReturn();
        CheckChunkCompoundAddBeforeReturn();
        CheckChunkIncrementBeforeReturn();
        CheckChunkIncrementValueBeforeReturn();
        CheckChunkRemainderBeforeReturn();
        CheckChunkShiftBeforeReturn();
        CheckChunkVaryingLeftShiftBeforeReturn();
        CheckChunkVaryingRightShiftBeforeReturn();
        CheckChunkUnsignedRightShiftBeforeReturn();
        CheckChunkFloatRemainderBeforeReturn();
        CheckChunkFloatDivideBeforeReturn();
        CheckChunkIntDivideBeforeReturn();
        CheckChunkDoubleBeforeReturn();
        CheckChunkDoubleFieldBeforeReturn();
        Console.WriteLine($"PASS: Chunk loop bindings: {comparisons} native/managed-source comparisons");
    }

    private static void CheckChunkIntDivideBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkIntDivideBeforeReturn");
            var types = new ComponentType[] { typeof(int) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = (i + 10) / 2;
                    if (expected[id] == 6) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkIntDivideReturnJob();
            IntDivideReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged int divide before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged int divide before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkFieldReadStaged()
    {
        int comparisons = 0;
        foreach (int scenario in new[] { 0, 1, 2, 3 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            int offset = scenario == 0 ? 0 : scenario == 1 ? 1 : 2;
            using var world = new World("ChunkFieldReadStaged");
            var types = new ComponentType[] { typeof(ChunkFieldReadValue), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldReadValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldReadValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Count = scenario < 2 ? id % 5 : scenario == 2 ? (id == 2 ? 50 : 0) : 50;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkFieldReadValue, ChunkLimitValue>();
            var job = new ChunkFieldReadStagedJob();
            FieldReadStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldReadValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldReadValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int initial = scenario < 2 ? id % 5 : scenario == 2 ? (id == 2 ? 50 : 0) : 50;
                    int expected = initial;
                    if (!returned)
                    {
                        int value = (initial + 1) * 2;
                        if (limits[i].Limit == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else if (value > 100)
                        {
                            expected = value;
                            returned = true;
                        }
                        else expected = value - 3;
                    }
                    if (values[i].Count != expected)
                        throw new InvalidOperationException(
                            $"Chunk field read staged scenario={scenario} {id}: {values[i].Count} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk field read-after-write staged semantics: {comparisons} native comparisons");
    }

    private static void CheckChunkFieldIncrementStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFieldIncrementStaged");
            var types = new ComponentType[] { typeof(ChunkFieldIncrementValue), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldIncrementValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldIncrementValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = new ChunkFieldIncrementValue
                    {
                        Count = id * 3 - 20,
                        Value = (id % 7) * 0.25f,
                        Bits = id % 2 == 0 ? uint.MaxValue : (uint)id,
                        Quotient = (uint)(id * 5 + 100),
                        Remainder = (uint)(id * 11 + 200)
                    };
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkFieldIncrementValue, ChunkLimitValue>();
            var job = new ChunkFieldIncrementStagedJob();
            FieldIncrementStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldIncrementValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldIncrementValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int ec = id * 3 - 20;
                    float ev = (id % 7) * 0.25f;
                    uint eb = id % 2 == 0 ? uint.MaxValue : (uint)id;
                    uint eq = (uint)(id * 5 + 100);
                    uint er = (uint)(id * 11 + 200);
                    if (!returned)
                    {
                        ec++;
                        ev += 0.5f;
                        eb = unchecked(eb + 1u);
                        eq /= 3u;
                        er %= 7u;
                        if (limits[i].Limit == 5) returned = true;
                    }
                    if (values[i].Count != ec || values[i].Value != ev || values[i].Bits != eb
                        || values[i].Quotient != eq || values[i].Remainder != er)
                        throw new InvalidOperationException(
                            $"Chunk field increment/divmod staged offset={offset} {id}: ({values[i].Count},{values[i].Value},{values[i].Bits},{values[i].Quotient},{values[i].Remainder}) != ({ec},{ev},{eb},{eq},{er})");
                    comparisons += 5;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk field increments and uint division/modulo staged writes: {comparisons} native comparisons");
    }

    private static void CheckChunkFieldOpsStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFieldOpsStaged");
            var types = new ComponentType[] { typeof(ChunkFieldOpsValue), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldOpsValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldOpsValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = new ChunkFieldOpsValue
                    {
                        Count = id * 7 - 30,
                        Value = (id % 5) * 2.5f + 0.25f,
                        Weight = id % 4 == 0 ? -8.0 : id * 1.25,
                        Flags = (ushort)(id * 17),
                        Bits = id % 3 == 0 ? 0x80000001u : (uint)id * 0x10000001u
                    };
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkFieldOpsValue, ChunkLimitValue>();
            var job = new ChunkFieldOpsStagedJob();
            FieldOpsStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFieldOpsValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFieldOpsValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int ec = id * 7 - 30;
                    float ev = (id % 5) * 2.5f + 0.25f;
                    double ew = id % 4 == 0 ? -8.0 : id * 1.25;
                    ushort ef = (ushort)(id * 17);
                    uint eb = id % 3 == 0 ? 0x80000001u : (uint)id * 0x10000001u;
                    if (!returned)
                    {
                        ec += 3;
                        ev %= 1.5f;
                        ew *= 0.5;
                        ef = 300;
                        eb >>= 1;
                        if (limits[i].Limit == 5) returned = true;
                    }
                    if (values[i].Count != ec || values[i].Value != ev || values[i].Weight != ew
                        || values[i].Flags != ef || values[i].Bits != eb)
                        throw new InvalidOperationException(
                            $"Chunk field ops staged offset={offset} {id}: ({values[i].Count},{values[i].Value},{values[i].Weight},{values[i].Flags},{values[i].Bits}) != ({ec},{ev},{ew},{ef},{eb})");
                    comparisons += 5;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk primitive field compound staged writes before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkNarrowBoolFieldStaged()
    {
        int comparisons = 0;
        foreach (int scenario in new[] { 0, 1, 2, 3 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            int offset = scenario == 0 ? 0 : scenario == 1 ? 1 : scenario == 2 ? 2 : 0;
            using var world = new World("ChunkNarrowBoolFieldStaged");
            var types = new ComponentType[] { typeof(ChunkNarrowBoolFields), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkNarrowBoolFields*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkNarrowBoolFields>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    ushort count = scenario == 2 && id != 2 ? (ushort)65236 : scenario == 3 ? (ushort)0
                        : scenario == 2 ? (ushort)0 : (ushort)65236;
                    if (scenario == 2 && id != 2) count = 65236;
                    values[i] = new ChunkNarrowBoolFields
                    {
                        Count = count,
                        Flags = unchecked((byte)(id * 17 + 3)),
                        Delta = unchecked((sbyte)(id % 5 == 0 ? -128 : id % 5 == 1 ? 127 : id * 7 - 20)),
                        Enabled = id % 3 == 0
                    };
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkNarrowBoolFields, ChunkLimitValue>();
            var job = new ChunkNarrowBoolFieldStagedJob();
            NarrowBoolFieldStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkNarrowBoolFields*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkNarrowBoolFields>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    ushort initialCount = scenario == 2 && id != 2 ? (ushort)65236 : scenario == 3 ? (ushort)0
                        : scenario == 2 ? (ushort)0 : (ushort)65236;
                    byte initialFlags = unchecked((byte)(id * 17 + 3));
                    sbyte initialDelta = unchecked((sbyte)(id % 5 == 0 ? -128 : id % 5 == 1 ? 127 : id * 7 - 20));
                    bool initialEnabled = id % 3 == 0;
                    ushort ec = initialCount;
                    byte ef = initialFlags;
                    sbyte ed = initialDelta;
                    bool ee = initialEnabled;
                    if (!returned)
                    {
                        ec = unchecked((ushort)(initialCount + 300));
                        ef = unchecked((byte)(initialFlags - 5));
                        ed = unchecked((sbyte)(initialDelta - 1));
                        ee = initialEnabled ^ ((ef & 1) != 0);
                        if (ec > 100) returned = true;
                        else
                        {
                            ec = unchecked((ushort)(ec + 1));
                            if (limits[i].Limit == 5) returned = true;
                        }
                    }
                    if (values[i].Count != ec || values[i].Flags != ef || values[i].Delta != ed || values[i].Enabled != ee)
                        throw new InvalidOperationException(
                            $"Chunk narrow/bool fields scenario={scenario} {id}: ({values[i].Count},{values[i].Flags},{values[i].Delta},{values[i].Enabled}) != ({ec},{ef},{ed},{ee})");
                    comparisons += 4;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk narrow/bool field compound staged writes: {comparisons} native comparisons");
    }

    private static void CheckChunkBoolStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkBoolStaged");
            var types = new ComponentType[] { typeof(bool), typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var flags = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var input = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    input[i] = id % 9 == 0 ? -5 : id % 9 == 1 ? 0 : id % 9 == 2 ? 3 : id % 9 == 3 ? 7
                        : id % 9 == 4 ? 10 : id % 9 == 5 ? 11 : id % 9 == 6 ? 42 : id % 9 == 7 ? -1 : 100;
                    flags[i] = id % 3 == 0;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<bool, int, ChunkLimitValue>();
            var job = new ChunkBoolStagedJob();
            BoolStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var flags = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int value = id % 9 == 0 ? -5 : id % 9 == 1 ? 0 : id % 9 == 2 ? 3 : id % 9 == 3 ? 7
                        : id % 9 == 4 ? 10 : id % 9 == 5 ? 11 : id % 9 == 6 ? 42 : id % 9 == 7 ? -1 : 100;
                    bool expected = id % 3 == 0;
                    if (!returned)
                    {
                        bool result = value > 10;
                        if (limits[i].Limit == 5)
                        {
                            expected = result;
                            returned = true;
                        }
                        else
                        {
                            result |= (value & 1) != 0;
                            result ^= value == 3;
                            expected = result;
                        }
                    }
                    if (flags[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk bool staged offset={offset} {id}: {flags[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk bool staged writes before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkNarrowStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkNarrowStaged");
            var types = new ComponentType[] { typeof(byte), typeof(short), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var bytes = (byte*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<byte>());
                var shorts = (short*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<short>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    bytes[i] = id % 3 == 0 ? (byte)127 : id % 3 == 1 ? (byte)255 : (byte)(id % 5);
                    shorts[i] = id % 4 == 0 ? (short)32767 : id % 4 == 1 ? (short)-32768
                        : id % 4 == 2 ? (short)-1 : (short)16384;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<byte, short, ChunkLimitValue>();
            var job = new ChunkNarrowStagedJob();
            NarrowStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var bytes = (byte*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<byte>());
                var shorts = (short*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<short>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    byte initialByte = id % 3 == 0 ? (byte)127 : id % 3 == 1 ? (byte)255 : (byte)(id % 5);
                    short initialShort = id % 4 == 0 ? (short)32767 : id % 4 == 1 ? (short)-32768
                        : id % 4 == 2 ? (short)-1 : (short)16384;
                    byte expectedByte = initialByte;
                    short expectedShort = initialShort;
                    if (!returned)
                    {
                        expectedByte = unchecked((byte)(initialByte + 1));
                        expectedShort = unchecked((short)(initialShort >> 1));
                        if (limits[i].Limit == 5) returned = true;
                        else
                        {
                            expectedByte = unchecked((byte)(expectedByte << 1));
                            expectedShort = unchecked((short)(expectedShort + 300));
                        }
                    }
                    if (bytes[i] != expectedByte || shorts[i] != expectedShort)
                        throw new InvalidOperationException(
                            $"Chunk narrow staged offset={offset} {id}: ({bytes[i]},{shorts[i]}) != ({expectedByte},{expectedShort})");
                    comparisons += 2;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk narrow integer staged writes before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkUintStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkUintStaged");
            var types = new ComponentType[] { typeof(uint), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id % 6 == 0 ? 0u : id % 6 == 1 ? 1u : id % 6 == 2 ? 100u
                        : id % 6 == 3 ? 0x80000000u : id % 6 == 4 ? uint.MaxValue : 7u;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var expected = new uint[length];
            bool returned = false;
            for (int id2 = 0; id2 < length; id2++)
            {
                uint initial = id2 % 6 == 0 ? 0u : id2 % 6 == 1 ? 1u : id2 % 6 == 2 ? 100u
                    : id2 % 6 == 3 ? 0x80000000u : id2 % 6 == 4 ? uint.MaxValue : 7u;
                if (returned) expected[id2] = initial;
                else
                {
                    uint value = unchecked(initial + 1u);
                    if ((id2 + offset) % 9 == 5)
                    {
                        expected[id2] = value;
                        returned = true;
                    }
                    else
                    {
                        value = unchecked(value + 2u);
                        value >>= 1;
                        expected[id2] = unchecked(value + 3u);
                    }
                }
            }
            var query = new QueryBuilder().WithAll<uint, ChunkLimitValue>();
            var job = new ChunkUintStagedJob();
            UintStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk uint staged offset={offset} {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk uint staged writes before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkMultipleReturn()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 4, 8 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkMultipleReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id * 5 + 1;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var expected = new int[length];
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int initial = id * 5 + 1;
                    if (returned) expected[id] = initial;
                    else if (limits[i].Limit == 3)
                    {
                        expected[id] = initial + 1;
                        returned = true;
                    }
                    else if (limits[i].Limit == 7)
                    {
                        expected[id] = initial + 3;
                        returned = true;
                    }
                    else expected[id] = initial + 7;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkMultipleReturnJob();
            MultipleReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk multiple return offset={offset} {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk multiple return staged writes: {comparisons} native comparisons");
    }

    private static void CheckChunkContinue()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkContinue");
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(typeof(ChunkContinueValue));
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkContinueValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkContinueValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i].Number = id % 17 - 8;
            }
            var expected = new int[length];
            for (int i = 0; i < length; i++)
            {
                int value = i % 17 - 8;
                expected[i] = (value & 1) != 0 ? value : value * 2;
            }
            var query = new QueryBuilder().WithAll<ChunkContinueValue>();
            var job = new ChunkContinueJob();
            ContinueImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkContinueValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkContinueValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i].Number != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk continue {id}: {values[i].Number} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk loop continue: {comparisons} native comparisons");
    }

    private static void CheckChunkVaryingSwitch()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkVaryingSwitch");
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(typeof(int));
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = id % 4 - 1;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int value = id % 4 - 1;
                    expected[id] = value == 0 ? 10 : value == 1 ? 20 : 30;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkVaryingSwitchJob();
            VaryingSwitchImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk varying switch {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk varying selector switch: {comparisons} native comparisons");
    }

    private static void CheckChunkDoubleBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkDoubleBeforeReturn");
            var types = new ComponentType[] { typeof(double) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (double*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<double>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999.0;
            }
            var expected = new double[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999.0; continue; }
                    expected[id] = i + 2.5;
                    if (expected[id] == 5.5) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<double>();
            var job = new ChunkDoubleWriteReturnJob();
            DoubleWriteReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (double*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<double>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged double write before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged double write before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkDoubleFieldBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkDoubleFieldBeforeReturn");
            var types = new ComponentType[] { typeof(ChunkDoubleFieldValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkDoubleFieldValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkDoubleFieldValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Value = -999.0;
                    values[i].Other = 0.0;
                }
            }
            var expected = new double[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999.0; continue; }
                    expected[id] = i + 0.5;
                    if (i == 3) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkDoubleFieldValue>();
            var job = new ChunkDoubleFieldReturnJob();
            DoubleFieldReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkDoubleFieldValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkDoubleFieldValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i].Value != expected[id] || values[i].Other != 0.0)
                        throw new InvalidOperationException(
                            $"Chunk staged double field before return {id}: {values[i].Value}/{values[i].Other} != {expected[id]}/0");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged double field before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkFloatDivideBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFloatDivideBeforeReturn");
            var types = new ComponentType[] { typeof(float), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999f;
            }
            var expected = new float[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999f; continue; }
                    expected[id] = (i + 10) / 2f;
                    if (expected[id] == 7.5f) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<float>();
            var job = new ChunkFloatDivideReturnJob();
            FloatDivideReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged float divide before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged float divide before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkFloatRemainderBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFloatRemainderBeforeReturn");
            var types = new ComponentType[] { typeof(float), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999f;
            }
            var expected = new float[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999f; continue; }
                    expected[id] = (i + 10) % 3;
                    if (i == 5) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<float>();
            var job = new ChunkFloatRemainderReturnJob();
            FloatRemainderReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged float remainder before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged float remainder before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkUnsignedRightShiftBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkUnsignedRightShiftBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = -999;
                    limits[i].Limit = id % 3;
                }
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = unchecked((int)((uint)(i - 10) >> (id % 3)));
                    if (i == 5) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkUnsignedRightShiftReturnJob();
            UnsignedRightShiftReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged unsigned right shift before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged unsigned right shift before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkVaryingRightShiftBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkVaryingRightShiftBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = -999;
                    limits[i].Limit = id % 3;
                }
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = (i + 10) >> (id % 3);
                    if (i == 5) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkVaryingRightShiftReturnJob();
            VaryingRightShiftReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged varying right shift before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged varying right shift before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkVaryingLeftShiftBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkVaryingLeftShiftBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = -999;
                    limits[i].Limit = id % 3;
                }
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = (i + 10) << (id % 3);
                    if (i == 5) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkVaryingLeftShiftReturnJob();
            VaryingLeftShiftReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged varying left shift before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged varying left shift before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkShiftBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkShiftBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = (i + 10) >> 1;
                    if (expected[id] == 10) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkShiftReturnJob();
            ShiftReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged shift before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged shift before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkRemainderBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkRemainderBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = (i + 10) % 3;
                    if (expected[id] == 0) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkRemainderReturnJob();
            RemainderReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged remainder before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged remainder before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkIncrementValueBeforeReturn()
    {
        var cases = new (string Name, MethodInfo Immediate, object Job)[]
        {
            ("post", PostIncrementValueImmediate, new ChunkPostIncrementValueReturnJob()),
            ("pre", PreIncrementValueImmediate, new ChunkPreIncrementValueReturnJob())
        };
        foreach (var (name, immediate, job) in cases)
        {
            int comparisons = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
            {
                using var world = new World("ChunkIncrementValueBeforeReturn");
                var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
                for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
                int id = 0;
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                    for (int i = 0; i < chunk.EntityCount; i++, id++)
                        values[i] = -999;
                }
                var expected = new int[length];
                id = 0;
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    bool returned = false;
                    for (int i = 0; i < chunk.EntityCount; i++, id++)
                    {
                        if (returned) { expected[id] = -999; continue; }
                        expected[id] = i + 1;
                        if (i + 1 == 6) returned = true;
                    }
                }
                var query = new QueryBuilder().WithAll<int>();
                immediate.Invoke(null, new object[] { job, query, world });
                id = 0;
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                    for (int i = 0; i < chunk.EntityCount; i++, id++)
                    {
                        if (values[i] != expected[id])
                            throw new InvalidOperationException(
                                $"Chunk staged {name} increment value before return {id}: {values[i]} != {expected[id]}");
                        comparisons++;
                    }
                }
            }
            Console.WriteLine($"[PASS] Chunk staged {name} increment value before early return: {comparisons} native comparisons");
        }
    }

    private static void CheckChunkIncrementBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkIncrementBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = i + 1;
                    if (i + 1 == 6) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkIncrementReturnJob();
            IncrementReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged increment before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged increment before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkCompoundAddBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkCompoundAddBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = i + 15;
                    if (i + 15 == 20) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkCompoundAddReturnJob();
            CompoundAddReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged compound write before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged compound write before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkWriteTwiceReadBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkWriteTwiceReadBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = i + 15;
                    if (i + 15 == 20) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkWriteTwiceReadReturnJob();
            WriteTwiceReadReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged same-column writes before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged same-column writes before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkWriteReadBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkWriteReadBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                    values[i] = -999;
            }
            var expected = new int[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (returned) { expected[id] = -999; continue; }
                    expected[id] = i + 10;
                    if (i + 10 == 15) returned = true;
                }
            }
            var query = new QueryBuilder().WithAll<int>();
            var job = new ChunkWriteReadReturnJob();
            WriteReadReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged read before return {id}: {values[i]} != {expected[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged read before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkWriteBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkWriteBeforeReturn");
            var types = new ComponentType[] { typeof(int), typeof(float), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<int>());
                var extras = (float*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<float>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = -999;
                    extras[i] = -1f;
                    limits[i].Limit = id % 9;
                }
            }
            var expected = new int[length];
            var expectedExtras = new float[length];
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkLimitValue>());
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (!returned)
                    {
                        expected[id] = i + 10;
                        expectedExtras[id] = 1.5f;
                        if (limits[i].Limit == 5) returned = true;
                    }
                    else
                    {
                        expected[id] = -999;
                        expectedExtras[id] = -1f;
                    }
                }
            }
            var query = new QueryBuilder().WithAll<int, float, ChunkLimitValue>();
            var job = new ChunkWriteBeforeReturnJob { Bias = 1.5f };
            WriteBeforeReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<int>());
                var extras = (float*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<float>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (values[i] != expected[id])
                        throw new InvalidOperationException(
                            $"Chunk staged write before return {id}: {values[i]} != {expected[id]}");
                    if (extras[i] != expectedExtras[id])
                        throw new InvalidOperationException(
                            $"Chunk staged float write before return {id}: {extras[i]} != {expectedExtras[id]}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged write before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkStructFieldCopyBeforeReturn()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkStructFieldCopyBeforeReturn");
            var types = new ComponentType[] { typeof(ChunkCopyHolder), typeof(ChunkCopyLimit) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkCopyHolder*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkCopyHolder>());
                var limits = (ChunkCopyLimit*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkCopyLimit>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Left = new ChunkCopyNested { A = -999, B = -999 };
                    values[i].Right = new ChunkCopyNested { A = id * 3 + 1, B = id * 7 - 4 };
                    limits[i].Limit = id % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkCopyHolder, ChunkCopyLimit>();
            var job = new ChunkStructFieldCopyReturnJob();
            StructFieldCopyReturnImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkCopyHolder*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkCopyHolder>());
                var limits = (ChunkCopyLimit*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkCopyLimit>());
                bool returned = false;
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    if (!returned)
                    {
                        if (values[i].Left.A != values[i].Right.A || values[i].Left.B != values[i].Right.B)
                            throw new InvalidOperationException(
                                $"Chunk staged struct field copy {id}: {values[i].Left.A}/{values[i].Left.B} != {values[i].Right.A}/{values[i].Right.B}");
                        if (limits[i].Limit == 5) returned = true;
                    }
                    else if (values[i].Left.A != -999 || values[i].Left.B != -999)
                    {
                        throw new InvalidOperationException(
                            $"Chunk staged struct field copy after return {id}: {values[i].Left.A}/{values[i].Left.B}");
                    }
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk staged struct field copy before early return: {comparisons} native comparisons");
    }

    private static void CheckChunkFloatSign()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFloatSign");
            var types = new ComponentType[] { typeof(ChunkFloatSignValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFloatSignValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkFloatSignValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Value = id % 13 - 6;
                    values[i].Result = -999;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkFloatSignValue>();
            var job = new ChunkFloatSignJob();
            FloatSignImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFloatSignValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkFloatSignValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int expected = Math.Sign(values[i].Value);
                    if (values[i].Result != expected)
                        throw new InvalidOperationException($"Chunk float Sign {id}: {values[i].Result} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk float Sign vectorization: {comparisons} native comparisons");
    }

    private static void CheckChunkIntAbs()
    {
        int comparisons = 0;
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkIntAbs");
            var types = new ComponentType[] { typeof(ChunkIntAbsValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkIntAbsValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkIntAbsValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Value = id % 17 == 0 ? int.MaxValue : (id % 13 - 6) * 12345;
                    values[i].Result = -999;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkIntAbsValue>();
            var job = new ChunkIntAbsJob();
            IntAbsImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkIntAbsValue*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkIntAbsValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int expected = Math.Abs(values[i].Value);
                    if (values[i].Result != expected)
                        throw new InvalidOperationException($"Chunk int Abs {id}: {values[i].Result} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk int Abs vectorization: {comparisons} native comparisons");
    }

    private static void CheckChunkVersionedIndex()
    {
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
        {
            using var world = new World("ChunkVersionedIndex");
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(typeof(ChunkLoopValue));
            var query = new QueryBuilder().WithAll<ChunkLoopValue>();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
            Fill(world);
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var view = (ArchetypeChunk)ViewConstructor.Invoke(new object[] { chunk });
                new ChunkLoopVersionedIndexJob().Execute(view, default);
            }
            var expected = Read(world);
            Fill(world);
            var job = new ChunkLoopVersionedIndexJob();
            RunRaw(ref job, world, query, required);
            var actual = Read(world);
            for (int i = 0; i < length; i++)
                if (actual[i].Id != expected[i].Id || actual[i].Limit != expected[i].Limit
                    || actual[i].Count != expected[i].Count || actual[i].Value != expected[i].Value)
                    throw new InvalidOperationException($"Chunk versioned index N={length}, index={i}.");
        }
    }

    private static void CheckChunkSwitch()
    {
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
        {
            using var world = new World("ChunkSwitch");
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(typeof(ChunkLoopValue));
            var query = new QueryBuilder().WithAll<ChunkLoopValue>();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
            foreach (int mode in new[] { 0, 1 })
            {
                Fill(world);
                foreach (var archetype in world.EntityManager.GetAllArchetypes())
                foreach (var chunk in archetype.GetChunks())
                {
                    var view = (ArchetypeChunk)ViewConstructor.Invoke(new object[] { chunk });
                    new ChunkSwitchJob { Mode = mode }.Execute(view, default);
                }
                var expected = Read(world);
                Fill(world);
                var job = new ChunkSwitchJob { Mode = mode };
                RunRaw(ref job, world, query, required);
                var actual = Read(world);
                for (int i = 0; i < length; i++)
                    if (actual[i].Value != expected[i].Value)
                        throw new InvalidOperationException($"Chunk switch N={length}, mode={mode}, index={i}: {actual[i].Value}/{expected[i].Value}");
            }
        }
    }


    private static void CheckChunkFloatRoundingStaged()
    {
        int comparisons = 0;
        float[] pattern = { 0f, 0.125f, 0.375f, 0.625f, 1.25f, 1.5f, 2.5f, 3.5f,
            -0.125f, -0.375f, 12.25f, -12.5f, 99.75f, -99.125f, 123.5f, -123.5f };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFloatRoundingStaged");
            var types = new ComponentType[] { typeof(ChunkFloatRoundingInput), typeof(float), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkFloatRoundingInput*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkFloatRoundingInput>());
                var outputs = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Value = pattern[id % 16];
                    outputs[i] = -999f;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkFloatRoundingInput, float, ChunkLimitValue>();
            var job = new ChunkFloatRoundingStagedJob();
            FloatRoundingStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    float expected = -999f;
                    if (!returned)
                    {
                        float v = pattern[id % 16];
                        expected = MathF.Round(v, 2) + MathF.Round(v, MidpointRounding.AwayFromZero)
                            + MathF.Round(v, 1, MidpointRounding.ToZero);
                        if (limits[i].Limit == 5) returned = true;
                        else expected += MathF.Floor(v) + MathF.Ceiling(v) + MathF.Truncate(v);
                    }
                    if (BitConverter.SingleToInt32Bits(outputs[i]) != BitConverter.SingleToInt32Bits(expected))
                        throw new InvalidOperationException(
                            $"Chunk float rounding staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk float Round(digits/mode) + Floor/Ceiling/Truncate: {comparisons} native comparisons");
    }

    private static void CheckChunkCharRangeStaged()
    {
        int comparisons = 0;
        char[] pattern = { '\0', '\u0001', 'A', 'Z', '`', 'a', 'm', 'z', '{', '\u00ff', '\u4e2d', '\uffff' };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkCharRangeStaged");
            var types = new ComponentType[] { typeof(char), typeof(int) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var chars = (char*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<char>());
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    chars[i] = pattern[(id + offset) % 12];
                    outputs[i] = -999;
                }
            }
            var query = new QueryBuilder().WithAll<char, int>();
            var job = new ChunkCharRangeStagedJob();
            CharRangeStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    char c = pattern[(id + offset) % 12];
                    int expected = c >= 'a' && c <= 'z' ? 1 : 2;
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk char ordered range offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk char ordered range switch: {comparisons} native comparisons");
    }

    private static void CheckChunkNarrowSignedMathStaged()
    {
        int comparisons = 0;
        sbyte[] patternSbytes = { -128, -30, -1, 0, 1, 30, 127, -100 };
        short[] patternShorts = { -300, -100, -1, 0, 1, 100, 300, 32767 };
        ushort[] patternWords = { 0, 100, 39999, 40000, 40001, 50000, 50001, 65535 };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkNarrowSignedMathStaged");
            var types = new ComponentType[] { typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var sbytes = (sbyte*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<sbyte>());
                var shorts = (short*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<short>());
                var words = (ushort*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ushort>());
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    sbytes[i] = patternSbytes[id % 8];
                    shorts[i] = patternShorts[id % 8];
                    words[i] = patternWords[id % 8];
                    outputs[i] = -999;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<sbyte, short, ushort, int, ChunkLimitValue>();
            var job = new ChunkNarrowSignedMathStagedJob();
            NarrowSignedMathStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        sbyte sv = patternSbytes[id % 8];
                        short sh = patternShorts[id % 8];
                        ushort w = patternWords[id % 8];
                        expected = Math.Sign(sv) + Math.Clamp(sh, (short)-100, (short)100);
                        expected += Math.Sign(sh) * 2 + Math.Clamp(sv, (sbyte)-30, (sbyte)30);
                        if (limits[i].Limit == 5) returned = true;
                        else expected += Math.Min(w, (ushort)50000) - Math.Max(w, (ushort)40000);
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk narrow signed math staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk narrow signed Math.Sign/Clamp/Min/Max: {comparisons} native comparisons");
    }

    private static void CheckChunkUnsignedMathStaged()
    {
        int comparisons = 0;
        uint[] patternValues = { 0u, 10u, 19u, 20u, 21u, 50u, 80u, 100u, 101u, 250u, 2147483650u, 3000000000u };
        byte[] patternBytes = { 0, 7, 8, 9, 49, 50, 51, 127, 128, 200, 254, 255 };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkUnsignedMathStaged");
            var types = new ComponentType[] { typeof(ChunkUnsignedMathInput), typeof(uint), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var inputs = (ChunkUnsignedMathInput*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkUnsignedMathInput>());
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    inputs[i].Value = patternValues[id % 12];
                    inputs[i].Byte = patternBytes[id % 12];
                    outputs[i] = uint.MaxValue;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkUnsignedMathInput, uint, ChunkLimitValue>();
            var job = new ChunkUnsignedMathStagedJob();
            UnsignedMathStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    uint expected = uint.MaxValue;
                    if (!returned)
                    {
                        int pattern = id % 12;
                        uint v = patternValues[pattern];
                        byte b = patternBytes[pattern];
                        uint first = Math.Min(v, 100u) + Math.Max(v, 20u);
                        uint second = v > 100u ? Math.Clamp(v, 50u, 200u)
                            : v > 20u ? Math.Min(v, 80u) : Math.Max(v, 30u);
                        expected = first + second + (uint)Math.Max(b, (byte)50);
                        if (limits[i].Limit == 5) returned = true;
                        else expected += (uint)Math.Min(b, (byte)8);
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk unsigned math staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk unsigned/narrow System.Math Min/Max/Clamp: {comparisons} native comparisons");
    }

    private static void CheckChunkExhaustiveSwitchStaged()
    {
        int comparisons = 0;
        int[] patternValues = { 0, 2, 7, 10, 20, 150, 3, 5, 100, 9 };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkExhaustiveSwitchStaged");
            var types = new ComponentType[] { typeof(bool), typeof(int), typeof(uint), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var flags = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    flags[i] = id % 3 == 0;
                    values[i] = patternValues[id % 10];
                    outputs[i] = uint.MaxValue;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<bool, int, uint, ChunkLimitValue>();
            var job = new ChunkExhaustiveSwitchStagedJob();
            ExhaustiveSwitchStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    uint expected = uint.MaxValue;
                    if (!returned)
                    {
                        int baseValue = id % 3 == 0 ? 5 : 7;
                        if (limits[i].Limit == 5) returned = true;
                        else
                        {
                            baseValue += patternValues[id % 10] * 2 + 1;
                            baseValue += 11 + (id % 3 == 0 ? 17 : 13);
                            baseValue += patternValues[id % 10] > 0 ? 23 : 29;
                            int item = patternValues[id % 10];
                            baseValue += item >= 0 && item <= 10 ? 47 : 43;
                            baseValue += item < 0 ? 53 : item <= 10 ? 59 : 61;
                            baseValue += item >= 0 ? item + 71 : 73;
                            baseValue += id % 3 == 0 ? 1 : 0;
                            baseValue += item >= 0 ? item + item + 81 : 79;
                            baseValue += item >= 0 ? item + item + 83 : 89;
                            baseValue += item >= 0 ? item + 67 : 71;
                            baseValue += id % 3 == 0 ? 3 : 5;
                        }
                        expected = (uint)baseValue;
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk exhaustive switch staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk exhaustive bool/declaration switches without discard: {comparisons} native comparisons");
    }

    private static void CheckChunkMixedMathStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkMixedMathStaged");
            var types = new ComponentType[] { typeof(int), typeof(uint), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id % 10 == 0 ? -10 : id % 10 == 1 ? -5 : id % 10 == 2 ? 0 : id % 10 == 3 ? 3
                        : id % 10 == 4 ? 6 : id % 10 == 5 ? 10 : id % 10 == 6 ? 20 : id % 10 == 7 ? 60
                        : id % 10 == 8 ? 100 : 150;
                    outputs[i] = uint.MaxValue;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<int, uint, ChunkLimitValue>();
            var job = new ChunkMixedMathStagedJob();
            MixedMathStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    uint expected = uint.MaxValue;
                    int pattern = id % 10;
                    if (!returned)
                    {
                        int value = pattern == 0 || pattern == 1 ? 10 : pattern == 2 ? 3 : pattern == 3 ? 5
                            : pattern == 4 ? 6 : pattern == 5 ? 10 : pattern == 6 ? 20 : pattern == 7 ? 60 : 100;
                        if (limits[i].Limit == 5) returned = true;
                        else value += pattern == 0 ? -15 : pattern == 1 ? -10 : pattern == 2 ? -5
                            : pattern == 3 ? -2 : pattern == 7 ? -10 : pattern >= 8 ? -50 : 0;
                        expected = unchecked((uint)value);
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk mixed math staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk mixed EntJoy math broadcast: {comparisons} native comparisons");
    }

    private static void CheckChunkSwitchMathStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkSwitchMathStaged");
            var types = new ComponentType[] { typeof(int), typeof(uint), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id % 7 == 0 ? -10 : id % 7 == 1 ? -5 : id % 7 == 2 ? 0 : id % 7 == 3 ? 3
                        : id % 7 == 4 ? 6 : id % 7 == 5 ? 20 : 100;
                    outputs[i] = uint.MaxValue;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<int, uint, ChunkLimitValue>();
            var job = new ChunkSwitchMathStagedJob();
            SwitchMathStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int pattern = id % 7;
                    uint expected;
                    if (!returned)
                    {
                        int value = pattern == 0 ? 17 : pattern == 1 ? 12 : pattern == 2 ? 4 : pattern == 3 ? 5
                            : pattern == 4 ? 8 : pattern == 5 ? 15 : 95;
                        if (limits[i].Limit == 5) returned = true;
                        else value += pattern == 0 ? 20 : pattern == 1 ? 10 : pattern == 2 ? 1 : 0;
                        expected = (uint)value;
                    }
                    else
                    {
                        expected = uint.MaxValue;
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk switch math staged offset={offset} length={length} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk EntJoy pure math switch arms: {comparisons} native comparisons");
    }

    private static void CheckChunkSwitchSelectorStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkSwitchSelectorStaged");
            var types = new ComponentType[] { typeof(ChunkSwitchSelectorMode), typeof(byte), typeof(bool), typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var modes = (byte*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkSwitchSelectorMode>());
                var bytes = (byte*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<byte>());
                var bools = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    modes[i] = (byte)(id % 5 == 0 ? 0 : id % 5 == 1 ? 1 : id % 5 == 2 ? 2 : id % 5 == 3 ? 255 : 3);
                    bytes[i] = id % 6 == 0 ? (byte)0 : id % 6 == 1 ? (byte)150 : id % 6 == 2 ? (byte)50
                        : id % 6 == 3 ? (byte)200 : id % 6 == 4 ? (byte)101 : (byte)250;
                    bools[i] = id % 3 == 0;
                    outputs[i] = -999;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkSwitchSelectorMode, byte, bool, int, ChunkLimitValue>();
            var job = new ChunkSwitchSelectorStagedJob();
            SwitchSelectorStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var outputs = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        byte mode = (byte)(id % 5 == 0 ? 0 : id % 5 == 1 ? 1 : id % 5 == 2 ? 2 : id % 5 == 3 ? 255 : 3);
                        byte b = id % 6 == 0 ? (byte)0 : id % 6 == 1 ? (byte)150 : id % 6 == 2 ? (byte)50
                            : id % 6 == 3 ? (byte)200 : id % 6 == 4 ? (byte)101 : (byte)250;
                        int modeValue = mode == 0 ? 10 : mode == 1 || mode == 2 ? 20 : mode == 255 ? 30 : 40;
                        int byteValue = b == 0 ? 1 : b > 100 && b <= 200 ? 2 : 3;
                        expected = modeValue + byteValue;
                        if (limits[i].Limit == 5) returned = true;
                        else expected += id % 3 == 0 ? 5 : 7;
                    }
                    if (outputs[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk switch selector staged offset={offset} {id}: {outputs[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk switch selectors: {comparisons} native comparisons");
    }

    private static void CheckChunkSwitchPatternStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkSwitchPatternStaged");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id % 11 == 0 ? -10 : id % 11 == 1 ? -6 : id % 11 == 2 ? -5 : id % 11 == 3 ? -1
                        : id % 11 == 4 ? 0 : id % 11 == 5 ? 1 : id % 11 == 6 ? 5 : id % 11 == 7 ? 6
                        : id % 11 == 8 ? 100 : id % 11 == 9 ? 101 : 20;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkSwitchPatternStagedJob();
            SwitchPatternStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int v = id % 11 == 0 ? -10 : id % 11 == 1 ? -6 : id % 11 == 2 ? -5 : id % 11 == 3 ? -1
                        : id % 11 == 4 ? 0 : id % 11 == 5 ? 1 : id % 11 == 6 ? 5 : id % 11 == 7 ? 6
                        : id % 11 == 8 ? 100 : id % 11 == 9 ? 101 : 20;
                    int expected = v;
                    if (!returned)
                    {
                        expected = v > 5 ? v * 2 : v < -5 ? v - 1 : v == 0 ? 100 : 0;
                        if (limits[i].Limit == 5) returned = true;
                        else expected += v > 100 ? 1 : 0;
                    }
                    if (values[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk switch pattern staged offset={offset} {id}: {values[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk switch expression declaration patterns: {comparisons} native comparisons");
    }

    private static void CheckChunkFieldIncrementAsValueStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkFieldIncrementAsValueStaged");
            var types = new ComponentType[]
            {
                typeof(ChunkIncrementAsValueFields), typeof(ChunkIncrementResult), typeof(ChunkLimitValue)
            };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkIncrementAsValueFields*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkIncrementAsValueFields>());
                var results = (ChunkIncrementResult*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkIncrementResult>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Count = id % 7 == 0 ? -3 : id % 7 == 1 ? 4 : id % 7 == 2 ? 5 : id % 7 == 3 ? 6
                        : id % 7 == 4 ? 0 : id % 7 == 5 ? -1 : 100;
                    values[i].Flags = unchecked((ushort)(65000 + id * 300));
                    results[i].Old = -999;
                    results[i].Prefix = -999;
                    results[i].Combined = -999;
                    results[i].FlagOutput = 999999u;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkIncrementAsValueFields>();
            var job = new ChunkFieldIncrementAsValueStagedJob();
            FieldIncrementAsValueStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkIncrementAsValueFields*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkIncrementAsValueFields>());
                var results = (ChunkIncrementResult*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkIncrementResult>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int initialCount = id % 7 == 0 ? -3 : id % 7 == 1 ? 4 : id % 7 == 2 ? 5 : id % 7 == 3 ? 6
                        : id % 7 == 4 ? 0 : id % 7 == 5 ? -1 : 100;
                    ushort initialFlags = unchecked((ushort)(65000 + id * 300));
                    int expectedCount = initialCount;
                    ushort expectedFlags = initialFlags;
                    int expectedOld = -999, expectedPrefix = -999, expectedCombined = -999;
                    uint expectedFlagOutput = 999999u;
                    if (!returned)
                    {
                        expectedOld = initialCount;
                        expectedCount = unchecked(initialCount + 1);
                        if (limits[i].Limit == 5) returned = true;
                        else
                        {
                            expectedCount = unchecked(expectedCount + 1);
                            expectedPrefix = expectedCount;
                            expectedFlagOutput = initialFlags;
                            expectedFlags = unchecked((ushort)(initialFlags + 1));
                            expectedCombined = expectedCount + expectedFlags;
                        }
                    }
                    if (values[i].Count != expectedCount || values[i].Flags != expectedFlags
                        || results[i].Old != expectedOld || results[i].Prefix != expectedPrefix
                        || results[i].Combined != expectedCombined || results[i].FlagOutput != expectedFlagOutput)
                        throw new InvalidOperationException(
                            $"Chunk field increment as value offset={offset} {id}: ({values[i].Count},{values[i].Flags}) result=({results[i].Old},{results[i].Prefix},{results[i].Combined},{results[i].FlagOutput})");
                    comparisons += 6;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk field increment as value staged writes: {comparisons} native comparisons");
    }

    private static void CheckChunkTypedSwitchExpressionStaged()
    {
        int comparisons = 0;
        int[] values = { -5, -1, 0, 1, 5, 6, 100, 300, 150, 50, 10 };
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkTypedSwitchExpressionStaged");
            var types = new ComponentType[]
            {
                typeof(int), typeof(float), typeof(double), typeof(uint), typeof(bool), typeof(ChunkLimitValue)
            };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var ints = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var floats = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                var doubles = (double*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<double>());
                var uints = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var flags = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    ints[i] = values[id % values.Length];
                    floats[i] = -321f;
                    doubles[i] = -654.0;
                    uints[i] = 987654u;
                    flags[i] = id % 2 == 0;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<int, float, double, uint, bool, ChunkLimitValue>();
            var job = new ChunkTypedSwitchExpressionStagedJob();
            TypedSwitchStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var ints = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var floats = (float*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<float>());
                var doubles = (double*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<double>());
                var uints = (uint*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<uint>());
                var flags = (bool*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<bool>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    float expectedFloat = -321f;
                    double expectedDouble = -654.0;
                    uint expectedUint = 987654u;
                    bool expectedFlag = id % 2 == 0;
                    if (!returned)
                    {
                        int v = values[id % values.Length];
                        uint uv = unchecked((uint)v);
                        expectedFloat = v < 0 ? Math.Max(v, -10) + 0.5f : v == 0 ? 1.25f : v <= 5 ? 2.5f : 3.75f;
                        expectedDouble = v < 0 ? -v * 0.25 : v == 0 ? 0.5 : v + 0.125;
                        expectedUint = uv == 0u ? 1u : uv > 100u ? unchecked(uv - 100u) : 7u;
                        expectedFlag = v < 0 ? true : v == 0 ? false : v > 5 ? true : false;
                        if (limits[i].Limit == 5) returned = true;
                    }
                    if (Math.Abs(floats[i] - expectedFloat) > 1e-6f
                        || Math.Abs(doubles[i] - expectedDouble) > 1e-12
                        || uints[i] != expectedUint || flags[i] != expectedFlag)
                        throw new InvalidOperationException(
                            $"Chunk typed switch expression staged offset={offset} {id}: float={floats[i]} double={doubles[i]} uint={uints[i]} bool={flags[i]}");
                    comparisons += 4;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk typed switch expressions and pure math: {comparisons} native comparisons");
    }

    private static void CheckChunkDoubleFieldModStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkDoubleFieldModStaged");
            var types = new ComponentType[] { typeof(ChunkDoubleModValue), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkDoubleModValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkDoubleModValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i].Value = id % 7 == 0 ? -5.5 : id % 7 == 1 ? -2.25 : id % 7 == 2 ? 0.0 : id % 7 == 3 ? 0.5
                        : id % 7 == 4 ? 2.25 : id % 7 == 5 ? 5.75 : 10.0;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkDoubleModValue, ChunkLimitValue>();
            var job = new ChunkDoubleFieldModStagedJob();
            DoubleFieldModStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (ChunkDoubleModValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkDoubleModValue>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    double initial = id % 7 == 0 ? -5.5 : id % 7 == 1 ? -2.25 : id % 7 == 2 ? 0.0 : id % 7 == 3 ? 0.5
                        : id % 7 == 4 ? 2.25 : id % 7 == 5 ? 5.75 : 10.0;
                    double expected = initial;
                    if (!returned)
                    {
                        expected = initial % 2.25;
                        if (limits[i].Limit == 5) returned = true;
                    }
                    if (Math.Abs(values[i].Value - expected) > 1e-12)
                        throw new InvalidOperationException(
                            $"Chunk double field mod staged offset={offset} {id}: {values[i].Value} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk double field modulo staged writes: {comparisons} native comparisons");
    }

    private static void CheckChunkSwitchExpressionStaged()
    {
        int comparisons = 0;
        foreach (int offset in new[] { 0, 1 })
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129, 257 })
        {
            using var world = new World("ChunkSwitchExpressionStaged");
            var types = new ComponentType[] { typeof(int), typeof(ChunkLimitValue) };
            for (int i = 0; i < length; i++) world.EntityManager.NewEntity(types);
            int id = 0;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    values[i] = id % 9 == 0 ? -5 : id % 9 == 1 ? -1 : id % 9 == 2 ? 0 : id % 9 == 3 ? 1
                        : id % 9 == 4 ? 2 : id % 9 == 5 ? 5 : id % 9 == 6 ? 6 : id % 9 == 7 ? 100 : -20;
                    limits[i].Limit = (id + offset) % 9;
                }
            }
            var query = new QueryBuilder().WithAll<int, ChunkLimitValue>();
            var job = new ChunkSwitchExpressionStagedJob();
            SwitchExpressionStagedImmediate.Invoke(null, new object[] { job, query, world });
            id = 0;
            bool returned = false;
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var values = (int*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<int>());
                var limits = (ChunkLimitValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLimitValue>());
                for (int i = 0; i < chunk.EntityCount; i++, id++)
                {
                    int initial = id % 9 == 0 ? -5 : id % 9 == 1 ? -1 : id % 9 == 2 ? 0 : id % 9 == 3 ? 1
                        : id % 9 == 4 ? 2 : id % 9 == 5 ? 5 : id % 9 == 6 ? 6 : id % 9 == 7 ? 100 : -20;
                    int expected = initial;
                    if (!returned)
                    {
                        int mapped = initial < 0 ? -1 : initial == 0 ? 0 : initial > 0 && initial <= 5 ? 1 : 2;
                        if (limits[i].Limit == 5)
                        {
                            expected = mapped;
                            returned = true;
                        }
                        else expected = mapped + ((mapped == 1 || mapped == 2) ? 7 : 3);
                    }
                    if (values[i] != expected)
                        throw new InvalidOperationException(
                            $"Chunk switch expression staged offset={offset} {id}: {values[i]} != {expected}");
                    comparisons++;
                }
            }
        }
        Console.WriteLine($"[PASS] Chunk switch expression staged semantics: {comparisons} native comparisons");
    }

    private static void CheckChunkRange()
    {
        foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
        {
            using var world = new World("ChunkRange");
            for (int i = 0; i < length; i++)
                world.EntityManager.NewEntity(typeof(ChunkRangeSource), typeof(ChunkRangeTarget));
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var source = (ChunkRangeSource*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkRangeSource>());
                var target = (ChunkRangeTarget*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkRangeTarget>());
                for (int i = 0; i < chunk.EntityCount; i++)
                {
                    source[i].Value = i * 3 + 7;
                    target[i].Value = -1;
                }
            }
            var query = new QueryBuilder().WithAll<ChunkRangeSource>().WithAll<ChunkRangeTarget>();
            int[] required =
            {
                ComponentTypeManager.GetComponentType(typeof(ChunkRangeSource)).Id,
                ComponentTypeManager.GetComponentType(typeof(ChunkRangeTarget)).Id
            };
            var job = new ChunkRangeJob();
            RunRaw(ref job, world, query, required);
            foreach (var archetype in world.EntityManager.GetAllArchetypes())
            foreach (var chunk in archetype.GetChunks())
            {
                var source = (ChunkRangeSource*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkRangeSource>());
                var target = (ChunkRangeTarget*)chunk.GetComponentArrayPointer(
                    archetype.GetComponentTypeIndex<ChunkRangeTarget>());
                for (int i = 0; i < chunk.EntityCount; i++)
                {
                    int expected = i == 0 || i == length - 1
                        ? -1
                        : source[i - 1].Value + source[i + 1].Value;
                    if (target[i].Value != expected)
                        throw new InvalidOperationException(
                            $"Chunk range N={length}, index={i}: {target[i].Value}/{expected}.");
                }
            }
        }
    }

    private static void CheckColumnChangeMark()
    {
        using var world = new World("ChunkBatchColumnChangeMark");
        var manager = world.EntityManager;
        for (int i = 0; i < 65; i++) manager.NewEntity(typeof(ChunkLoopValue));
        Fill(world);
        var query = new QueryBuilder().WithAll<ChunkLoopValue>();
        var changed = world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<ChunkLoopValue>().WithChanged<ChunkLoopValue>());
        var job = new ChunkPostIncrementJob();
        manager.ClearAllChangedBitMasks();
        NativeTranspiler.Bindings.NativeExports.RunImmediate_ChunkPostIncrementJob_0966D74EDC69B557(ref job, query, world);
        CheckBatchResult(1);
        manager.ClearAllChangedBitMasks();
        NativeTranspiler.Bindings.NativeExports.Schedule_ChunkPostIncrementJob_0966D74EDC69B557(ref job, query, default, world).Complete();
        CheckBatchResult(2);
        void CheckBatchResult(int expected)
        {
            foreach (var value in Read(world))
                if (value.Count != expected)
                    throw new InvalidOperationException($"Batch index {value.Id} incremented to {value.Count}, expected {expected}.");
            int count = changed.CalculateEntityCount();
            if (count != 65)
                throw new InvalidOperationException($"Batch increment to {expected} marked {count} of 65 entities.");
        }
    }

    private static void CheckScalarRangeReturn()
    {
        using var world = new World("ScalarChunkRangeReturn");
        var manager = world.EntityManager;
        manager.NewEntity(typeof(ChunkLoopValue));
        manager.NewEntity(typeof(ChunkLoopValue), typeof(ChunkLoopTag));
        manager.ClearAllChangedBitMasks();
        var query = new QueryBuilder().WithAll<ChunkLoopValue>();
        using var steps = new NativeArray<int>(new[] { -10, 1 }, Allocator.Persistent);
        var job = new ScalarChunkReturnJob { Steps = steps };
        int[] required = { ComponentTypeManager.GetComponentType(typeof(ChunkLoopValue)).Id };
        NativeTranspiler.Bindings.NativeExports.Schedule_ScalarChunkReturnJob_7AB82DE3F9EEF2A2(ref job, query, default, world).Complete();
        Check(1);
        manager.ClearAllChangedBitMasks();
        ChunkJobScheduler.RunChunkRangeImmediate(ref job, manager, query,
            GeneratedExports.ChunkRangeAdapter<ScalarChunkReturnJob>(), required, world);
        Check(2);
        manager.ClearAllChangedBitMasks();
        RunRaw(ref job, world, query, required);
        Check(3);

        void Check(int expected)
        {
            if (Read(world).Count(value => value.Count == expected) != 2)
                throw new InvalidOperationException($"Scalar chunk return or field bindings failed on invocation {expected}.");
            var changed = world.GetOrCreateEntityQuery(new QueryBuilder().WithChanged<ChunkLoopValue>());
            if (changed.CalculateEntityCount() != 2)
                throw new InvalidOperationException("Scalar adapter did not mark the columns written in both chunks.");
        }
    }

    private static void RunRaw<T>(ref T job, World world, QueryBuilder query, int[] required) where T : struct, IJobChunk
    {
        var handle = ChunkJobScheduler.ScheduleChunkRangeRaw(ref job, world.EntityManager, query,
            GeneratedExports.ChunkRangeAdapter<T>(), required, world: world);
        NativeJobScheduler.Complete(ref handle);
    }

    private static void Fill(World world)
    {
        int id = 0;
        foreach (var archetype in world.EntityManager.GetAllArchetypes())
        foreach (var chunk in archetype.GetChunks())
        {
            var values = (ChunkLoopValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLoopValue>());
            for (int i = 0; i < chunk.EntityCount; i++, id++)
                values[i] = new ChunkLoopValue { Id = id, Limit = id % 9, Value = id % 13 * 0.25f };
        }
    }


    private static ChunkLoopValue[] Read(World world)
    {
        var result = new List<ChunkLoopValue>();
        foreach (var archetype in world.EntityManager.GetAllArchetypes())
        foreach (var chunk in archetype.GetChunks())
        {
            var values = (ChunkLoopValue*)chunk.GetComponentArrayPointer(archetype.GetComponentTypeIndex<ChunkLoopValue>());
            for (int i = 0; i < chunk.EntityCount; i++) result.Add(values[i]);
        }
        return result.ToArray();
    }
}
