using System.Runtime.InteropServices;
using System;
using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineMaskedScatterJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;
    public int Limit;

    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        for (int i = 0; i < 8; i++)
        {
            if (i < start || i >= end) continue;
            int value = Values[i];
            if (value > 0) Output[index * 8 + i] = value * 2;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGuardedScatterJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output, Final;
    public int Limit;

    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        int found = 0;
        int baseIndex = index * 4;
        for (int i = 0; i < 8; i++)
        {
            if (i < start || i >= end) continue;
            int value = Values[i];
            if (value > 0)
            {
                Output[baseIndex + found] = value;
                found++;
                if (found == 4) return;
            }
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineReturnFlowJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output, Final;
    public int Limit;

    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        int found = 0;
        int baseIndex = index * 4;
        for (int i = start; i < end; i++)
        {
            int value = Values[i];
            for (int k = 0; k < 3; k++)
            {
                if (value == k + 2) return;
            }
            for (int k = 0; k < 4; k++)
            {
                if (value == k - 5)
                {
                    Output[baseIndex] = value;
                    return;
                }
            }
            if (value > 0)
            {
                found++;
                int payload = found == 4 ? value : value * 2;
                if (found == 1) Output[baseIndex] = payload;
                else if (found == 2) Output[baseIndex + 1] = payload;
                else if (found == 3) Output[baseIndex + 2] = payload;
                else Output[baseIndex + 3] = payload;
                if (found == 4) return;
            }
            else if (value < -3)
            {
                return;
            }
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineUniformBranchReturnJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public int Mode;

    public void Execute(int index)
    {
        if (Mode > 0)
        {
            Output[index * 3] = 123;
            return;
        }
        else
        {
            Output[index * 3 + 1] = 456;
        }
        Output[index * 3 + 2] = 789;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineNestedMaskedReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Counts, Output, Final;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int count = Counts[index];
        int total = 0;
        int baseIndex = index * 16;
        for (int i = 0; i < limit; i++)
        {
            for (int k = 0; k < count; k++)
            {
                Output[baseIndex + total] = total * 10 + i;
                total++;
                if (total == 5) return;
            }
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGenericLoopControlJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int sum = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < 8; i++)
        {
            if (i >= limit) break;
            int slot = i;
            sum += i;
            Output[baseIndex + slot] = sum;
            if ((i & 1) == 0)
            {
                if (sum > 6)
                {
                    Output[baseIndex + 6] = sum * 2;
                    break;
                }
                sum += 10;
                continue;
            }
            if (sum > 12) break;
        }
        Output[baseIndex + 7] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineReadBeforePromotionJob : IJobParallelFor
{
    public NativeArray<int> Starts, Output, Final;

    public void Execute(int index)
    {
        int sum = 0;
        int limit = Starts[index];
        int total = 0;
        int baseIndex = index * 6;
        for (int i = 0; i < 6; i++)
        {
            if (i >= limit) break;
            Output[baseIndex + total] = sum;
            total++;
            sum += i;
        }
        Final[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralFallbackReturnJob : IJobParallelFor
{
    public NativeArray<int> Starts, Output, Final;

    public void Execute(int index)
    {
        int sum = 0;
        int limit = Starts[index];
        int total = 0;
        int baseIndex = index * 6;
        for (int i = 0; i < 6; i++)
        {
            if (i >= limit) break;
            Output[baseIndex + total] = sum;
            total++;
            sum += i;
            if (sum > 4) return;
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralNestedReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Counts, Output, Final;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int count = Counts[index];
        int total = 0;
        int baseIndex = index * 16;
        for (int i = 0; i < limit; i++)
        {
            for (int k = 0; k < count; k++)
            {
                Output[baseIndex + total] = total;
                total++;
                if (total == 5) return;
            }
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralUniformOuterReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output, Final;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int baseIndex = index * 16;
        for (int i = 0; i < 3; i++)
        {
            for (int k = 0; k < limit; k++)
            {
                Output[baseIndex + total] = total;
                total++;
                if (total == 5) return;
            }
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralWhileReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output, Final;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int k = 0;
        int baseIndex = index * 16;
        while (k < limit)
        {
            Output[baseIndex + total] = total;
            total++;
            k++;
            if (total == 5) return;
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralDoReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output, Final;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int k = 0;
        int baseIndex = index * 16;
        do
        {
            Output[baseIndex + total] = total;
            total++;
            k++;
            if (total == 5) return;
        } while (k < limit);
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGeneralUniformDirectReturnJob : IJobParallelFor
{
    public NativeArray<int> StopAt, Output, Final;

    public void Execute(int index)
    {
        int total = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < 4; i++)
        {
            Output[baseIndex + total] = total + 100 + i;
            total++;
            if (StopAt[index] == i) return;
        }
        Final[index] = -777;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGuardedSideEffectJob : IJobParallelFor
{
    public NativeArray<int> Limits, Input, Output;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int count = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < 8; i++)
        {
            if (i >= limit) break;
            int value = Input[i];
            if ((value & 1) == 0)
            {
                Output[baseIndex + i] = value;
                total += value;
                count++;
            }
            else
            {
                Output[baseIndex + i] = -value;
                total -= value;
                count += 2;
            }
        }
        Output[baseIndex + 7] = total + count;
    }
}

public struct GeneralCountedValue
{
    public int Count;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdGeneralFieldIncrementReturnJob : IJobParallelFor
{
    public NativeArray<GeneralCountedValue> Items;

    public void Execute(int index)
    {
        var value = Items[index];
        for (int k = 0; k < 3; k++)
        {
            if (value.Count == index) return;
            value.Count++;
        }
        Items[index] = value;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineGuardedNestedSingleArmJob : IJobParallelFor
{
    public NativeArray<int> Limits, Input, Output;

    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int count = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < 8; i++)
        {
            if (i >= limit) break;
            int value = Input[i];
            if ((value & 2) == 0)
            {
                if (value > 0)
                {
                    Output[baseIndex + i] = value;
                    total += value;
                    count++;
                }
            }
        }
        Output[baseIndex + 7] = total + count;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineReturnThenStoreJob : IJobParallelFor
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineReturnThenContiguousStoreJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output;
    public void Execute(int index)
    {
        if (Limits[index] < 0) return;
        Output[index] = Limits[index] + 1;
        int k = 0;
        while (k < 2) k++;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1: result = value + 3; break;
            case 2: result = -value; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingMixedDefaultSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1:
            default: result = value + 7; break;
            case 2: result = -value; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingRelationalPatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case < 2: result = value + 7; break;
            case >= 2: result = -value; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingCompositePatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 7)
        {
            case >= 0 and < 2: result = value + 7; break;
            case >= 2 and < 6: result = value * 2; break;
            case not 6: result = value - 3; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingWhenGuardSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case >= 2 when value > 0: result = value + 10; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingConstantSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

public enum FixtureSwitchKind { Zero = 0, One = 1, Two = 2 }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingEnumSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        FixtureSwitchKind value = (FixtureSwitchKind)Input[index];
        int result;
        switch (value)
        {
            case FixtureSwitchKind.Zero: result = 11; break;
            case FixtureSwitchKind.One: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingBoolSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value > 0)
        {
            case true: result = 11; break;
            case false: result = 22; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingByteSwitchJob : IJobParallelFor
{
    public NativeArray<byte> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int result;
        switch (Input[index])
        {
            case 0: result = 11; break;
            case 1: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUniformPatternSwitchJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case < 2: result = Input[i] + 1; break;
                case >= 2 and < 6: result = Input[i] * 2; break;
                default: result = Input[i] - 3; break;
            }
            Output[i] = result;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUniformSelectorVaryingGuardSwitchJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case < 2 when Input[i] > 0: result = Input[i] + 1; break;
                case < 2: result = Input[i] - 1; break;
                default: result = Input[i] * 2; break;
            }
            Output[i] = result;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdTypePatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public int Mode;
    public void Execute(int index)
    {
        int uniformResult;
        switch (Mode)
        {
            case int and < 2: uniformResult = 11; break;
            default: uniformResult = 22; break;
        }
        int varyingResult;
        switch (Input[index])
        {
            case int and < 0: varyingResult = 33; break;
            case int and >= 0: varyingResult = 44; break;
            default: varyingResult = 55; break;
        }
        Output[index] = uniformResult + varyingResult;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUniformDeclarationPatternSwitchJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case int x when x > 2: result = Input[i] + x; break;
                case int y when y <= 2: result = Input[i] - y; break;
                default: result = 7; break;
            }
            Output[i] = result;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUniformCompositeDeclarationPatternSwitchJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case int x and int y and > 2: result = Input[i] + x + y; break;
                case int x and int y and <= 2: result = Input[i] - x - y; break;
                default: result = 7; break;
            }
            Output[i] = result;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingDeclarationPatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        int result;
        switch (Input[index] & 3)
        {
            case int x and int y when y > 1: result = Input[index] + x + y; break;
            case int x and int y when y <= 1: result = Input[index] - x - y; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdConditionalSwitchBreakJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count, Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            switch (Mode)
            {
                case int m when m == 0:
                    if (Input[i] > 0) break;
                    Output[i] = 11;
                    break;
                case int n when n == 1:
                    Output[i] = 22;
                    break;
                default:
                    Output[i] = 33;
                    break;
            }
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdVaryingConditionalSwitchBreakJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        switch (Input[index] & 1)
        {
            case 0:
                if (Input[index] > 0) break;
                Output[index] = 11;
                break;
            case 1:
                Output[index] = 22;
                break;
            default:
                Output[index] = 33;
                break;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobEarlyReturnStagedJob : IJob
{
    public NativeArray<int> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUintSelectorSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        uint value = (uint)Input[index];
        switch (value)
        {
            case 0u: Output[index] = 10; break;
            case 1u: Output[index] = 20; break;
            case > 100u: Output[index] = 30; break;
            default: Output[index] = 40; break;
        }
    }
}

public enum FixtureUnsignedSwitchKind : uint
{
    Zero = 0u,
    One = 1u,
    High = 0x80000000u
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdUintEnumSelectorSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index)
    {
        FixtureUnsignedSwitchKind value = (FixtureUnsignedSwitchKind)(uint)Input[index];
        switch (value)
        {
            case FixtureUnsignedSwitchKind.Zero: Output[index] = 10; break;
            case FixtureUnsignedSwitchKind.One: Output[index] = 20; break;
            case FixtureUnsignedSwitchKind.High: Output[index] = 30; break;
            default: Output[index] = 40; break;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobContinueReturnStagedJob : IJob
{
    public NativeArray<int> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSwitchContinueJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count, Mode;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobMultipleReturnStagedJob : IJob
{
    public NativeArray<int> Input, Output;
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
}

public struct GenericCopyValue
{
    public int A;
    public int B;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobStructCopyReturnJob : IJob
{
    public NativeArray<GenericCopyValue> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobUintStagedJob : IJob
{
    public NativeArray<uint> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobNarrowStagedJob : IJob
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
            Sbytes[i] += 3;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobBoolStagedJob : IJob
{
    public NativeArray<bool> Flags, OutFlags;
    public NativeArray<int> Input, Limits;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobUintDivModStagedJob : IJob
{
    public NativeArray<uint> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSwitchExpressionStagedJob : IJob
{
    public NativeArray<int> Input, Output, Limits;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobDoubleModStagedJob : IJob
{
    public NativeArray<double> Input, Output;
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobTypedSwitchExpressionStagedJob : IJob
{
    public NativeArray<int> Values, Limits;
    public NativeArray<float> Floats;
    public NativeArray<double> Doubles;
    public NativeArray<uint> Uints, UintOutputs;
    public NativeArray<bool> Flags;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Floats[i] = Values[i] switch { < 0 => Math.Max(Values[i], -10) + 0.5f, 0 => 1.25f, > 0 and <= 5 => 2.5f, _ => 3.75f };
            Doubles[i] = Values[i] switch { < 0 => -Values[i] * 0.25, 0 => 0.5, _ => Values[i] + 0.125 };
            UintOutputs[i] = Uints[i] switch { 0u => 1u, > 100u => Uints[i] - 100u, _ => 7u };
            Flags[i] = Values[i] switch { < 0 => true, 0 => false, _ when Values[i] > 5 => true, _ => false };
            if (Limits[i] == 5) return;
        }
    }
}

public struct IJobIncrementAsValueFields
{
    public int Count;
    public ushort Flags;
    public double Ratio;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public unsafe struct SimdIJobFieldIncrementAsValueStagedJob : IJob
{
    public NativeArray<IJobIncrementAsValueFields> Values;
    public NativeArray<int> Outputs, Prefix, Combined, Limits;
    public NativeArray<uint> FlagOutputs;
    public NativeArray<double> RatioOutputs;
    public int Count;
    public void Execute()
    {
        IJobIncrementAsValueFields* valuePtr = (IJobIncrementAsValueFields*)Values.GetUnsafePtr();
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = valuePtr[i].Count++;
            if (Limits[i] == 5) return;
            Prefix[i] = ++valuePtr[i].Count;
            FlagOutputs[i] = valuePtr[i].Flags++;
            RatioOutputs[i] = ++valuePtr[i].Ratio;
            Combined[i] = valuePtr[i].Count + valuePtr[i].Flags;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSwitchPatternStagedJob : IJob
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
}

public enum IJobSwitchSelectorMode : byte { Zero = 0, One = 1, Two = 2, High = 255 }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSwitchSelectorStagedJob : IJob
{
    public NativeArray<IJobSwitchSelectorMode> Modes;
    public NativeArray<byte> Bytes;
    public NativeArray<bool> Bools;
    public NativeArray<int> Outputs, BoolOutputs, Limits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            Outputs[i] = Modes[i] switch { IJobSwitchSelectorMode.Zero => 10, IJobSwitchSelectorMode.One or IJobSwitchSelectorMode.Two => 20, IJobSwitchSelectorMode.High => 30, _ => 40 };
            Outputs[i] += Bytes[i] switch { 0 => 1, > 100 and <= 200 => 2, _ => 3 };
            BoolOutputs[i] = Bools[i] switch { true => 5, _ => 7 };
            if (Limits[i] == 5) return;
            Outputs[i] += Modes[i] switch { IJobSwitchSelectorMode.Zero => 1, _ => 2 };
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSwitchMathStagedJob : IJob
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobMixedMathStagedJob : IJob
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobExhaustiveSwitchStagedJob : IJob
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
            Outputs[i] += Values[i] switch { int x and int y and >= 0 => x + y + 81, _ => 79 };
            Outputs[i] += Values[i] switch { int x and int y and >= 0 => x + y + 83, int x and int y and < 0 => 89 };
            Outputs[i] += Values[i] switch { int y and >= 0 when true => y + 67, int y and < 0 when true => 71 };
            Outputs[i] += Flags[i] switch { bool flagValue and true when true => 3, bool flagValue and not true when true => 5 };
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobUnsignedMathStagedJob : IJob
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobNarrowSignedMathStagedJob : IJob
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobFloatRoundingStagedJob : IJob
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
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobCharRangeStagedJob : IJob
{
    public NativeArray<char> Chars;
    public NativeArray<int> Outputs;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Outputs[i] = Chars[i] switch { >= 'a' and <= 'z' => 1, < 'a' or > 'z' => 2 };
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBatchFloatSignJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Sign(Input[index]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBatchGeneralizedMathJob : IJobParallelFor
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
        Outputs[index] += Values[index] switch { int x and int y and >= 0 => x + y + 81, _ => 79 };
        Outputs[index] += Values[index] switch { int x and int y and >= 0 => x + y + 83, int x and int y and < 0 => 89 };
        Outputs[index] += Values[index] switch { int y and >= 0 when true => y + 67, int y and < 0 when true => 71 };
        Outputs[index] += Flags[index] switch { bool flagValue and true when true => 3, bool flagValue and not true when true => 5 };
        Outputs[index] += Chars[index] switch { >= 'a' and <= 'z' => 3, < 'a' or > 'z' => 4 };
        Outputs[index] += (int)(Math.Min(UInts[index], 100u) + Math.Max(UInts[index], 20u));
        Outputs[index] += (int)MathF.Round(Floats[index], 2) + Math.Clamp(Shorts[index], (short)-100, (short)100);
        Outputs[index] += Math.Abs(Values[index]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobIntAbsJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Abs(Input[i]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobSByteAbsJob : IJob
{
    public NativeArray<sbyte> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Abs(Input[i]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBatchShortAbsJob : IJobParallelFor
{
    public NativeArray<short> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Abs(Input[index]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobRuntimeClampJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Min;
    public int Max;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Clamp(Input[i], Min, Max);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBatchRuntimeRoundJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public void Execute(int index)
    {
        Output[index] = MathF.Round(Input[index], Digits);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobCombinedGuardMathJob : IJob
{
    public NativeArray<int> Values;
    public NativeArray<float> Floats;
    public NativeArray<int> Output;
    public int Digits;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Abs(Values[i]) + Math.Sign(Floats[i]) + (int)MathF.Round(Floats[i], Digits);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobRuntimeRoundDigitsModeJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Digits;
    public MidpointRounding Mode;
    public int Count;
    public void Execute()
    {
        int digits = Digits;
        MidpointRounding mode = Mode;
        for (int i = 0; i < Count; i++) Output[i] = MathF.Round(Input[i], digits, mode);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdIJobFloatSignJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Sign(Input[i]);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBatchDoubleSignJob : IJobParallelFor
{
    public NativeArray<double> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Sign(Input[index]);
    }
}

public struct CountedValue
{
    public int Count;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdSimpleStructLocalFieldJob : IJob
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
}

public static unsafe class StraightLineMaskedScatterFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int limit = 8;
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length + limit, Allocator.Persistent);
                using var output = new NativeArray<int>(length * limit, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                int* valuesPtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    startsPtr[i] = i % 3;
                    endsPtr[i] = startsPtr[i] + (i % 4 + 1);
                }
                for (int j = 0; j < length + limit; j++) valuesPtr[j] = (j * 7 + 3) % 19 - 7;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    var job = new SimdStraightLineMaskedScatterJob { Starts = starts, Ends = ends, Values = values, Output = output, Limit = limit };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        for (int j = 0; j < limit; j++)
                        {
                            int expected = -999;
                            if (j >= startsPtr[i] && j < endsPtr[i] && valuesPtr[j] > 0) expected = valuesPtr[j] * 2;
                            if (outputPtr[i * limit + j] != expected)
                                throw new InvalidOperationException($"StraightLine masked scatter {i},{j}: {outputPtr[i * limit + j]} != {expected}");
                            checks++;
                        }
                    }
                }
            }
            int guardChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int limit = 4;
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length + 8, Allocator.Persistent);
                using var output = new NativeArray<int>(length * limit, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                int* valuesPtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    startsPtr[i] = i % 3;
                    endsPtr[i] = startsPtr[i] + (i % 4 + 1);
                }
                for (int j = 0; j < length + 8; j++) valuesPtr[j] = (j * 5 + 3) % 7 - 1;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGuardedScatterJob { Starts = starts, Ends = ends, Values = values, Output = output, Final = final, Limit = limit };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[limit];
                        for (int j = 0; j < limit; j++) expected[j] = -999;
                        int found = 0;
                        bool returned = false;
                        for (int j = startsPtr[i]; j < endsPtr[i]; j++)
                        {
                            if (valuesPtr[j] <= 0) continue;
                            if (found < limit) expected[found] = valuesPtr[j];
                            found++;
                            if (found == limit) { returned = true; break; }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"StraightLine guarded scatter final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int j = 0; j < limit; j++)
                        {
                            int actual = outputPtr[i * limit + j];
                            if (actual != expected[j])
                                throw new InvalidOperationException($"StraightLine guarded scatter {i},{j}: {actual} != {expected[j]}");
                            guardChecks++;
                        }
                    }
                }
            }
            int flowChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int limit = 4;
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length + 8, Allocator.Persistent);
                using var output = new NativeArray<int>(length * limit, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                int* valuesPtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    startsPtr[i] = i % 3;
                    endsPtr[i] = startsPtr[i] + (i % 7 + 1);
                }
                for (int j = 0; j < length + 8; j++) valuesPtr[j] = (j * 11 + 5) % 17 - 6;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineReturnFlowJob { Starts = starts, Ends = ends, Values = values, Output = output, Final = final, Limit = limit };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[limit];
                        for (int j = 0; j < limit; j++) expected[j] = -999;
                        int found = 0;
                        bool returned = false;
                        for (int j = startsPtr[i]; j < endsPtr[i]; j++)
                        {
                            int value = valuesPtr[j];
                            bool nestedReturn = false;
                            for (int k = 0; k < 3; k++)
                            {
                                if (value == k + 2) { nestedReturn = true; break; }
                            }
                            if (nestedReturn) { returned = true; break; }
                            for (int k = 0; k < limit; k++)
                            {
                                if (value == k - 5)
                                {
                                    expected[0] = value;
                                    nestedReturn = true;
                                    break;
                                }
                            }
                            if (nestedReturn) { returned = true; break; }
                            if (value > 0)
                            {
                                found++;
                                expected[found - 1] = found == limit ? value : value * 2;
                                if (found == limit) { returned = true; break; }
                            }
                            else if (value < -3)
                            {
                                returned = true;
                                break;
                            }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"StraightLine return flow final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int j = 0; j < limit; j++)
                        {
                            int actual = outputPtr[i * limit + j];
                            if (actual != expected[j])
                                throw new InvalidOperationException($"StraightLine return flow {i},{j}: {actual} != {expected[j]}");
                            flowChecks++;
                        }
                    }
                }
            }
            int uniformBranchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17 })
            {
                using var output = new NativeArray<int>(length * 3, Allocator.Persistent);
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int mode = 0; mode <= 1; mode++)
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    var job = new SimdStraightLineUniformBranchReturnJob { Output = output, Mode = mode };
                    RunRange(library, ref job, length, 8);
                    for (int i = 0; i < length; i++)
                    {
                        for (int slot = 0; slot < 3; slot++)
                        {
                            int expected = mode > 0
                                ? (slot == 0 ? 123 : -999)
                                : (slot == 1 ? 456 : slot == 2 ? 789 : -999);
                            int actual = outputPtr[i * 3 + slot];
                            if (actual != expected)
                                throw new InvalidOperationException($"StraightLine uniform-branch return {mode},{i},{slot}: {actual} != {expected}");
                            uniformBranchChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine uniform branch with early return: {uniformBranchChecks} native comparisons");
            int nestedMaskedChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 16;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var counts = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* countsPtr = (int*)counts.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    limitsPtr[i] = i % 4 + 2;
                    countsPtr[i] = (i * 3) % 3 + 1;
                }
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineNestedMaskedReturnJob { Limits = limits, Counts = counts, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int total = 0;
                        bool returned = false;
                        for (int outer = 0; outer < limitsPtr[i] && !returned; outer++)
                        {
                            for (int inner = 0; inner < countsPtr[i]; inner++)
                            {
                                expected[total] = total * 10 + outer;
                                total++;
                                if (total == 5) { returned = true; break; }
                            }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"StraightLine nested masked return final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"StraightLine nested masked return {i},{slot}: {actual} != {expected[slot]}");
                            nestedMaskedChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine nested masked-loop return: {nestedMaskedChecks} native comparisons");
            int genericControlChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 8;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = (i * 3) % 6 + 1;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    var job = new SimdStraightLineGenericLoopControlJob { Limits = limits, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int sum = 0;
                        for (int k = 0; k < limitsPtr[i]; k++)
                        {
                            sum += k;
                            expected[k] = sum;
                            if ((k & 1) == 0)
                            {
                                if (sum > 6)
                                {
                                    expected[6] = sum * 2;
                                    break;
                                }
                                sum += 10;
                                continue;
                            }
                            if (sum > 12) break;
                        }
                        expected[7] = sum;
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"StraightLine generic loop control {i},{slot}: {actual} != {expected[slot]}");
                            genericControlChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine nested generic loop control: {genericControlChecks} native comparisons");
            int readBeforePromotionChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * 6, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    startsPtr[i] = i % 5;
                }
                for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                for (int i = 0; i < length; i++) finalPtr[i] = -999;
                var job = new SimdStraightLineReadBeforePromotionJob { Starts = starts, Output = output, Final = final };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int[] expected = new int[6];
                    for (int j = 0; j < 6; j++) expected[j] = -999;
                    int total = 0;
                    for (int k = 0; k < startsPtr[i]; k++)
                    {
                        expected[k] = total;
                        total += k;
                    }
                    if (finalPtr[i] != total)
                        throw new InvalidOperationException($"StraightLine promotion fallback final {i}: {finalPtr[i]} != {total}");
                    for (int slot = 0; slot < 6; slot++)
                    {
                        int actual = outputPtr[i * 6 + slot];
                        if (actual != expected[slot])
                            throw new InvalidOperationException($"StraightLine promotion fallback {i},{slot}: {actual} != {expected[slot]}");
                        readBeforePromotionChecks++;
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine rejects read-before-promotion hazard; general SIMD fallback: {readBeforePromotionChecks} native comparisons");
            int generalReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * 6, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++) startsPtr[i] = i % 5;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralFallbackReturnJob { Starts = starts, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[6];
                        for (int j = 0; j < 6; j++) expected[j] = -999;
                        int sum = 0;
                        bool returned = false;
                        for (int k = 0; k < startsPtr[i]; k++)
                        {
                            expected[k] = sum;
                            sum += k;
                            if (sum > 4) { returned = true; break; }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"StraightLine general return final length={length} chunk={chunk} {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < 6; slot++)
                        {
                            int actual = outputPtr[i * 6 + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException(
                                    $"StraightLine general return fallback length={length} chunk={chunk} {i},{slot}: {actual} != {expected[slot]}; actual=[{outputPtr[i * 6]},{outputPtr[i * 6 + 1]},{outputPtr[i * 6 + 2]},{outputPtr[i * 6 + 3]},{outputPtr[i * 6 + 4]},{outputPtr[i * 6 + 5]}] expected=[{expected[0]},{expected[1]},{expected[2]},{expected[3]},{expected[4]},{expected[5]}]");
                            generalReturnChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD fallback with early return: {generalReturnChecks} native comparisons");
            int generalNestedReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 16;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var counts = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* countsPtr = (int*)counts.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    limitsPtr[i] = i % 4 + 2;
                    countsPtr[i] = (i * 3) % 3 + 1;
                }
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralNestedReturnJob { Limits = limits, Counts = counts, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int total = 0;
                        bool returned = false;
                        for (int outer = 0; outer < limitsPtr[i] && !returned; outer++)
                        {
                            for (int inner = 0; inner < countsPtr[i]; inner++)
                            {
                                expected[total] = total;
                                total++;
                                if (total == 5) { returned = true; break; }
                            }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"General nested return final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"General nested return {i},{slot}: {actual} != {expected[slot]}");
                            generalNestedReturnChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD nested early return: {generalNestedReturnChecks} native comparisons");
            int generalUniformOuterChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 16;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = i % 4 + 2;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralUniformOuterReturnJob { Limits = limits, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int total = 0;
                        bool returned = false;
                        for (int outer = 0; outer < 3 && !returned; outer++)
                        {
                            for (int inner = 0; inner < limitsPtr[i]; inner++)
                            {
                                expected[total] = total;
                                total++;
                                if (total == 5) { returned = true; break; }
                            }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"General uniform-outer return final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"General uniform-outer return {i},{slot}: {actual} != {expected[slot]}");
                            generalUniformOuterChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform-outer early return: {generalUniformOuterChecks} native comparisons");
            int generalWhileChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 16;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = i % 6 + 1;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralWhileReturnJob { Limits = limits, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int total = 0;
                        bool returned = false;
                        while (total < limitsPtr[i])
                        {
                            expected[total] = total;
                            total++;
                            if (total == 5) { returned = true; break; }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"General while return final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"General while return {i},{slot}: {actual} != {expected[slot]}");
                            generalWhileChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD while early return: {generalWhileChecks} native comparisons");
            int generalDoChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 16;
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = i % 6 + 1;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralDoReturnJob { Limits = limits, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        int total = 0;
                        bool returned = false;
                        do
                        {
                            expected[total] = total;
                            total++;
                            if (total == 5) { returned = true; break; }
                        } while (total < limitsPtr[i]);
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"General do return final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"General do return {i},{slot}: {actual} != {expected[slot]}");
                            generalDoChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD do-while early return: {generalDoChecks} native comparisons");
            int generalUniformDirectChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                const int stride = 8;
                using var stops = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length * stride, Allocator.Persistent);
                using var final = new NativeArray<int>(length, Allocator.Persistent);
                int* stopsPtr = (int*)stops.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* finalPtr = (int*)final.GetUnsafePtr();
                int[] stopPattern = { 0, 1, 2, 3, 5, 7 };
                for (int i = 0; i < length; i++) { stopsPtr[i] = stopPattern[i % stopPattern.Length]; finalPtr[i] = -999; }
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    for (int i = 0; i < length; i++) finalPtr[i] = -999;
                    var job = new SimdStraightLineGeneralUniformDirectReturnJob { StopAt = stops, Output = output, Final = final };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[stride];
                        for (int j = 0; j < stride; j++) expected[j] = -999;
                        bool returned = false;
                        for (int k = 0; k < 4; k++)
                        {
                            expected[k] = k + 100 + k;
                            if (stopsPtr[i] == k) { returned = true; break; }
                        }
                        int expectedFinal = returned ? -999 : -777;
                        if (finalPtr[i] != expectedFinal)
                            throw new InvalidOperationException($"General uniform direct final {i}: {finalPtr[i]} != {expectedFinal}");
                        for (int slot = 0; slot < stride; slot++)
                        {
                            int actual = outputPtr[i * stride + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"General uniform direct return {i},{slot}: {actual} != {expected[slot]}");
                            generalUniformDirectChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform-loop direct early return: {generalUniformDirectChecks} native comparisons");
            int guardedSideEffectChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var input = new NativeArray<int>(length + 8, Allocator.Persistent);
                using var output = new NativeArray<int>(length * 8, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = i % 5 + 1;
                for (int j = 0; j < length + 8; j++) inputPtr[j] = (j * 7 + 3) % 13 - 6;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    var job = new SimdStraightLineGuardedSideEffectJob { Limits = limits, Input = input, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[8];
                        for (int j = 0; j < 8; j++) expected[j] = -999;
                        int total = 0;
                        int count = 0;
                        for (int k = 0; k < limitsPtr[i]; k++)
                        {
                            int value = inputPtr[k];
                            if ((value & 1) == 0)
                            {
                                expected[k] = value;
                                total += value;
                                count++;
                            }
                            else
                            {
                                expected[k] = -value;
                                total -= value;
                                count += 2;
                            }
                        }
                        expected[7] = total + count;
                        for (int slot = 0; slot < 8; slot++)
                        {
                            int actual = outputPtr[i * 8 + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"StraightLine guarded side effects {i},{slot}: {actual} != {expected[slot]}");
                            guardedSideEffectChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine multi-statement if/else side effects: {guardedSideEffectChecks} native comparisons");
            int guardedNestedChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var input = new NativeArray<int>(length + 8, Allocator.Persistent);
                using var output = new NativeArray<int>(length * 8, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++) limitsPtr[i] = i % 5 + 1;
                for (int j = 0; j < length + 8; j++) inputPtr[j] = (j * 9 + 4) % 15 - 6;
                foreach (int chunk in new[] { 1, 7, 8, 127 })
                {
                    for (int j = 0; j < output.Length; j++) outputPtr[j] = -999;
                    var job = new SimdStraightLineGuardedNestedSingleArmJob { Limits = limits, Input = input, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int[] expected = new int[8];
                        for (int j = 0; j < 8; j++) expected[j] = -999;
                        int total = 0;
                        int count = 0;
                        for (int k = 0; k < limitsPtr[i]; k++)
                        {
                            int value = inputPtr[k];
                            if ((value & 2) == 0 && value > 0)
                            {
                                expected[k] = value;
                                total += value;
                                count++;
                            }
                        }
                        expected[7] = total + count;
                        for (int slot = 0; slot < 8; slot++)
                        {
                            int actual = outputPtr[i * 8 + slot];
                            if (actual != expected[slot])
                                throw new InvalidOperationException($"StraightLine guarded nested single arm {i},{slot}: {actual} != {expected[slot]}");
                            guardedNestedChecks++;
                        }
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine nested single-arm guard side effects: {guardedNestedChecks} native comparisons");
            int fieldReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int shift in new[] { -3, -2, -1, 0, 1 })
            {
                using var items = new NativeArray<GeneralCountedValue>(length, Allocator.Persistent);
                GeneralCountedValue* itemsPtr = (GeneralCountedValue*)items.GetUnsafePtr();
                for (int i = 0; i < length; i++) itemsPtr[i].Count = i + shift;
                var job = new SimdGeneralFieldIncrementReturnJob { Items = items };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int expected = i + shift;
                    int count = expected;
                    bool returned = false;
                    for (int k = 0; k < 3; k++)
                    {
                        if (count == i) { returned = true; break; }
                        count++;
                    }
                    if (!returned) expected = count;
                    if (itemsPtr[i].Count != expected)
                        throw new InvalidOperationException($"General field increment return {i}, shift {shift}: {itemsPtr[i].Count} != {expected}");
                    fieldReturnChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD field increment matches scalar return and writeback: {fieldReturnChecks} native comparisons");
            int returnMaskChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++) outputPtr[i] = -999;
                var job = new SimdStraightLineReturnThenStoreJob { Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    if (outputPtr[i] != 1)
                        throw new InvalidOperationException($"Return mask store {i}: {outputPtr[i]} != 1");
                    returnMaskChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD return mask guards subsequent stores: {returnMaskChecks} native comparisons");
            int returnContiguousChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* limitsPtr = (int*)limits.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    limitsPtr[i] = i % 4 - 1;
                    outputPtr[i] = -999;
                }
                var job = new SimdStraightLineReturnThenContiguousStoreJob { Limits = limits, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int expected = limitsPtr[i] < 0 ? -999 : limitsPtr[i] + 1;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Return contiguous store {i}: {outputPtr[i]} != {expected}");
                    returnContiguousChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD contiguous store after early return keeps target and mask: {returnContiguousChecks} native comparisons");
            int varyingSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = (value & 3) switch
                    {
                        0 => 11,
                        1 => value + 3,
                        2 => -value,
                        _ => 99
                    };
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Varying switch {i}: {outputPtr[i]} != {expected}");
                    varyingSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with terminal breaks: {varyingSwitchChecks} native comparisons");
            int varyingMixedDefaultSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingMixedDefaultSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = (value & 3) switch
                    {
                        0 => 11,
                        1 => value + 7,
                        2 => -value,
                        _ => value + 7
                    };
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying mixed default switch {i}: {outputPtr[i]} != {expected}");
                    varyingMixedDefaultSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with mixed default/case section: {varyingMixedDefaultSwitchChecks} native comparisons");
            int varyingRelationalPatternSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingRelationalPatternSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int selector = value & 3;
                    int expected = selector < 2 ? value + 7 : selector >= 2 ? -value : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying relational pattern switch {i}: {outputPtr[i]} != {expected}");
                    varyingRelationalPatternSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with relational pattern cases: {varyingRelationalPatternSwitchChecks} native comparisons");
            int varyingCompositePatternSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingCompositePatternSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int selector = value & 7;
                    int expected = selector < 2 ? value + 7
                        : selector < 6 ? value * 2
                        : selector != 6 ? value - 3
                        : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying composite pattern switch {i}: {outputPtr[i]} != {expected}");
                    varyingCompositePatternSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with composite pattern cases: {varyingCompositePatternSwitchChecks} native comparisons");
            int varyingWhenGuardSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingWhenGuardSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = (value & 3) >= 2 && value > 0 ? value + 10 : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying when guard switch {i}: {outputPtr[i]} != {expected}");
                    varyingWhenGuardSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with when guard: {varyingWhenGuardSwitchChecks} native comparisons");
            int varyingConstantSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingConstantSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int selector = inputPtr[i] & 3;
                    int expected = selector == 0 ? 11 : selector == 1 ? 22 : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying constant switch {i}: {outputPtr[i]} != {expected}");
                    varyingConstantSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch with constant-assigned local: {varyingConstantSwitchChecks} native comparisons");
            int varyingEnumSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingEnumSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = value == 0 ? 11 : value == 1 ? 22 : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying enum switch {i}: {outputPtr[i]} != {expected}");
                    varyingEnumSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch on enum selector: {varyingEnumSwitchChecks} native comparisons");
            int varyingBoolSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingBoolSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int expected = inputPtr[i] > 0 ? 11 : 22;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying bool switch {i}: {outputPtr[i]} != {expected}");
                    varyingBoolSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch on bool selector: {varyingBoolSwitchChecks} native comparisons");
            int varyingByteSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<byte>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                byte* inputPtr = (byte*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (byte)((i * 7 + 3) % 19);
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingByteSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = value == 0 ? 11 : value == 1 ? 22 : 99;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying byte switch {i}: {outputPtr[i]} != {expected}");
                    varyingByteSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying switch on byte selector: {varyingByteSwitchChecks} native comparisons");
            var uniformPatternSwitchKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdUniformPatternSwitchJob_Execute");
            int uniformPatternSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2, 3, 4, 5, 6, 7 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdUniformPatternSwitchJob { Input = input, Output = output, Count = length, Mode = mode };
                uniformPatternSwitchKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = mode < 2 ? value + 1 : mode < 6 ? value * 2 : value - 3;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uniform pattern switch mode={mode} {i}: {outputPtr[i]} != {expected}");
                    uniformPatternSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform switch with pattern cases: {uniformPatternSwitchChecks} native comparisons");
            var uniformVaryingGuardKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdUniformSelectorVaryingGuardSwitchJob_Execute");
            int uniformVaryingGuardChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2, 3, 4, 5, 6, 7 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdUniformSelectorVaryingGuardSwitchJob { Input = input, Output = output, Count = length, Mode = mode };
                uniformVaryingGuardKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = mode < 2 ? (value > 0 ? value + 1 : value - 1) : value * 2;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uniform selector varying guard switch mode={mode} {i}: {outputPtr[i]} != {expected}");
                    uniformVaryingGuardChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform selector switch with varying guard: {uniformVaryingGuardChecks} native comparisons");
            int typePatternSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2, 3 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdTypePatternSwitchJob { Input = input, Output = output, Mode = mode };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = (mode < 2 ? 11 : 22) + (value < 0 ? 33 : 44);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Type pattern switch mode={mode} {i}: {outputPtr[i]} != {expected}");
                    typePatternSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD type pattern switch: {typePatternSwitchChecks} native comparisons");
            var uniformDeclarationPatternKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdUniformDeclarationPatternSwitchJob_Execute");
            int uniformDeclarationPatternChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2, 3, 4, 5 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdUniformDeclarationPatternSwitchJob { Input = input, Output = output, Count = length, Mode = mode };
                uniformDeclarationPatternKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = mode > 2 ? value + mode : value - mode;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uniform declaration pattern switch mode={mode} {i}: {outputPtr[i]} != {expected}");
                    uniformDeclarationPatternChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform declaration pattern switch: {uniformDeclarationPatternChecks} native comparisons");
            var uniformCompositeDeclarationPatternKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdUniformCompositeDeclarationPatternSwitchJob_Execute");
            int uniformCompositeDeclarationPatternChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2, 3, 4, 5 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdUniformCompositeDeclarationPatternSwitchJob { Input = input, Output = output, Count = length, Mode = mode };
                uniformCompositeDeclarationPatternKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = mode > 2 ? value + mode + mode : value - mode - mode;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uniform composite declaration pattern switch mode={mode} {i}: {outputPtr[i]} != {expected}");
                    uniformCompositeDeclarationPatternChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uniform composite declaration pattern switch: {uniformCompositeDeclarationPatternChecks} native comparisons");
            int varyingDeclarationPatternChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingDeclarationPatternSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int selector = value & 3;
                    int expected = selector > 1 ? value + selector + selector : value - selector - selector;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying declaration pattern switch {i}: {outputPtr[i]} != {expected}");
                    varyingDeclarationPatternChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying declaration pattern switch: {varyingDeclarationPatternChecks} native comparisons");
            var conditionalSwitchBreakKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdConditionalSwitchBreakJob_Execute");
            int conditionalSwitchBreakChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            foreach (int mode in new[] { 0, 1, 2 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdConditionalSwitchBreakJob { Input = input, Output = output, Count = length, Mode = mode };
                conditionalSwitchBreakKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = mode == 0 ? (inputPtr[i] > 0 ? -999 : 11) : mode == 1 ? 22 : 33;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Conditional switch break mode={mode} {i}: {outputPtr[i]} != {expected}");
                    conditionalSwitchBreakChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD conditional switch break: {conditionalSwitchBreakChecks} native comparisons");
            int varyingConditionalSwitchBreakChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdVaryingConditionalSwitchBreakJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int value = inputPtr[i];
                    int expected = (value & 1) == 0 ? (value > 0 ? -999 : 11) : 22;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Varying conditional switch break {i}: {outputPtr[i]} != {expected}");
                    varyingConditionalSwitchBreakChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD varying conditional switch break: {varyingConditionalSwitchBreakChecks} native comparisons");
            var ijobEarlyReturnKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobEarlyReturnStagedJob_Execute");
            int ijobEarlyReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobEarlyReturnStagedJob { Input = input, Output = output, Count = length };
                ijobEarlyReturnKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected;
                    if (returned) expected = -999;
                    else
                    {
                        expected = inputPtr[i] + 1;
                        if (expected > 5) returned = true;
                        else expected += 2;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob staged writes before early return {i}: {outputPtr[i]} != {expected}");
                    ijobEarlyReturnChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob staged writes before early return: {ijobEarlyReturnChecks} native comparisons");
            int uintSelectorSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int v = i % 5 == 0 ? -7 : i % 5 == 1 ? 0 : i % 5 == 2 ? 1 : i % 5 == 3 ? 50 : 101;
                    inputPtr[i] = v;
                    outputPtr[i] = -999;
                }
                var job = new SimdUintSelectorSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    uint value = unchecked((uint)inputPtr[i]);
                    int expected = value == 0u ? 10 : value == 1u ? 20 : value > 100u ? 30 : 40;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uint selector switch {i}: {outputPtr[i]} != {expected} (value={value})");
                    uintSelectorSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uint selector switch: {uintSelectorSwitchChecks} native comparisons");
            int uintEnumSelectorSwitchChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int v = i % 6 == 0 ? unchecked((int)0x80000000u) : i % 6 == 1 ? 0 : i % 6 == 2 ? 1
                        : i % 6 == 3 ? 2 : i % 6 == 4 ? -7 : 101;
                    inputPtr[i] = v;
                    outputPtr[i] = -999;
                }
                var job = new SimdUintEnumSelectorSwitchJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    uint value = unchecked((uint)inputPtr[i]);
                    int expected = value == 0u ? 10 : value == 1u ? 20 : value == 0x80000000u ? 30 : 40;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Uint enum selector switch {i}: {outputPtr[i]} != {expected} (value={value})");
                    uintEnumSelectorSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD uint-backed enum selector switch: {uintEnumSelectorSwitchChecks} native comparisons");
            var ijobContinueReturnKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobContinueReturnStagedJob_Execute");
            int ijobContinueReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i * 7 + 3) % 19 - 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobContinueReturnStagedJob { Input = input, Output = output, Count = length };
                ijobContinueReturnKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected;
                    if (returned || (inputPtr[i] & 1) != 0) expected = -999;
                    else
                    {
                        expected = inputPtr[i] + 1;
                        if (expected > 5) returned = true;
                        else expected += 2;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob continue/staged return {i}: {outputPtr[i]} != {expected}");
                    ijobContinueReturnChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob continue and staged early return: {ijobContinueReturnChecks} native comparisons");
            var ijobSwitchContinueKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSwitchContinueJob_Execute");
            int ijobSwitchContinueChecks = 0;
            foreach (int mode in new[] { 0, 1, 2 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i * 5 + 1;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobSwitchContinueJob { Input = input, Output = output, Count = length, Mode = mode };
                ijobSwitchContinueKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected;
                    if (mode == 0)
                    {
                        int selector = inputPtr[i] & 3;
                        expected = selector == 0 ? 15 : selector == 1 ? 20 : 35;
                    }
                    else expected = mode == 1 ? 40 : 55;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob switch continue mode={mode} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobSwitchContinueChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob switch continue: {ijobSwitchContinueChecks} native comparisons");
            var ijobMultipleReturnKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobMultipleReturnStagedJob_Execute");
            int ijobMultipleReturnChecks = 0;
            foreach (int pattern in new[] { 0, 1, 2 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = pattern == 0 ? (i % 4 == 0 ? -1 : i % 4)
                        : pattern == 1 ? (i % 4 == 2 ? 6 : 1) : i % 4;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobMultipleReturnStagedJob { Input = input, Output = output, Count = length };
                ijobMultipleReturnKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected;
                    if (returned) expected = -999;
                    else if (inputPtr[i] < 0)
                    {
                        expected = inputPtr[i] + 1;
                        returned = true;
                    }
                    else
                    {
                        expected = inputPtr[i] + 3;
                        if (inputPtr[i] > 5) returned = true;
                        else expected += 4;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob multiple return pattern={pattern} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobMultipleReturnChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob multiple return staged writes: {ijobMultipleReturnChecks} native comparisons");
            var ijobStructCopyKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobStructCopyReturnJob_Execute");
            int ijobStructCopyChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<GenericCopyValue>(length, Allocator.Persistent);
                using var output = new NativeArray<GenericCopyValue>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                GenericCopyValue* inputPtr = (GenericCopyValue*)input.GetUnsafePtr();
                GenericCopyValue* outputPtr = (GenericCopyValue*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = new GenericCopyValue { A = i * 10 + 1, B = i * 10 + 2 };
                    outputPtr[i] = new GenericCopyValue { A = -999, B = -999 };
                    limitPtr[i] = i % 9;
                }
                var job = new SimdIJobStructCopyReturnJob
                {
                    Input = input, Output = output, Limits = limits, Count = length
                };
                ijobStructCopyKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    GenericCopyValue expectedOutput = returned
                        ? new GenericCopyValue { A = -999, B = -999 } : inputPtr[i];
                    if (outputPtr[i].A != expectedOutput.A || outputPtr[i].B != expectedOutput.B)
                        throw new InvalidOperationException(
                            $"IJob struct copy {length}/{i}: ({outputPtr[i].A},{outputPtr[i].B}) != ({expectedOutput.A},{expectedOutput.B})");
                    if (!returned && limitPtr[i] == 5) returned = true;
                    ijobStructCopyChecks += 2;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob struct copy before early return: {ijobStructCopyChecks} native comparisons");
            var ijobUintStagedKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobUintStagedJob_Execute");
            int ijobUintStagedChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<uint>(length, Allocator.Persistent);
                using var output = new NativeArray<uint>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                uint* inputPtr = (uint*)input.GetUnsafePtr();
                uint* outputPtr = (uint*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 6 == 0 ? 0u : i % 6 == 1 ? 1u : i % 6 == 2 ? 100u
                        : i % 6 == 3 ? 0x80000000u : i % 6 == 4 ? uint.MaxValue : 7u;
                    outputPtr[i] = 999u;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobUintStagedJob { Input = input, Output = output, Limits = limits, Count = length };
                ijobUintStagedKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    uint expected;
                    if (returned) expected = 999u;
                    else
                    {
                        uint value = unchecked(inputPtr[i] + 1u);
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else
                        {
                            value = unchecked(value + 2u);
                            value >>= 1;
                            expected = value;
                            if (value > 100u) returned = true;
                            else expected = unchecked(value * 3u);
                        }
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob uint staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobUintStagedChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob uint staged writes: {ijobUintStagedChecks} native comparisons");
            var ijobNarrowKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobNarrowStagedJob_Execute");
            int ijobNarrowChecks = 0;
            foreach (int pattern in new[] { 0, 1, 2 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var bytesIn = new NativeArray<byte>(length, Allocator.Persistent);
                using var sbytesIn = new NativeArray<sbyte>(length, Allocator.Persistent);
                using var shortsIn = new NativeArray<short>(length, Allocator.Persistent);
                using var ushortsIn = new NativeArray<ushort>(length, Allocator.Persistent);
                using var bytesOut = new NativeArray<byte>(length, Allocator.Persistent);
                using var sbytesOut = new NativeArray<sbyte>(length, Allocator.Persistent);
                using var shortsOut = new NativeArray<short>(length, Allocator.Persistent);
                using var ushortsOut = new NativeArray<ushort>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                byte* bytesInPtr = (byte*)bytesIn.GetUnsafePtr();
                sbyte* sbytesInPtr = (sbyte*)sbytesIn.GetUnsafePtr();
                short* shortsInPtr = (short*)shortsIn.GetUnsafePtr();
                ushort* ushortsInPtr = (ushort*)ushortsIn.GetUnsafePtr();
                byte* bytesOutPtr = (byte*)bytesOut.GetUnsafePtr();
                sbyte* sbytesOutPtr = (sbyte*)sbytesOut.GetUnsafePtr();
                short* shortsOutPtr = (short*)shortsOut.GetUnsafePtr();
                ushort* ushortsOutPtr = (ushort*)ushortsOut.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    bytesInPtr[i] = pattern == 1 && i == 0 ? (byte)127 : pattern == 2 ? (byte)(i % 5 + 1) : (byte)(i % 11);
                    sbytesInPtr[i] = pattern == 2
                        ? (i % 3 == 0 ? (sbyte)-128 : i % 3 == 1 ? (sbyte)127 : (sbyte)0)
                        : (sbyte)(i % 11 - 5);
                    shortsInPtr[i] = pattern == 2
                        ? (i % 3 == 0 ? (short)32767 : i % 3 == 1 ? (short)-32768 : (short)30000)
                        : (short)(i * 7 - 20);
                    ushortsInPtr[i] = pattern == 2
                        ? (i % 3 == 0 ? (ushort)65535 : i % 3 == 1 ? (ushort)32768 : (ushort)40000)
                        : (ushort)(i * 100);
                    bytesOutPtr[i] = 222;
                    sbytesOutPtr[i] = -99;
                    shortsOutPtr[i] = -9999;
                    ushortsOutPtr[i] = 55555;
                    limitPtr[i] = pattern == 2 ? 0 : i % 9;
                }
                var job = new SimdIJobNarrowStagedJob
                {
                    Bytes = bytesOut, Sbytes = sbytesOut, Shorts = shortsOut, Ushorts = ushortsOut,
                    Limits = limits, Count = length
                };
                // Input arrays are copied into the job's working arrays through a second job buffer set.
                using var jobBytes = new NativeArray<byte>(length, Allocator.Persistent);
                using var jobSbytes = new NativeArray<sbyte>(length, Allocator.Persistent);
                using var jobShorts = new NativeArray<short>(length, Allocator.Persistent);
                using var jobUshorts = new NativeArray<ushort>(length, Allocator.Persistent);
                for (int i = 0; i < length; i++)
                {
                    ((byte*)jobBytes.GetUnsafePtr())[i] = bytesInPtr[i];
                    ((sbyte*)jobSbytes.GetUnsafePtr())[i] = sbytesInPtr[i];
                    ((short*)jobShorts.GetUnsafePtr())[i] = shortsInPtr[i];
                    ((ushort*)jobUshorts.GetUnsafePtr())[i] = ushortsInPtr[i];
                }
                job.Bytes = jobBytes;
                job.Sbytes = jobSbytes;
                job.Shorts = jobShorts;
                job.Ushorts = jobUshorts;
                ijobNarrowKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    byte eb = bytesInPtr[i];
                    sbyte es = sbytesInPtr[i];
                    short eh = shortsInPtr[i];
                    ushort eu = ushortsInPtr[i];
                    if (!returned)
                    {
                        byte b = unchecked((byte)(bytesInPtr[i] + 1));
                        sbyte sb = unchecked((sbyte)(sbytesInPtr[i] - 1));
                        short sh = unchecked((short)(shortsInPtr[i] * 2));
                        ushort us = (ushort)(ushortsInPtr[i] >> 1);
                        if (limitPtr[i] == 5)
                        {
                            eb = b; es = sb; eh = sh; eu = us;
                            returned = true;
                        }
                        else
                        {
                            b = unchecked((byte)(b << 1));
                            sh = unchecked((short)(sh + 300));
                            if (b == 0)
                            {
                                eb = b; es = sb; eh = sh; eu = us;
                                returned = true;
                            }
                            else
                            {
                                eu = unchecked((ushort)(us + 7));
                                es = unchecked((sbyte)(sb + 3));
                                eb = b; eh = sh;
                            }
                        }
                    }
                    byte actualB = ((byte*)jobBytes.GetUnsafePtr())[i];
                    sbyte actualS = ((sbyte*)jobSbytes.GetUnsafePtr())[i];
                    short actualH = ((short*)jobShorts.GetUnsafePtr())[i];
                    ushort actualU = ((ushort*)jobUshorts.GetUnsafePtr())[i];
                    if (actualB != eb || actualS != es || actualH != eh || actualU != eu)
                        throw new InvalidOperationException(
                            $"IJob narrow pattern={pattern} {length}/{i}: ({actualB},{actualS},{actualH},{actualU}) != ({eb},{es},{eh},{eu})");
                    ijobNarrowChecks += 4;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob narrow integer staged writes: {ijobNarrowChecks} native comparisons");
            var ijobBoolKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobBoolStagedJob_Execute");
            int ijobBoolChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var flags = new NativeArray<bool>(length, Allocator.Persistent);
                using var outFlags = new NativeArray<bool>(length, Allocator.Persistent);
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                bool* flagsPtr = (bool*)flags.GetUnsafePtr();
                bool* outFlagsPtr = (bool*)outFlags.GetUnsafePtr();
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 9 == 0 ? -5 : i % 9 == 1 ? 0 : i % 9 == 2 ? 3 : i % 9 == 3 ? 7
                        : i % 9 == 4 ? 10 : i % 9 == 5 ? 11 : i % 9 == 6 ? 42 : i % 9 == 7 ? -1 : 100;
                    flagsPtr[i] = i % 4 is 1 or 2;
                    outFlagsPtr[i] = i % 3 == 0;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobBoolStagedJob
                {
                    Flags = flags, OutFlags = outFlags, Input = input, Limits = limits, Count = length
                };
                ijobBoolKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    bool initial = i % 3 == 0;
                    bool expected = initial;
                    if (!returned)
                    {
                        int value = i % 9 == 0 ? -5 : i % 9 == 1 ? 0 : i % 9 == 2 ? 3 : i % 9 == 3 ? 7
                            : i % 9 == 4 ? 10 : i % 9 == 5 ? 11 : i % 9 == 6 ? 42 : i % 9 == 7 ? -1 : 100;
                        bool result = value > 10;
                        if (limitPtr[i] == 5)
                        {
                            expected = result;
                            returned = true;
                        }
                        else
                        {
                            result |= value < 0;
                            result ^= i % 4 is 1 or 2;
                            result &= value != 7;
                            expected = result;
                        }
                    }
                    if (outFlagsPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob bool staged offset={offset} {length}/{i}: {outFlagsPtr[i]} != {expected}");
                    ijobBoolChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob bool staged writes: {ijobBoolChecks} native comparisons");
            var ijobUintDivModKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobUintDivModStagedJob_Execute");
            int ijobUintDivModChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<uint>(length, Allocator.Persistent);
                using var output = new NativeArray<uint>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                uint* inputPtr = (uint*)input.GetUnsafePtr();
                uint* outputPtr = (uint*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 7 == 0 ? 0u : i % 7 == 1 ? 1u : i % 7 == 2 ? 2u : i % 7 == 3 ? 3u
                        : i % 7 == 4 ? 100u : i % 7 == 5 ? 0x80000000u : uint.MaxValue;
                    outputPtr[i] = 999u;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobUintDivModStagedJob { Input = input, Output = output, Limits = limits, Count = length };
                ijobUintDivModKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    uint expected = 999u;
                    if (!returned)
                    {
                        uint value = unchecked(inputPtr[i] + 1u);
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else
                        {
                            value /= 3u;
                            value %= 7u;
                            expected = value;
                        }
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob uint div/mod staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobUintDivModChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob uint division/modulo staged writes: {ijobUintDivModChecks} native comparisons");
            var ijobSwitchExprKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSwitchExpressionStagedJob_Execute");
            int ijobSwitchExprChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                        : i % 8 == 4 ? 2 : i % 8 == 5 ? 5 : i % 8 == 6 ? 6 : 100;
                    outputPtr[i] = 999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobSwitchExpressionStagedJob
                {
                    Input = input, Output = output, Limits = limits, Count = length
                };
                ijobSwitchExprKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = 999;
                    if (!returned)
                    {
                        int x = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                            : i % 8 == 4 ? 2 : i % 8 == 5 ? 5 : i % 8 == 6 ? 6 : 100;
                        int value = x < 0 ? -x : x == 0 ? 10 : x > 0 && x <= 5 ? 20 : 30;
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else expected = value + ((x == 1 || x == 2) ? 7 : 3);
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob switch expression staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobSwitchExprChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob switch expression staged semantics: {ijobSwitchExprChecks} native comparisons");
            var ijobDoubleModKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobDoubleModStagedJob_Execute");
            int ijobDoubleModChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<double>(length, Allocator.Persistent);
                using var output = new NativeArray<double>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                double* inputPtr = (double*)input.GetUnsafePtr();
                double* outputPtr = (double*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 7 == 0 ? -5.5 : i % 7 == 1 ? -2.25 : i % 7 == 2 ? 0.0 : i % 7 == 3 ? 0.5
                        : i % 7 == 4 ? 2.25 : i % 7 == 5 ? 5.75 : 10.0;
                    outputPtr[i] = -999.0;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobDoubleModStagedJob { Input = input, Output = output, Limits = limits, Count = length };
                ijobDoubleModKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    double expected = -999.0;
                    if (!returned)
                    {
                        double value = inputPtr[i] + 0.5;
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else expected = value % 2.25;
                    }
                    if (Math.Abs(outputPtr[i] - expected) > 1e-12)
                        throw new InvalidOperationException(
                            $"IJob double mod staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobDoubleModChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob double modulo staged writes: {ijobDoubleModChecks} native comparisons");
            var ijobTypedSwitchKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobTypedSwitchExpressionStagedJob_Execute");
            int ijobTypedSwitchChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var floats = new NativeArray<float>(length, Allocator.Persistent);
                using var doubles = new NativeArray<double>(length, Allocator.Persistent);
                using var uints = new NativeArray<uint>(length, Allocator.Persistent);
                using var uintOutputs = new NativeArray<uint>(length, Allocator.Persistent);
                using var flags = new NativeArray<bool>(length, Allocator.Persistent);
                int* valuesPtr = (int*)values.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                float* floatPtr = (float*)floats.GetUnsafePtr();
                double* doublePtr = (double*)doubles.GetUnsafePtr();
                uint* uintPtr = (uint*)uints.GetUnsafePtr();
                uint* uintOutputPtr = (uint*)uintOutputs.GetUnsafePtr();
                bool* flagPtr = (bool*)flags.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuesPtr[i] = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                        : i % 8 == 4 ? 5 : i % 8 == 5 ? 6 : i % 8 == 6 ? 100 : -10;
                    uintPtr[i] = i % 4 == 0 ? 0u : i % 4 == 1 ? 150u : i % 4 == 2 ? 300u : 50u;
                    limitPtr[i] = (i + offset) % 9;
                    floatPtr[i] = -321f;
                    doublePtr[i] = -654.0;
                    uintOutputPtr[i] = 987654u;
                    flagPtr[i] = i % 2 == 0;
                }
                var job = new SimdIJobTypedSwitchExpressionStagedJob
                {
                    Values = values, Limits = limits, Floats = floats, Doubles = doubles, Uints = uints,
                    UintOutputs = uintOutputs, Flags = flags, Count = length
                };
                ijobTypedSwitchKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    float expectedFloat = -321f;
                    double expectedDouble = -654.0;
                    uint expectedUint = 987654u;
                    bool expectedFlag = i % 2 == 0;
                    if (!returned)
                    {
                        int v = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                            : i % 8 == 4 ? 5 : i % 8 == 5 ? 6 : i % 8 == 6 ? 100 : -10;
                        uint u = i % 4 == 0 ? 0u : i % 4 == 1 ? 150u : i % 4 == 2 ? 300u : 50u;
                        expectedFloat = v < 0 ? Math.Max(v, -10) + 0.5f : v == 0 ? 1.25f : v <= 5 ? 2.5f : 3.75f;
                        expectedDouble = v < 0 ? -v * 0.25 : v == 0 ? 0.5 : v + 0.125;
                        expectedUint = u == 0u ? 1u : u > 100u ? u - 100u : 7u;
                        expectedFlag = v < 0 ? true : v == 0 ? false : v > 5 ? true : false;
                        if (limitPtr[i] == 5) returned = true;
                    }
                    if (Math.Abs(floatPtr[i] - expectedFloat) > 1e-6f
                        || Math.Abs(doublePtr[i] - expectedDouble) > 1e-12
                        || uintOutputPtr[i] != expectedUint || flagPtr[i] != expectedFlag)
                        throw new InvalidOperationException(
                            $"IJob typed switch expression staged offset={offset} {length}/{i}: float={floatPtr[i]} double={doublePtr[i]} uint={uintOutputPtr[i]} bool={flagPtr[i]}");
                    ijobTypedSwitchChecks += 4;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob typed switch expressions and pure math: {ijobTypedSwitchChecks} native comparisons");
            var ijobFieldIncrementKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobFieldIncrementAsValueStagedJob_Execute");
            int ijobFieldIncrementChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<IJobIncrementAsValueFields>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var prefixes = new NativeArray<int>(length, Allocator.Persistent);
                using var combined = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                using var flagOutputs = new NativeArray<uint>(length, Allocator.Persistent);
                using var ratioOutputs = new NativeArray<double>(length, Allocator.Persistent);
                IJobIncrementAsValueFields* valuePtr = (IJobIncrementAsValueFields*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* prefixPtr = (int*)prefixes.GetUnsafePtr();
                int* combinedPtr = (int*)combined.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                uint* flagOutputPtr = (uint*)flagOutputs.GetUnsafePtr();
                double* ratioOutputPtr = (double*)ratioOutputs.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = new IJobIncrementAsValueFields
                    {
                        Count = i % 7 == 0 ? -3 : i % 7 == 1 ? 4 : i % 7 == 2 ? 5 : i % 7 == 3 ? 6
                            : i % 7 == 4 ? 0 : i % 7 == 5 ? -1 : 100,
                        Flags = unchecked((ushort)(65000 + i * 300)),
                        Ratio = i % 5 + 0.25
                    };
                    outputPtr[i] = -999;
                    prefixPtr[i] = -999;
                    combinedPtr[i] = -999;
                    flagOutputPtr[i] = 999999u;
                    ratioOutputPtr[i] = -777.25;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobFieldIncrementAsValueStagedJob
                {
                    Values = values, Outputs = outputs, Prefix = prefixes, Combined = combined, Limits = limits,
                    FlagOutputs = flagOutputs, RatioOutputs = ratioOutputs, Count = length
                };
                ijobFieldIncrementKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int initialCount = i % 7 == 0 ? -3 : i % 7 == 1 ? 4 : i % 7 == 2 ? 5 : i % 7 == 3 ? 6
                        : i % 7 == 4 ? 0 : i % 7 == 5 ? -1 : 100;
                    ushort initialFlags = unchecked((ushort)(65000 + i * 300));
                    double initialRatio = i % 5 + 0.25;
                    int expectedCount = initialCount;
                    ushort expectedFlags = initialFlags;
                    double expectedRatio = initialRatio;
                    int expectedOutput = -999, expectedPrefix = -999, expectedCombined = -999;
                    uint expectedFlagOutput = 999999u;
                    double expectedRatioOutput = -777.25;
                    if (!returned)
                    {
                        expectedOutput = initialCount;
                        expectedCount = unchecked(initialCount + 1);
                        if (limitPtr[i] == 5) returned = true;
                        else
                        {
                            expectedCount = unchecked(expectedCount + 1);
                            expectedPrefix = expectedCount;
                            expectedFlagOutput = initialFlags;
                            expectedFlags = unchecked((ushort)(initialFlags + 1));
                            expectedRatio = initialRatio + 1.0;
                            expectedRatioOutput = expectedRatio;
                            expectedCombined = expectedCount + expectedFlags;
                        }
                    }
                    if (outputPtr[i] != expectedOutput || prefixPtr[i] != expectedPrefix
                        || combinedPtr[i] != expectedCombined || flagOutputPtr[i] != expectedFlagOutput
                        || Math.Abs(ratioOutputPtr[i] - expectedRatioOutput) > 1e-12
                        || valuePtr[i].Count != expectedCount || valuePtr[i].Flags != expectedFlags
                        || Math.Abs(valuePtr[i].Ratio - expectedRatio) > 1e-12)
                        throw new InvalidOperationException(
                            $"IJob field increment as value offset={offset} {length}/{i}: out={outputPtr[i]}/{prefixPtr[i]}/{combinedPtr[i]}/{flagOutputPtr[i]}/{ratioOutputPtr[i]} value=({valuePtr[i].Count},{valuePtr[i].Flags},{valuePtr[i].Ratio})");
                    ijobFieldIncrementChecks += 8;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob field increment as value staged writes: {ijobFieldIncrementChecks} native comparisons");
            var ijobSwitchPatternKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSwitchPatternStagedJob_Execute");
            int ijobSwitchPatternChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = i % 11 == 0 ? -10 : i % 11 == 1 ? -6 : i % 11 == 2 ? -5 : i % 11 == 3 ? -1
                        : i % 11 == 4 ? 0 : i % 11 == 5 ? 1 : i % 11 == 6 ? 5 : i % 11 == 7 ? 6
                        : i % 11 == 8 ? 100 : i % 11 == 9 ? 101 : 20;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobSwitchPatternStagedJob { Values = values, Outputs = outputs, Limits = limits, Count = length };
                ijobSwitchPatternKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        int v = i % 11 == 0 ? -10 : i % 11 == 1 ? -6 : i % 11 == 2 ? -5 : i % 11 == 3 ? -1
                            : i % 11 == 4 ? 0 : i % 11 == 5 ? 1 : i % 11 == 6 ? 5 : i % 11 == 7 ? 6
                            : i % 11 == 8 ? 100 : i % 11 == 9 ? 101 : 20;
                        expected = v > 5 ? v * 2 : v < -5 ? v - 1 : v == 0 ? 100 : 0;
                        if (limitPtr[i] == 5) returned = true;
                        else expected += v > 100 ? 1 : 0;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob switch pattern staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobSwitchPatternChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob switch expression declaration patterns: {ijobSwitchPatternChecks} native comparisons");
            var ijobSwitchSelectorKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSwitchSelectorStagedJob_Execute");
            int ijobSwitchSelectorChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var modes = new NativeArray<IJobSwitchSelectorMode>(length, Allocator.Persistent);
                using var bytes = new NativeArray<byte>(length, Allocator.Persistent);
                using var bools = new NativeArray<bool>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var boolOutputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                var modePtr = (IJobSwitchSelectorMode*)modes.GetUnsafePtr();
                byte* bytePtr = (byte*)bytes.GetUnsafePtr();
                bool* boolPtr = (bool*)bools.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* boolOutputPtr = (int*)boolOutputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    modePtr[i] = i % 5 == 0 ? IJobSwitchSelectorMode.Zero : i % 5 == 1 ? IJobSwitchSelectorMode.One
                        : i % 5 == 2 ? IJobSwitchSelectorMode.Two : i % 5 == 3 ? IJobSwitchSelectorMode.High
                        : (IJobSwitchSelectorMode)3;
                    bytePtr[i] = i % 6 == 0 ? (byte)0 : i % 6 == 1 ? (byte)150 : i % 6 == 2 ? (byte)50
                        : i % 6 == 3 ? (byte)200 : i % 6 == 4 ? (byte)101 : (byte)250;
                    boolPtr[i] = i % 3 == 0;
                    outputPtr[i] = -999;
                    boolOutputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobSwitchSelectorStagedJob
                {
                    Modes = modes, Bytes = bytes, Bools = bools, Outputs = outputs, BoolOutputs = boolOutputs,
                    Limits = limits, Count = length
                };
                ijobSwitchSelectorKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expectedOutput = -999, expectedBoolOutput = -999;
                    if (!returned)
                    {
                        var mode = i % 5 == 0 ? IJobSwitchSelectorMode.Zero : i % 5 == 1 ? IJobSwitchSelectorMode.One
                            : i % 5 == 2 ? IJobSwitchSelectorMode.Two : i % 5 == 3 ? IJobSwitchSelectorMode.High
                            : (IJobSwitchSelectorMode)3;
                        byte b = i % 6 == 0 ? (byte)0 : i % 6 == 1 ? (byte)150 : i % 6 == 2 ? (byte)50
                            : i % 6 == 3 ? (byte)200 : i % 6 == 4 ? (byte)101 : (byte)250;
                        int modeValue = mode == IJobSwitchSelectorMode.Zero ? 10
                            : mode == IJobSwitchSelectorMode.One || mode == IJobSwitchSelectorMode.Two ? 20
                            : mode == IJobSwitchSelectorMode.High ? 30 : 40;
                        int byteValue = b == 0 ? 1 : b > 100 && b <= 200 ? 2 : 3;
                        expectedOutput = modeValue + byteValue;
                        expectedBoolOutput = i % 3 == 0 ? 5 : 7;
                        if (limitPtr[i] == 5) returned = true;
                        else expectedOutput += mode == IJobSwitchSelectorMode.Zero ? 1 : 2;
                    }
                    if (outputPtr[i] != expectedOutput || boolOutputPtr[i] != expectedBoolOutput)
                        throw new InvalidOperationException(
                            $"IJob switch selector staged offset={offset} {length}/{i}: out={outputPtr[i]}/{boolOutputPtr[i]} != {expectedOutput}/{expectedBoolOutput}");
                    ijobSwitchSelectorChecks += 2;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob enum/bool/narrow switch selectors: {ijobSwitchSelectorChecks} native comparisons");
            var ijobSwitchMathKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSwitchMathStagedJob_Execute");
            int ijobSwitchMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = i % 7 == 0 ? -10 : i % 7 == 1 ? -5 : i % 7 == 2 ? 0 : i % 7 == 3 ? 3
                        : i % 7 == 4 ? 6 : i % 7 == 5 ? 20 : 100;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobSwitchMathStagedJob { Values = values, Outputs = outputs, Limits = limits, Count = length };
                ijobSwitchMathKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        int pattern = i % 7;
                        expected = pattern == 0 ? 17 : pattern == 1 ? 12 : pattern == 2 ? 4 : pattern == 3 ? 5
                            : pattern == 4 ? 8 : pattern == 5 ? 15 : 95;
                        if (limitPtr[i] == 5) returned = true;
                        else expected += pattern == 0 ? 20 : pattern == 1 ? 10 : pattern == 2 ? 1 : 0;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob switch math staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobSwitchMathChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob EntJoy pure math switch arms: {ijobSwitchMathChecks} native comparisons");
            var ijobMixedMathKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobMixedMathStagedJob_Execute");
            int ijobMixedMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = i % 10 == 0 ? -10 : i % 10 == 1 ? -5 : i % 10 == 2 ? 0 : i % 10 == 3 ? 3
                        : i % 10 == 4 ? 6 : i % 10 == 5 ? 10 : i % 10 == 6 ? 20 : i % 10 == 7 ? 60
                        : i % 10 == 8 ? 100 : 150;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobMixedMathStagedJob { Values = values, Outputs = outputs, Limits = limits, Count = length };
                ijobMixedMathKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        int pattern = i % 10;
                        expected = pattern == 0 || pattern == 1 ? 10 : pattern == 2 ? 3 : pattern == 3 ? 5
                            : pattern == 4 ? 6 : pattern == 5 ? 10 : pattern == 6 ? 20 : pattern == 7 ? 60 : 100;
                        if (limitPtr[i] == 5) returned = true;
                        else expected += pattern == 0 ? -15 : pattern == 1 ? -10 : pattern == 2 ? -5
                            : pattern == 3 ? -2 : pattern == 7 ? -10 : pattern >= 8 ? -50 : 0;
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob mixed math staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobMixedMathChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob mixed EntJoy math broadcast: {ijobMixedMathChecks} native comparisons");
            var ijobExhaustiveSwitchKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobExhaustiveSwitchStagedJob_Execute");
            int ijobExhaustiveSwitchChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var flags = new NativeArray<bool>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                bool* flagPtr = (bool*)flags.GetUnsafePtr();
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    flagPtr[i] = i % 3 == 0;
                    valuePtr[i] = i % 8 == 0 ? -3 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 2
                        : i % 8 == 4 ? 7 : i % 8 == 5 ? 10 : i % 8 == 6 ? 20 : 150;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobExhaustiveSwitchStagedJob { Flags = flags, Values = values, Outputs = outputs, Limits = limits, Count = length };
                ijobExhaustiveSwitchKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        expected = i % 3 == 0 ? 5 : 7;
                        if (limitPtr[i] == 5) returned = true;
                        else
                        {
                            int v = i % 8 == 0 ? -3 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 2
                                : i % 8 == 4 ? 7 : i % 8 == 5 ? 10 : i % 8 == 6 ? 20 : 150;
                            expected += v * 2 + 1;
                            expected += 11;
                            expected += i % 3 == 0 ? 17 : 13;
                            expected += v > 0 ? 23 : 29;
                            expected += v >= 0 && v <= 10 ? 47 : 43;
                            expected += v < 0 ? 53 : v <= 10 ? 59 : 61;
                            expected += v >= 0 ? v + 71 : 73;
                            expected += i % 3 == 0 ? 1 : 0;
                            expected += v >= 0 ? v + v + 81 : 79;
                            expected += v >= 0 ? v + v + 83 : 89;
                            expected += v >= 0 ? v + 67 : 71;
                            expected += i % 3 == 0 ? 3 : 5;
                        }
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob exhaustive switch staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobExhaustiveSwitchChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob exhaustive bool/declaration switches without discard: {ijobExhaustiveSwitchChecks} native comparisons");
            var ijobUnsignedMathKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobUnsignedMathStagedJob_Execute");
            int ijobUnsignedMathChecks = 0;
            uint[] unsignedPatternValues = { 0u, 10u, 19u, 20u, 21u, 50u, 80u, 100u, 101u, 250u, 2147483650u, 3000000000u };
            byte[] unsignedPatternBytes = { 0, 7, 8, 9, 49, 50, 51, 127, 128, 200, 254, 255 };
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<uint>(length, Allocator.Persistent);
                using var outputs = new NativeArray<uint>(length, Allocator.Persistent);
                using var bytes = new NativeArray<byte>(length, Allocator.Persistent);
                using var byteOutputs = new NativeArray<byte>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                uint* valuePtr = (uint*)values.GetUnsafePtr();
                uint* outputPtr = (uint*)outputs.GetUnsafePtr();
                byte* bytePtr = (byte*)bytes.GetUnsafePtr();
                byte* byteOutputPtr = (byte*)byteOutputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = unsignedPatternValues[i % 12];
                    bytePtr[i] = unsignedPatternBytes[i % 12];
                    outputPtr[i] = uint.MaxValue;
                    byteOutputPtr[i] = byte.MaxValue;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobUnsignedMathStagedJob
                {
                    Values = values, Outputs = outputs, Bytes = bytes, ByteOutputs = byteOutputs, Limits = limits, Count = length
                };
                ijobUnsignedMathKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    uint expectedOutput = uint.MaxValue;
                    byte expectedByteOutput = byte.MaxValue;
                    if (!returned)
                    {
                        int pattern = i % 12;
                        uint v = unsignedPatternValues[pattern];
                        byte b = unsignedPatternBytes[pattern];
                        expectedOutput = Math.Min(v, 100u) + Math.Max(v, 20u);
                        expectedOutput += v > 100u ? Math.Clamp(v, 50u, 200u)
                            : v > 20u ? Math.Min(v, 80u) : Math.Max(v, 30u);
                        expectedByteOutput = Math.Max(b, (byte)50);
                        if (limitPtr[i] == 5) returned = true;
                        else expectedOutput += (uint)Math.Min(b, (byte)8);
                    }
                    if (outputPtr[i] != expectedOutput || byteOutputPtr[i] != expectedByteOutput)
                        throw new InvalidOperationException(
                            $"IJob unsigned math staged offset={offset} {length}/{i}: out={outputPtr[i]}/{byteOutputPtr[i]} != {expectedOutput}/{expectedByteOutput}");
                    ijobUnsignedMathChecks += 2;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob unsigned/narrow System.Math Min/Max/Clamp: {ijobUnsignedMathChecks} native comparisons");
            var ijobNarrowSignedMathKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobNarrowSignedMathStagedJob_Execute");
            int ijobNarrowSignedMathChecks = 0;
            sbyte[] signedMathSbytes = { -128, -30, -1, 0, 1, 30, 127, -100 };
            short[] signedMathShorts = { -300, -100, -1, 0, 1, 100, 300, 32767 };
            ushort[] signedMathWords = { 0, 100, 39999, 40000, 40001, 50000, 50001, 65535 };
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var sbytes = new NativeArray<sbyte>(length, Allocator.Persistent);
                using var shorts = new NativeArray<short>(length, Allocator.Persistent);
                using var words = new NativeArray<ushort>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                sbyte* sbytePtr = (sbyte*)sbytes.GetUnsafePtr();
                short* shortPtr = (short*)shorts.GetUnsafePtr();
                ushort* wordPtr = (ushort*)words.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    sbytePtr[i] = signedMathSbytes[i % 8];
                    shortPtr[i] = signedMathShorts[i % 8];
                    wordPtr[i] = signedMathWords[i % 8];
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobNarrowSignedMathStagedJob
                {
                    Sbytes = sbytes, Shorts = shorts, Words = words, Outputs = outputs, Limits = limits, Count = length
                };
                ijobNarrowSignedMathKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    int expected = -999;
                    if (!returned)
                    {
                        sbyte sv = signedMathSbytes[i % 8];
                        short sh = signedMathShorts[i % 8];
                        ushort w = signedMathWords[i % 8];
                        expected = Math.Sign(sv) + Math.Clamp(sh, (short)-100, (short)100);
                        expected += Math.Sign(sh) * 2 + Math.Clamp(sv, (sbyte)-30, (sbyte)30);
                        if (limitPtr[i] == 5) returned = true;
                        else expected += Math.Min(w, (ushort)50000) - Math.Max(w, (ushort)40000);
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob narrow signed math staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobNarrowSignedMathChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob narrow signed Math.Sign/Clamp/Min/Max: {ijobNarrowSignedMathChecks} native comparisons");
            var ijobFloatRoundingKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobFloatRoundingStagedJob_Execute");
            int ijobFloatRoundingChecks = 0;
            float[] floatRoundingPattern = { 0f, 0.125f, 0.375f, 0.625f, 1.25f, 1.5f, 2.5f, 3.5f,
                -0.125f, -0.375f, 12.25f, -12.5f, 99.75f, -99.125f, 123.5f, -123.5f };
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<float>(length, Allocator.Persistent);
                using var outputs = new NativeArray<float>(length, Allocator.Persistent);
                using var limits = new NativeArray<int>(length, Allocator.Persistent);
                float* valuePtr = (float*)values.GetUnsafePtr();
                float* outputPtr = (float*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = floatRoundingPattern[i % 16];
                    outputPtr[i] = -999f;
                    limitPtr[i] = (i + offset) % 9;
                }
                var job = new SimdIJobFloatRoundingStagedJob { Values = values, Outputs = outputs, Limits = limits, Count = length };
                ijobFloatRoundingKernel(&job);
                bool returned = false;
                for (int i = 0; i < length; i++)
                {
                    float expected = -999f;
                    if (!returned)
                    {
                        float v = floatRoundingPattern[i % 16];
                        expected = MathF.Round(v, 2) + MathF.Round(v, MidpointRounding.AwayFromZero)
                            + MathF.Round(v, 1, MidpointRounding.ToZero);
                        if (limitPtr[i] == 5) returned = true;
                        else expected += MathF.Floor(v) + MathF.Ceiling(v) + MathF.Truncate(v);
                    }
                    if (BitConverter.SingleToInt32Bits(outputPtr[i]) != BitConverter.SingleToInt32Bits(expected))
                        throw new InvalidOperationException(
                            $"IJob float rounding staged offset={offset} {length}/{i}: {outputPtr[i]:R} != {expected:R}");
                    ijobFloatRoundingChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob float Round(digits/mode) + Floor/Ceiling/Truncate: {ijobFloatRoundingChecks} native comparisons");
            var ijobCharRangeKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobCharRangeStagedJob_Execute");
            int ijobCharRangeChecks = 0;
            char[] charRangePattern = { '\0', '\u0001', 'A', 'Z', '`', 'a', 'm', 'z', '{', '\u00ff', '\u4e2d', '\uffff' };
            foreach (int offset in new[] { 0, 1 })
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var chars = new NativeArray<char>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                char* charPtr = (char*)chars.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    charPtr[i] = charRangePattern[(i + offset) % 12];
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobCharRangeStagedJob { Chars = chars, Outputs = outputs, Count = length };
                ijobCharRangeKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    char c = charRangePattern[(i + offset) % 12];
                    int expected = c >= 'a' && c <= 'z' ? 1 : 2;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"IJob char ordered range staged offset={offset} {length}/{i}: {outputPtr[i]} != {expected}");
                    ijobCharRangeChecks++;
                }
            }
            Console.WriteLine($"[PASS] General SIMD IJob char ordered range switch: {ijobCharRangeChecks} native comparisons");
            int batchFloatSignChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                float* inputPtr = (float*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 7 - 3;
                    outputPtr[i] = -999;
                }
                var job = new SimdBatchFloatSignJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Sign(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Batch float Sign {i}: {outputPtr[i]} != {expected}");
                    batchFloatSignChecks++;
                }
            }
            Console.WriteLine($"[PASS] Batch float Sign vectorization: {batchFloatSignChecks} native comparisons");
            int batchGeneralizedMathChecks = 0;
            int[] batchValues = { -3, -1, 0, 2, 7, 10, 20, 150 };
            uint[] batchUInts = { 0u, 10u, 21u, 50u, 80u, 100u, 101u, 250u };
            float[] batchFloats = { 0f, 0.125f, 0.375f, 2.5f, -0.375f, 12.25f, -12.5f, 123.5f };
            short[] batchShorts = { -300, -100, -1, 0, 1, 100, 300, 32767 };
            char[] batchChars = { '\0', '\u0001', 'A', 'Z', '`', 'a', 'm', 'z', '{', '\u00ff', '\u4e2d', '\uffff' };
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var outputs = new NativeArray<int>(length, Allocator.Persistent);
                using var flags = new NativeArray<bool>(length, Allocator.Persistent);
                using var uints = new NativeArray<uint>(length, Allocator.Persistent);
                using var floats = new NativeArray<float>(length, Allocator.Persistent);
                using var shorts = new NativeArray<short>(length, Allocator.Persistent);
                using var chars = new NativeArray<char>(length, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                bool* flagPtr = (bool*)flags.GetUnsafePtr();
                uint* uintPtr = (uint*)uints.GetUnsafePtr();
                float* floatPtr = (float*)floats.GetUnsafePtr();
                short* shortPtr = (short*)shorts.GetUnsafePtr();
                char* charPtr = (char*)chars.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    valuePtr[i] = batchValues[i % 8];
                    flagPtr[i] = i % 3 == 0;
                    uintPtr[i] = batchUInts[i % 8];
                    floatPtr[i] = batchFloats[i % 8];
                    shortPtr[i] = batchShorts[i % 8];
                    charPtr[i] = batchChars[i % 12];
                    outputPtr[i] = -999;
                }
                var job = new SimdBatchGeneralizedMathJob
                {
                    Values = values, Outputs = outputs, Flags = flags, UInts = uints, Floats = floats, Shorts = shorts, Chars = chars
                };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int v = batchValues[i % 8];
                    uint u = batchUInts[i % 8];
                    float f = batchFloats[i % 8];
                    short sh = batchShorts[i % 8];
                    char c = batchChars[i % 12];
                    int expected = v >= 0 && v <= 10 ? 47 : 43;
                    expected += 11;
                    expected += v >= 0 ? v + 71 : 73;
                    expected += v >= 0 ? v + v + 81 : 79;
                    expected += v >= 0 ? v + v + 83 : 89;
                    expected += v >= 0 ? v + 67 : 71;
                    expected += i % 3 == 0 ? 3 : 5;
                    expected += c >= 'a' && c <= 'z' ? 3 : 4;
                    expected += unchecked((int)(Math.Min(u, 100u) + Math.Max(u, 20u)));
                    expected += (int)MathF.Round(f, 2) + Math.Clamp(sh, (short)-100, (short)100);
                    expected += Math.Abs(v);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Batch generalized math {length}/{i}: {outputPtr[i]} != {expected}");
                    batchGeneralizedMathChecks++;
                }
            }
            Console.WriteLine($"[PASS] Batch generalized math (interval/bool exhaustive switch + uint/narrow math + float Round + int Abs): {batchGeneralizedMathChecks} native comparisons");
            var ijobIntAbsKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobIntAbsJob_Execute");
            int ijobIntAbsChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 11 == 0 ? int.MaxValue : (i % 7 - 3) * 12345;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobIntAbsJob { Input = input, Output = output, Count = length };
                ijobIntAbsKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Abs(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"IJob int Abs {i}: {outputPtr[i]} != {expected}");
                    ijobIntAbsChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob int Abs vectorization: {ijobIntAbsChecks} native comparisons");
            var ijobSByteAbsKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobSByteAbsJob_Execute");
            int ijobSByteAbsChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<sbyte>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                sbyte* inputPtr = (sbyte*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 11 == 0 ? (sbyte)127 : (sbyte)((i % 7 - 3) * 19);
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobSByteAbsJob { Input = input, Output = output, Count = length };
                ijobSByteAbsKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Abs(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"IJob sbyte Abs {i}: {outputPtr[i]} != {expected}");
                    ijobSByteAbsChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob sbyte Abs vectorization: {ijobSByteAbsChecks} native comparisons");
            var batchShortAbsKernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdBatchShortAbsJob_Execute");
            int batchShortAbsChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<short>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                short* inputPtr = (short*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 13 == 0 ? (short)32767 : (short)((i % 9 - 4) * 321);
                    outputPtr[i] = -999;
                }
                var job = new SimdBatchShortAbsJob { Input = input, Output = output };
                batchShortAbsKernel(&job, 0, length);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Abs(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Batch short Abs {i}: {outputPtr[i]} != {expected}");
                    batchShortAbsChecks++;
                }
            }
            Console.WriteLine($"[PASS] Batch short Abs vectorization: {batchShortAbsChecks} native comparisons");
            var ijobRuntimeClampKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobRuntimeClampJob_Execute");
            int ijobRuntimeClampChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int minimum = -2500 - length;
                int maximum = 2500 + length;
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i % 17 - 8) * 1000;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobRuntimeClampJob
                {
                    Input = input, Output = output, Min = minimum, Max = maximum, Count = length
                };
                ijobRuntimeClampKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Clamp(inputPtr[i], minimum, maximum);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"IJob runtime Clamp {i}: {outputPtr[i]} != {expected}");
                    ijobRuntimeClampChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob runtime Clamp vectorization: {ijobRuntimeClampChecks} native comparisons");
            var batchRuntimeRoundKernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdBatchRuntimeRoundJob_Execute");
            int batchRuntimeRoundChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                float* inputPtr = (float*)input.GetUnsafePtr();
                float* outputPtr = (float*)output.GetUnsafePtr();
                int digits = length % 7;
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i % 17 - 8) * 0.375f;
                    outputPtr[i] = -999f;
                }
                var job = new SimdBatchRuntimeRoundJob { Input = input, Output = output, Digits = digits };
                batchRuntimeRoundKernel(&job, 0, length);
                for (int i = 0; i < length; i++)
                {
                    float expected = MathF.Round(inputPtr[i], digits);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Batch runtime Round digits {digits} at {i}: {outputPtr[i]} != {expected}");
                    batchRuntimeRoundChecks++;
                }
            }
            Console.WriteLine($"[PASS] Batch runtime Round digits vectorization: {batchRuntimeRoundChecks} native comparisons");
            var combinedGuardKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobCombinedGuardMathJob_Execute");
            int combinedGuardChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var floats = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* valuesPtr = (int*)values.GetUnsafePtr();
                float* floatsPtr = (float*)floats.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                int digits = length % 7;
                for (int i = 0; i < length; i++)
                {
                    valuesPtr[i] = (i % 17 - 8) * 1000;
                    floatsPtr[i] = (i % 17 - 8) * 0.375f;
                    outputPtr[i] = -999999;
                }
                var job = new SimdIJobCombinedGuardMathJob
                {
                    Values = values, Floats = floats, Output = output, Digits = digits, Count = length
                };
                combinedGuardKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Abs(valuesPtr[i]) + Math.Sign(floatsPtr[i])
                        + (int)MathF.Round(floatsPtr[i], digits);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Combined guards at {i}, digits {digits}: {outputPtr[i]} != {expected}");
                    combinedGuardChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob combined Abs/Sign/runtime Round guards vectorization: {combinedGuardChecks} native comparisons");
            var runtimeRoundModeKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobRuntimeRoundDigitsModeJob_Execute");
            int runtimeRoundModeChecks = 0;
            int runtimeRoundModeIndex = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                float* inputPtr = (float*)input.GetUnsafePtr();
                float* outputPtr = (float*)output.GetUnsafePtr();
                int digits = length % 7;
                var mode = (MidpointRounding)(runtimeRoundModeIndex++ % 5);
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = (i % 17 - 8) * 0.3125f + (i % 5 == 0 ? 0.5f : 0f);
                    outputPtr[i] = -999f;
                }
                var job = new SimdIJobRuntimeRoundDigitsModeJob
                {
                    Input = input, Output = output, Digits = digits, Mode = mode, Count = length
                };
                runtimeRoundModeKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    float expected = MathF.Round(inputPtr[i], digits, mode);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"Runtime Round mode {mode} digits {digits} at {i}: {outputPtr[i]} != {expected}");
                    runtimeRoundModeChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob runtime Round digits and MidpointRounding mode vectorization: {runtimeRoundModeChecks} native comparisons");
            var floatSignKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdIJobFloatSignJob_Execute");
            int ijobFloatSignChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                float* inputPtr = (float*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 7 - 3;
                    outputPtr[i] = -999;
                }
                var job = new SimdIJobFloatSignJob { Input = input, Output = output, Count = length };
                floatSignKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Sign(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"IJob float Sign {i}: {outputPtr[i]} != {expected}");
                    ijobFloatSignChecks++;
                }
            }
            Console.WriteLine($"[PASS] IJob float Sign vectorization: {ijobFloatSignChecks} native comparisons");
            int batchDoubleSignChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<double>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                double* inputPtr = (double*)input.GetUnsafePtr();
                int* outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = i % 7 - 3;
                    outputPtr[i] = -999;
                }
                var job = new SimdBatchDoubleSignJob { Input = input, Output = output };
                RunRange(library, ref job, length, 8);
                for (int i = 0; i < length; i++)
                {
                    int expected = Math.Sign(inputPtr[i]);
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException($"Batch double Sign {i}: {outputPtr[i]} != {expected}");
                    batchDoubleSignChecks++;
                }
            }
            Console.WriteLine($"[PASS] Batch double Sign vectorization: {batchDoubleSignChecks} native comparisons");
            var simpleStructLocalKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_SimdSimpleStructLocalFieldJob_Execute");
            int simpleStructLocalChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var items = new NativeArray<CountedValue>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                var itemsPtr = (CountedValue*)items.GetUnsafePtr();
                var outputPtr = (int*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    itemsPtr[i].Count = i % 7;
                    outputPtr[i] = -999;
                }
                var job = new SimdSimpleStructLocalFieldJob { Items = items, Output = output, Count = length };
                simpleStructLocalKernel(&job);
                for (int i = 0; i < length; i++)
                {
                    int expected = i % 7 + 1;
                    if (itemsPtr[i].Count != expected || outputPtr[i] != expected)
                        throw new InvalidOperationException($"Simple struct-local {i}: {itemsPtr[i].Count}/{outputPtr[i]} != {expected}");
                    simpleStructLocalChecks++;
                }
            }
            Console.WriteLine($"[PASS] Simple struct-local field mutation vectorization: {simpleStructLocalChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine multi-path early return flow: {flowChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine guarded multi-statement scatter with early return: {guardChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine varying-bound masked scatter inside mask loop: {checks} native comparisons");
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void RunRange<T>(nint library, ref T job, int length, int chunk) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(
            library, $"SharpNative_Job_NativeTranspilerFixture_{typeof(T).Name}_Execute");
        fixed (T* context = &job)
            for (int start = 0; start < length; start += chunk)
                kernel(context, start, Math.Min(chunk, length - start));
    }
}
