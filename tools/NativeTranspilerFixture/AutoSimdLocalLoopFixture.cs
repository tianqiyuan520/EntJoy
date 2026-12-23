using System;
using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

public struct StaticIncrementAsValueFields
{
    public int Count;
    public ushort Flags;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct LocalLoopAutoSimdJob : IJob
{
    public NativeArray<float> Input, Output;
    public int Count;

    public void Execute()
    {
        Output[0] = Input[0];
        for (int i = 1; i < Count; i++) Output[i] = Input[i] * 2f + 1f;
        Output[Count - 1] += 5f;
        for (int j = 1; j < Count; j++) Output[j] += Input[j];
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NestedLocalLoopAutoSimdJob : IJob
{
    public NativeArray<float> Input, Output;
    public int Count;

    public void Execute()
    {
        float bias = 0.5f;
        {
            for (int i = 0; i < Count; i++) Output[i] = Input[i] + bias;
        }
        if (Count > 2)
        {
            for (int j = 0; j < Count; j++) Output[j] += Input[j];
        }
        else
        {
            Output[0] += 100f;
        }
    }
}

public static class AutoSimdLocalLoopStaticFixture
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void AddScaledAfterSetup(NativeArray<float> output, NativeArray<float> input, int count)
    {
        float bias = 2f;
        {
            for (int i = 0; i < count; i++) output[i] = input[i] + bias;
        }
        if (count > 0)
        {
            for (int j = 0; j < count; j++) output[j] += bias;
        }
        output[0] += bias;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void StagedBeforeReturn(NativeArray<int> output, NativeArray<int> input, int count)
    {
        for (int i = 0; i < count; i++)
        {
            output[i] = input[i] + 1;
            if (output[i] > 5) return;
            output[i] += 2;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ContinueBeforeReturn(NativeArray<int> output, NativeArray<int> input, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if ((input[i] & 1) != 0) continue;
            output[i] = input[i] + 1;
            if (output[i] > 5) return;
            output[i] += 2;
        }
    }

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

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void StructCopyBeforeReturn(NativeArray<GenericCopyValue> output, NativeArray<GenericCopyValue> input,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            output[i] = input[i];
            if (limits[i] == 5) return;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void UintBeforeReturn(NativeArray<uint> output, NativeArray<uint> input,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            output[i] = input[i] + 1u;
            if (limits[i] == 5) return;
            output[i] += 2u;
            output[i] >>= 1;
            if (output[i] > 100u) return;
            output[i] *= 3u;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void NarrowBeforeReturn(NativeArray<ushort> values, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            values[i] += 1;
            if (limits[i] == 5) return;
            values[i] >>= 1;
            values[i] += 300;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void BoolBeforeReturn(NativeArray<bool> values, NativeArray<int> input,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            values[i] = input[i] > 10;
            if (limits[i] == 5) return;
            values[i] |= input[i] < 0;
            values[i] ^= input[i] == 7;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void SwitchExprBeforeReturn(NativeArray<int> values, NativeArray<int> input,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            values[i] = input[i] switch { < 0 => -input[i], 0 => 10, > 0 and <= 5 => 20, _ => 30 };
            if (limits[i] == 5) return;
            values[i] += input[i] switch { 1 or 2 => 7, _ => 3 };
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void DoubleModBeforeReturn(NativeArray<double> values, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            values[i] += 0.5;
            if (limits[i] == 5) return;
            values[i] %= 2.25;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void TypedSwitchBeforeReturn(NativeArray<int> values, NativeArray<float> floats,
        NativeArray<double> doubles, NativeArray<bool> flags, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            floats[i] = values[i] switch { < 0 => Math.Max(values[i], -10) + 0.5f, 0 => 1.25f, > 0 and <= 5 => 2.5f, _ => 3.75f };
            doubles[i] = values[i] switch { < 0 => -values[i] * 0.25, 0 => 0.5, _ => values[i] + 0.125 };
            flags[i] = values[i] switch { < 0 => true, 0 => false, _ when values[i] > 5 => true, _ => false };
            if (limits[i] == 5) return;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static unsafe void FieldIncrementValueBeforeReturn(NativeArray<StaticIncrementAsValueFields> values,
        NativeArray<int> outputs, NativeArray<int> prefixes, NativeArray<uint> flagOutputs,
        NativeArray<int> limits, int count)
    {
        StaticIncrementAsValueFields* valuePtr = (StaticIncrementAsValueFields*)values.GetUnsafePtr();
        for (int i = 0; i < count; i++)
        {
            outputs[i] = valuePtr[i].Count++;
            if (limits[i] == 5) return;
            prefixes[i] = ++valuePtr[i].Count;
            flagOutputs[i] = valuePtr[i].Flags++;
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void SwitchPatternBeforeReturn(NativeArray<int> values, NativeArray<int> outputs,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = values[i] switch { int y and > 5 => y * 2, int y and < -5 => y - 1, int y when y == 0 => 100, _ => 0 };
            if (limits[i] == 5) return;
            outputs[i] += values[i] switch { int y when y > 100 => 1, _ => 0 };
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void SwitchSelectorBeforeReturn(NativeArray<StaticSwitchSelectorMode> modes, NativeArray<byte> bytes,
        NativeArray<bool> bools, NativeArray<int> outputs, NativeArray<int> boolOutputs, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = modes[i] switch { StaticSwitchSelectorMode.Zero => 10, StaticSwitchSelectorMode.One or StaticSwitchSelectorMode.Two => 20, StaticSwitchSelectorMode.High => 30, _ => 40 };
            outputs[i] += bytes[i] switch { 0 => 1, > 100 and <= 200 => 2, _ => 3 };
            boolOutputs[i] = bools[i] switch { true => 5, _ => 7 };
            if (limits[i] == 5) return;
            outputs[i] += modes[i] switch { StaticSwitchSelectorMode.Zero => 1, _ => 2 };
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void SwitchMathBeforeReturn(NativeArray<int> values, NativeArray<int> outputs,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = values[i] switch { < 0 => math.max(values[i], -values[i] + 7), 0 => math.max(values[i], values[i] + 4), > 0 and <= 10 => math.clamp(values[i] + 8, values[i], values[i] + 2), _ => math.min(values[i], values[i] - 5) };
            if (limits[i] == 5) return;
            outputs[i] += values[i] switch { < 0 => math.max(values[i], -values[i]) - values[i], 0 => math.max(values[i], values[i] + 1), _ => math.max(values[i], values[i] - 4) - values[i] };
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void MixedMathBeforeReturn(NativeArray<int> values, NativeArray<int> outputs,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = values[i] switch { < 0 => math.max(values[i], 10), 0 => math.clamp(values[i], 3, 7), > 0 and <= 10 => math.max(values[i], 5), _ => math.min(values[i], 100) };
            if (limits[i] == 5) return;
            outputs[i] += math.min(values[i], 50) - math.max(values[i], 5);
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ExhaustiveSwitchBeforeReturn(NativeArray<bool> flags, NativeArray<int> values,
        NativeArray<int> outputs, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = flags[i] switch { true => 5, false => 7 };
            if (limits[i] == 5) return;
            outputs[i] += values[i] switch { int y => y * 2 + 1 };
            outputs[i] += flags[i] switch { true or false => 11 };
            outputs[i] += flags[i] switch { not true => 13, not false => 17 };
            outputs[i] += values[i] switch { > 0 => 23, not > 0 => 29 };
            outputs[i] += values[i] switch { not (>= 0 and <= 10) => 43, >= 0 and <= 10 => 47 };
            outputs[i] += values[i] switch { < 0 => 53, >= 0 and <= 10 => 59, > 10 => 61 };
            outputs[i] += values[i] switch { int y and >= 0 => y + 71, int y and < 0 => 73 };
            outputs[i] += flags[i] switch { bool flagValue and true => 1, bool flagValue and not true => 0 };
            outputs[i] += values[i] switch { int x and int y and >= 0 => x + y + 81, _ => 79 };
            outputs[i] += values[i] switch { int x and int y and >= 0 => x + y + 83, int x and int y and < 0 => 89 };
            outputs[i] += values[i] switch { int y and >= 0 when true => y + 67, int y and < 0 when true => 71 };
            outputs[i] += flags[i] switch { bool flagValue and true when true => 3, bool flagValue and not true when true => 5 };
            switch (values[i])
            {
                case int x and int y and >= 0: outputs[i] += x + y + 97; break;
                case int x and int y and < 0: outputs[i] += 101; break;
            }
            int uniformMode = count;
            switch (uniformMode)
            {
                case int a and int b and > 0: outputs[i] += a + b + 103; break;
                default: outputs[i] += 107; break;
            }
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void UnsignedMathBeforeReturn(NativeArray<uint> values, NativeArray<uint> outputs,
        NativeArray<byte> bytes, NativeArray<byte> byteOutputs, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = Math.Min(values[i], 100u) + Math.Max(values[i], 20u);
            outputs[i] += values[i] switch { > 100u => Math.Clamp(values[i], 50u, 200u), > 20u => Math.Min(values[i], 80u), _ => Math.Max(values[i], 30u) };
            byteOutputs[i] = Math.Max(bytes[i], (byte)50);
            if (limits[i] == 5) return;
            outputs[i] += (uint)Math.Min(bytes[i], (byte)8);
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void NarrowSignedMathBeforeReturn(NativeArray<sbyte> sbytes, NativeArray<short> shorts,
        NativeArray<ushort> words, NativeArray<int> outputs, NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = Math.Sign(sbytes[i]) + Math.Clamp(shorts[i], (short)-100, (short)100);
            outputs[i] += Math.Sign(shorts[i]) * 2 + Math.Clamp(sbytes[i], (sbyte)-30, (sbyte)30);
            if (limits[i] == 5) return;
            outputs[i] += Math.Min(words[i], (ushort)50000) - Math.Max(words[i], (ushort)40000);
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void FloatRoundingBeforeReturn(NativeArray<float> values, NativeArray<float> outputs,
        NativeArray<int> limits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            outputs[i] = MathF.Round(values[i], 2) + MathF.Round(values[i], MidpointRounding.AwayFromZero) + MathF.Round(values[i], 1, MidpointRounding.ToZero);
            if (limits[i] == 5) return;
            outputs[i] += MathF.Floor(values[i]) + MathF.Ceiling(values[i]) + MathF.Truncate(values[i]);
        }
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CharRangeBeforeReturn(NativeArray<char> chars, NativeArray<int> outputs, int count)
    {
        for (int i = 0; i < count; i++)
            outputs[i] = chars[i] switch { >= 'a' and <= 'z' => 1, < 'a' or > 'z' => 2 };
    }

}

public enum StaticSwitchSelectorMode : byte { Zero = 0, One = 1, Two = 2, High = 255 }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct OuterLoopContextAutoSimdJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;

    public void Execute()
    {
        for (int r = 0; r < 2; r++)
        {
            for (int c = 0; c < Count; c++) Output[c] = Input[c] + r;
        }
        int rounds = 0;
        while (rounds < 2)
        {
            for (int c = 0; c < Count; c++) Output[c] += 1;
            rounds++;
        }
        int k = 0;
        do
        {
            for (int j = 0; j < Count; j++) Output[j] *= 2;
            k++;
        } while (k < 2);
    }
}

internal static unsafe class AutoSimdLocalLoopFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            var kernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_LocalLoopAutoSimdJob_Execute");
            int checks = 0;
            foreach (int count in new[] { 1, 2, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<float>(count, Allocator.Persistent);
                using var output = new NativeArray<float>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                var expected = new float[count];
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = i % 13 - 3.25f;
                    outputSpan[i] = -999f;
                    expected[i] = -999f;
                }
                expected[0] = inputSpan[0];
                for (int i = 1; i < count; i++) expected[i] = inputSpan[i] * 2f + 1f;
                expected[count - 1] += 5f;
                for (int j = 1; j < count; j++) expected[j] += inputSpan[j];

                var job = new LocalLoopAutoSimdJob { Input = input, Output = output, Count = count };
                kernel(&job);
                for (int i = 0; i < count; i++)
                {
                    if (outputSpan[i] != expected[i])
                        throw new InvalidOperationException($"local-loop AutoSIMD {count}/{i}: {outputSpan[i]} != {expected[i]}");
                    checks++;
                }
            }
            Console.WriteLine($"PASS: local-loop AutoSIMD inside a multi-statement IJob: {checks} values");

            var nestedKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_NestedLocalLoopAutoSimdJob_Execute");
            int nestedChecks = 0;
            foreach (int count in new[] { 1, 2, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<float>(count, Allocator.Persistent);
                using var output = new NativeArray<float>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                var expected = new float[count];
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = i % 11 - 2.25f;
                    outputSpan[i] = -999f;
                    expected[i] = inputSpan[i] + 0.5f;
                }
                if (count > 2)
                    for (int j = 0; j < count; j++) expected[j] += inputSpan[j];
                else
                    expected[0] += 100f;

                var job = new NestedLocalLoopAutoSimdJob { Input = input, Output = output, Count = count };
                nestedKernel(&job);
                for (int i = 0; i < count; i++)
                {
                    if (outputSpan[i] != expected[i])
                        throw new InvalidOperationException($"nested local-loop AutoSIMD {count}/{i}: {outputSpan[i]} != {expected[i]}");
                    nestedChecks++;
                }
            }
            Console.WriteLine($"PASS: nested-block/conditional local-loop AutoSIMD: {nestedChecks} values");

            var outerContextKernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_OuterLoopContextAutoSimdJob_Execute");
            int outerContextChecks = 0;
            foreach (int count in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var output = new NativeArray<int>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = i % 17 - 5;
                    outputSpan[i] = -999;
                }
                var job = new OuterLoopContextAutoSimdJob { Input = input, Output = output, Count = count };
                outerContextKernel(&job);
                for (int i = 0; i < count; i++)
                {
                    int expected = (inputSpan[i] + 3) * 4;
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException($"outer-loop context AutoSIMD {count}/{i}: {outputSpan[i]} != {expected}");
                    outerContextChecks++;
                }
            }
            Console.WriteLine($"PASS: local loops inside scalar for/while/do bodies: {outerContextChecks} values");

            var staticKernel = (delegate* unmanaged[Cdecl]<float*, int, float*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_AddScaledAfterSetup");
            int staticChecks = 0;
            foreach (int count in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<float>(count, Allocator.Persistent);
                using var output = new NativeArray<float>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = i % 7 - 1.5f;
                    outputSpan[i] = -999f;
                }
                staticKernel((float*)output.GetUnsafePtr(), count, (float*)input.GetUnsafePtr(), count, count);
                for (int i = 0; i < count; i++)
                {
                    float expected = inputSpan[i] + 2f;
                    expected += 2f;
                    if (i == 0) expected += 2f;
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException($"static local-loop AutoSIMD {count}/{i}: {outputSpan[i]} != {expected}");
                    staticChecks++;
                }
            }
            Console.WriteLine($"PASS: static method local-loop AutoSIMD: {staticChecks} values");
            var staticStagedKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_StagedBeforeReturn");
            int staticStagedChecks = 0;
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var output = new NativeArray<int>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = (i * 7 + 3) % 19 - 7;
                    outputSpan[i] = -999;
                }
                staticStagedKernel((int*)output.GetUnsafePtr(), count, (int*)input.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    int expected;
                    if (returned) expected = -999;
                    else
                    {
                        expected = inputSpan[i] + 1;
                        if (expected > 5) returned = true;
                        else expected += 2;
                    }
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException($"static staged early-return {count}/{i}: {outputSpan[i]} != {expected}");
                    staticStagedChecks++;
                }
            }
            Console.WriteLine($"PASS: static staged writes before early return: {staticStagedChecks} values");
            var staticContinueKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_ContinueBeforeReturn");
            int staticContinueChecks = 0;
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var output = new NativeArray<int>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = (i * 7 + 3) % 19 - 7;
                    outputSpan[i] = -999;
                }
                staticContinueKernel((int*)output.GetUnsafePtr(), count, (int*)input.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    int expected;
                    if (returned || (inputSpan[i] & 1) != 0) expected = -999;
                    else
                    {
                        expected = inputSpan[i] + 1;
                        if (expected > 5) returned = true;
                        else expected += 2;
                    }
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException(
                            $"static continue/early-return {count}/{i}: {outputSpan[i]} != {expected}");
                    staticContinueChecks++;
                }
            }
            Console.WriteLine($"PASS: static continue and staged early return: {staticContinueChecks} values");
            var staticMultipleReturnKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_MultipleReturnStage");
            int staticMultipleReturnChecks = 0;
            foreach (int pattern in new[] { 0, 1, 2 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var output = new NativeArray<int>(count, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < count; i++)
                {
                    inputSpan[i] = pattern == 0 ? (i % 4 == 0 ? -1 : i % 4)
                        : pattern == 1 ? (i % 4 == 2 ? 6 : 1) : i % 4;
                    outputSpan[i] = -999;
                }
                staticMultipleReturnKernel((int*)output.GetUnsafePtr(), count, (int*)input.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    int expected;
                    if (returned) expected = -999;
                    else if (inputSpan[i] < 0)
                    {
                        expected = inputSpan[i] + 1;
                        returned = true;
                    }
                    else
                    {
                        expected = inputSpan[i] + 3;
                        if (inputSpan[i] > 5) returned = true;
                        else expected += 4;
                    }
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException(
                            $"static multiple-return pattern={pattern} {count}/{i}: {outputSpan[i]} != {expected}");
                    staticMultipleReturnChecks++;
                }
            }
            Console.WriteLine($"PASS: static multiple return staged writes: {staticMultipleReturnChecks} values");
            var staticStructCopyKernel = (delegate* unmanaged[Cdecl]<GenericCopyValue*, int, GenericCopyValue*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_StructCopyBeforeReturn");
            int staticStructCopyChecks = 0;
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<GenericCopyValue>(count, Allocator.Persistent);
                using var output = new NativeArray<GenericCopyValue>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                GenericCopyValue* inputPtr = (GenericCopyValue*)input.GetUnsafePtr();
                GenericCopyValue* outputPtr = (GenericCopyValue*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    inputPtr[i] = new GenericCopyValue { A = i * 10 + 1, B = i * 10 + 2 };
                    outputPtr[i] = new GenericCopyValue { A = -999, B = -999 };
                    limitPtr[i] = i % 9;
                }
                staticStructCopyKernel((GenericCopyValue*)output.GetUnsafePtr(), count,
                    (GenericCopyValue*)input.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    GenericCopyValue expected = returned
                        ? new GenericCopyValue { A = -999, B = -999 } : inputPtr[i];
                    if (outputPtr[i].A != expected.A || outputPtr[i].B != expected.B)
                        throw new InvalidOperationException(
                            $"static struct copy {count}/{i}: ({outputPtr[i].A},{outputPtr[i].B}) != ({expected.A},{expected.B})");
                    if (!returned && limitPtr[i] == 5) returned = true;
                    staticStructCopyChecks += 2;
                }
            }
            Console.WriteLine($"PASS: static struct copy before early return: {staticStructCopyChecks} values");
            var staticUintKernel = (delegate* unmanaged[Cdecl]<uint*, int, uint*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_UintBeforeReturn");
            int staticUintChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var input = new NativeArray<uint>(count, Allocator.Persistent);
                using var output = new NativeArray<uint>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                uint* inputPtr = (uint*)input.GetUnsafePtr();
                uint* outputPtr = (uint*)output.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    inputPtr[i] = i % 6 == 0 ? 0u : i % 6 == 1 ? 1u : i % 6 == 2 ? 100u
                        : i % 6 == 3 ? 0x80000000u : i % 6 == 4 ? uint.MaxValue : 7u;
                    outputPtr[i] = 999u;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticUintKernel((uint*)output.GetUnsafePtr(), count, (uint*)input.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static uint staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticUintChecks++;
                }
            }
            Console.WriteLine($"PASS: static uint staged writes before early return: {staticUintChecks} values");
            var staticNarrowKernel = (delegate* unmanaged[Cdecl]<ushort*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_NarrowBeforeReturn");
            int staticNarrowChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<ushort>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                ushort* valuesPtr = (ushort*)values.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuesPtr[i] = i % 7 == 0 ? (ushort)0 : i % 7 == 1 ? (ushort)1 : i % 7 == 2 ? (ushort)32768
                        : i % 7 == 3 ? (ushort)65535 : i % 7 == 4 ? (ushort)65534 : i % 7 == 5 ? (ushort)40000 : (ushort)60000;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticNarrowKernel((ushort*)values.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    ushort initial = i % 7 == 0 ? (ushort)0 : i % 7 == 1 ? (ushort)1 : i % 7 == 2 ? (ushort)32768
                        : i % 7 == 3 ? (ushort)65535 : i % 7 == 4 ? (ushort)65534 : i % 7 == 5 ? (ushort)40000 : (ushort)60000;
                    ushort expected = initial;
                    if (!returned)
                    {
                        ushort value = unchecked((ushort)(initial + 1));
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else
                        {
                            value >>= 1;
                            expected = unchecked((ushort)(value + 300));
                        }
                    }
                    if (valuesPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"static narrow staged offset={offset} {count}/{i}: {valuesPtr[i]} != {expected}");
                    staticNarrowChecks++;
                }
            }
            Console.WriteLine($"PASS: static narrow integer staged writes before early return: {staticNarrowChecks} values");
            var staticBoolKernel = (delegate* unmanaged[Cdecl]<bool*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_BoolBeforeReturn");
            int staticBoolChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<bool>(count, Allocator.Persistent);
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                bool* valuesPtr = (bool*)values.GetUnsafePtr();
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    inputPtr[i] = i % 9 == 0 ? -5 : i % 9 == 1 ? 0 : i % 9 == 2 ? 3 : i % 9 == 3 ? 7
                        : i % 9 == 4 ? 10 : i % 9 == 5 ? 11 : i % 9 == 6 ? 42 : i % 9 == 7 ? -1 : 100;
                    valuesPtr[i] = i % 3 == 0;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticBoolKernel((bool*)values.GetUnsafePtr(), count, (int*)input.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            result ^= value == 7;
                            expected = result;
                        }
                    }
                    if (valuesPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"static bool staged offset={offset} {count}/{i}: {valuesPtr[i]} != {expected}");
                    staticBoolChecks++;
                }
            }
            Console.WriteLine($"PASS: static bool staged writes before early return: {staticBoolChecks} values");
            var staticSwitchExprKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_SwitchExprBeforeReturn");
            int staticSwitchExprChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var input = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                int* valuesPtr = (int*)values.GetUnsafePtr();
                int* inputPtr = (int*)input.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    inputPtr[i] = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                        : i % 8 == 4 ? 2 : i % 8 == 5 ? 5 : i % 8 == 6 ? 6 : 100;
                    valuesPtr[i] = 999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticSwitchExprKernel((int*)values.GetUnsafePtr(), count, (int*)input.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                    if (valuesPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"static switch expression staged offset={offset} {count}/{i}: {valuesPtr[i]} != {expected}");
                    staticSwitchExprChecks++;
                }
            }
            Console.WriteLine($"PASS: static switch expression staged semantics: {staticSwitchExprChecks} values");
            var staticDoubleModKernel = (delegate* unmanaged[Cdecl]<double*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_DoubleModBeforeReturn");
            int staticDoubleModChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<double>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                double* valuesPtr = (double*)values.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuesPtr[i] = i % 7 == 0 ? -5.5 : i % 7 == 1 ? -2.25 : i % 7 == 2 ? 0.0 : i % 7 == 3 ? 0.5
                        : i % 7 == 4 ? 2.25 : i % 7 == 5 ? 5.75 : 10.0;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticDoubleModKernel((double*)values.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    double initial = i % 7 == 0 ? -5.5 : i % 7 == 1 ? -2.25 : i % 7 == 2 ? 0.0 : i % 7 == 3 ? 0.5
                        : i % 7 == 4 ? 2.25 : i % 7 == 5 ? 5.75 : 10.0;
                    double expected = initial;
                    if (!returned)
                    {
                        double value = initial + 0.5;
                        if (limitPtr[i] == 5)
                        {
                            expected = value;
                            returned = true;
                        }
                        else expected = value % 2.25;
                    }
                    if (Math.Abs(valuesPtr[i] - expected) > 1e-12)
                        throw new InvalidOperationException(
                            $"static double mod staged offset={offset} {count}/{i}: {valuesPtr[i]} != {expected}");
                    staticDoubleModChecks++;
                }
            }
            Console.WriteLine($"PASS: static double modulo staged writes: {staticDoubleModChecks} values");
            var staticTypedSwitchKernel = (delegate* unmanaged[Cdecl]<int*, int, float*, int, double*, int, bool*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_TypedSwitchBeforeReturn");
            int staticTypedSwitchChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var floats = new NativeArray<float>(count, Allocator.Persistent);
                using var doubles = new NativeArray<double>(count, Allocator.Persistent);
                using var flags = new NativeArray<bool>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                float* floatPtr = (float*)floats.GetUnsafePtr();
                double* doublePtr = (double*)doubles.GetUnsafePtr();
                bool* flagPtr = (bool*)flags.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                        : i % 8 == 4 ? 5 : i % 8 == 5 ? 6 : i % 8 == 6 ? 100 : -10;
                    floatPtr[i] = -321f;
                    doublePtr[i] = -654.0;
                    flagPtr[i] = i % 2 == 0;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticTypedSwitchKernel((int*)values.GetUnsafePtr(), count, (float*)floats.GetUnsafePtr(), count,
                    (double*)doubles.GetUnsafePtr(), count, (bool*)flags.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    float expectedFloat = -321f;
                    double expectedDouble = -654.0;
                    bool expectedFlag = i % 2 == 0;
                    if (!returned)
                    {
                        int v = i % 8 == 0 ? -5 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 1
                            : i % 8 == 4 ? 5 : i % 8 == 5 ? 6 : i % 8 == 6 ? 100 : -10;
                        expectedFloat = v < 0 ? Math.Max(v, -10) + 0.5f : v == 0 ? 1.25f : v <= 5 ? 2.5f : 3.75f;
                        expectedDouble = v < 0 ? -v * 0.25 : v == 0 ? 0.5 : v + 0.125;
                        expectedFlag = v < 0 ? true : v == 0 ? false : v > 5 ? true : false;
                        if (limitPtr[i] == 5) returned = true;
                    }
                    if (Math.Abs(floatPtr[i] - expectedFloat) > 1e-6f
                        || Math.Abs(doublePtr[i] - expectedDouble) > 1e-12 || flagPtr[i] != expectedFlag)
                        throw new InvalidOperationException(
                            $"static typed switch expression staged offset={offset} {count}/{i}: float={floatPtr[i]} double={doublePtr[i]} bool={flagPtr[i]}");
                    staticTypedSwitchChecks += 3;
                }
            }
            Console.WriteLine($"PASS: static typed switch expressions and pure math: {staticTypedSwitchChecks} values");
            var staticFieldIncrementKernel = (delegate* unmanaged[Cdecl]<StaticIncrementAsValueFields*, int, int*, int, int*, int, uint*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_FieldIncrementValueBeforeReturn");
            int staticFieldIncrementChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<StaticIncrementAsValueFields>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var prefixes = new NativeArray<int>(count, Allocator.Persistent);
                using var flagOutputs = new NativeArray<uint>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                StaticIncrementAsValueFields* valuePtr = (StaticIncrementAsValueFields*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* prefixPtr = (int*)prefixes.GetUnsafePtr();
                uint* flagOutputPtr = (uint*)flagOutputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = new StaticIncrementAsValueFields
                    {
                        Count = i % 7 == 0 ? -3 : i % 7 == 1 ? 4 : i % 7 == 2 ? 5 : i % 7 == 3 ? 6
                            : i % 7 == 4 ? 0 : i % 7 == 5 ? -1 : 100,
                        Flags = unchecked((ushort)(65000 + i * 300))
                    };
                    outputPtr[i] = -999;
                    prefixPtr[i] = -999;
                    flagOutputPtr[i] = 999999u;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticFieldIncrementKernel((StaticIncrementAsValueFields*)values.GetUnsafePtr(), count,
                    (int*)outputs.GetUnsafePtr(), count, (int*)prefixes.GetUnsafePtr(), count,
                    (uint*)flagOutputs.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    int initialCount = i % 7 == 0 ? -3 : i % 7 == 1 ? 4 : i % 7 == 2 ? 5 : i % 7 == 3 ? 6
                        : i % 7 == 4 ? 0 : i % 7 == 5 ? -1 : 100;
                    ushort initialFlags = unchecked((ushort)(65000 + i * 300));
                    int expectedCount = initialCount;
                    ushort expectedFlags = initialFlags;
                    int expectedOutput = -999, expectedPrefix = -999;
                    uint expectedFlagOutput = 999999u;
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
                        }
                    }
                    if (outputPtr[i] != expectedOutput || prefixPtr[i] != expectedPrefix
                        || flagOutputPtr[i] != expectedFlagOutput || valuePtr[i].Count != expectedCount
                        || valuePtr[i].Flags != expectedFlags)
                        throw new InvalidOperationException(
                            $"static field increment as value offset={offset} {count}/{i}: out={outputPtr[i]}/{prefixPtr[i]}/{flagOutputPtr[i]} value=({valuePtr[i].Count},{valuePtr[i].Flags})");
                    staticFieldIncrementChecks += 5;
                }
            }
            Console.WriteLine($"PASS: static field increment as value staged writes: {staticFieldIncrementChecks} values");
            var staticSwitchPatternKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_SwitchPatternBeforeReturn");
            int staticSwitchPatternChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = i % 11 == 0 ? -10 : i % 11 == 1 ? -6 : i % 11 == 2 ? -5 : i % 11 == 3 ? -1
                        : i % 11 == 4 ? 0 : i % 11 == 5 ? 1 : i % 11 == 6 ? 5 : i % 11 == 7 ? 6
                        : i % 11 == 8 ? 100 : i % 11 == 9 ? 101 : 20;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticSwitchPatternKernel((int*)values.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static switch pattern staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticSwitchPatternChecks++;
                }
            }
            Console.WriteLine($"PASS: static switch expression declaration patterns: {staticSwitchPatternChecks} values");
            var staticSwitchSelectorKernel = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, bool*, int, int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_SwitchSelectorBeforeReturn");
            int staticSwitchSelectorChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var modes = new NativeArray<StaticSwitchSelectorMode>(count, Allocator.Persistent);
                using var bytes = new NativeArray<byte>(count, Allocator.Persistent);
                using var bools = new NativeArray<bool>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var boolOutputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                byte* modePtr = (byte*)modes.GetUnsafePtr();
                byte* bytePtr = (byte*)bytes.GetUnsafePtr();
                bool* boolPtr = (bool*)bools.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* boolOutputPtr = (int*)boolOutputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    modePtr[i] = (byte)(i % 5 == 0 ? 0 : i % 5 == 1 ? 1 : i % 5 == 2 ? 2 : i % 5 == 3 ? 255 : 3);
                    bytePtr[i] = i % 6 == 0 ? (byte)0 : i % 6 == 1 ? (byte)150 : i % 6 == 2 ? (byte)50
                        : i % 6 == 3 ? (byte)200 : i % 6 == 4 ? (byte)101 : (byte)250;
                    boolPtr[i] = i % 3 == 0;
                    outputPtr[i] = -999;
                    boolOutputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticSwitchSelectorKernel((byte*)modes.GetUnsafePtr(), count, (byte*)bytes.GetUnsafePtr(), count,
                    (bool*)bools.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count,
                    (int*)boolOutputs.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    int expectedOutput = -999, expectedBoolOutput = -999;
                    if (!returned)
                    {
                        byte mode = (byte)(i % 5 == 0 ? 0 : i % 5 == 1 ? 1 : i % 5 == 2 ? 2 : i % 5 == 3 ? 255 : 3);
                        byte b = i % 6 == 0 ? (byte)0 : i % 6 == 1 ? (byte)150 : i % 6 == 2 ? (byte)50
                            : i % 6 == 3 ? (byte)200 : i % 6 == 4 ? (byte)101 : (byte)250;
                        int modeValue = mode == 0 ? 10 : mode == 1 || mode == 2 ? 20 : mode == 255 ? 30 : 40;
                        int byteValue = b == 0 ? 1 : b > 100 && b <= 200 ? 2 : 3;
                        expectedOutput = modeValue + byteValue;
                        expectedBoolOutput = i % 3 == 0 ? 5 : 7;
                        if (limitPtr[i] == 5) returned = true;
                        else expectedOutput += mode == 0 ? 1 : 2;
                    }
                    if (outputPtr[i] != expectedOutput || boolOutputPtr[i] != expectedBoolOutput)
                        throw new InvalidOperationException(
                            $"static switch selector staged offset={offset} {count}/{i}: out={outputPtr[i]}/{boolOutputPtr[i]} != {expectedOutput}/{expectedBoolOutput}");
                    staticSwitchSelectorChecks += 2;
                }
            }
            Console.WriteLine($"PASS: static switch selectors: {staticSwitchSelectorChecks} values");
            var staticSwitchMathKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_SwitchMathBeforeReturn");
            int staticSwitchMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = i % 7 == 0 ? -10 : i % 7 == 1 ? -5 : i % 7 == 2 ? 0 : i % 7 == 3 ? 3
                        : i % 7 == 4 ? 6 : i % 7 == 5 ? 20 : 100;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticSwitchMathKernel((int*)values.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static switch math staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticSwitchMathChecks++;
                }
            }
            Console.WriteLine($"PASS: static EntJoy math switch arms: {staticSwitchMathChecks} values");
            var staticMixedMathKernel = (delegate* unmanaged[Cdecl]<int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_MixedMathBeforeReturn");
            int staticMixedMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = i % 10 == 0 ? -10 : i % 10 == 1 ? -5 : i % 10 == 2 ? 0 : i % 10 == 3 ? 3
                        : i % 10 == 4 ? 6 : i % 10 == 5 ? 10 : i % 10 == 6 ? 20 : i % 10 == 7 ? 60
                        : i % 10 == 8 ? 100 : 150;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticMixedMathKernel((int*)values.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static mixed math staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticMixedMathChecks++;
                }
            }
            Console.WriteLine($"PASS: static mixed EntJoy math broadcast: {staticMixedMathChecks} values");
            var staticExhaustiveSwitchKernel = (delegate* unmanaged[Cdecl]<bool*, int, int*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_ExhaustiveSwitchBeforeReturn");
            int staticExhaustiveSwitchChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var flags = new NativeArray<bool>(count, Allocator.Persistent);
                using var values = new NativeArray<int>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                bool* flagPtr = (bool*)flags.GetUnsafePtr();
                int* valuePtr = (int*)values.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    flagPtr[i] = i % 3 == 0;
                    valuePtr[i] = i % 8 == 0 ? -3 : i % 8 == 1 ? -1 : i % 8 == 2 ? 0 : i % 8 == 3 ? 2
                        : i % 8 == 4 ? 7 : i % 8 == 5 ? 10 : i % 8 == 6 ? 20 : 150;
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticExhaustiveSwitchKernel((bool*)flags.GetUnsafePtr(), count, (int*)values.GetUnsafePtr(), count,
                    (int*)outputs.GetUnsafePtr(), count, (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            expected += v >= 0 ? v + v + 97 : 101;
                            expected += count > 0 ? count + count + 103 : 107;
                        }
                    }
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"static exhaustive switch staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticExhaustiveSwitchChecks++;
                }
            }
            Console.WriteLine($"PASS: static exhaustive bool/declaration switches without discard: {staticExhaustiveSwitchChecks} values");
            var staticUnsignedMathKernel = (delegate* unmanaged[Cdecl]<uint*, int, uint*, int, byte*, int, byte*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_UnsignedMathBeforeReturn");
            uint[] unsignedValues = { 0u, 10u, 19u, 20u, 21u, 50u, 80u, 100u, 101u, 250u, 2147483650u, 3000000000u };
            byte[] unsignedBytes = { 0, 7, 8, 9, 49, 50, 51, 127, 128, 200, 254, 255 };
            int staticUnsignedMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<uint>(count, Allocator.Persistent);
                using var outputs = new NativeArray<uint>(count, Allocator.Persistent);
                using var bytes = new NativeArray<byte>(count, Allocator.Persistent);
                using var byteOutputs = new NativeArray<byte>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                uint* valuePtr = (uint*)values.GetUnsafePtr();
                uint* outputPtr = (uint*)outputs.GetUnsafePtr();
                byte* bytePtr = (byte*)bytes.GetUnsafePtr();
                byte* byteOutputPtr = (byte*)byteOutputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = unsignedValues[i % 12];
                    bytePtr[i] = unsignedBytes[i % 12];
                    outputPtr[i] = uint.MaxValue;
                    byteOutputPtr[i] = byte.MaxValue;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticUnsignedMathKernel((uint*)values.GetUnsafePtr(), count, (uint*)outputs.GetUnsafePtr(), count,
                    (byte*)bytes.GetUnsafePtr(), count, (byte*)byteOutputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
                {
                    uint expectedOutput = uint.MaxValue;
                    byte expectedByteOutput = byte.MaxValue;
                    if (!returned)
                    {
                        int pattern = i % 12;
                        uint v = unsignedValues[pattern];
                        byte b = unsignedBytes[pattern];
                        expectedOutput = Math.Min(v, 100u) + Math.Max(v, 20u);
                        expectedOutput += v > 100u ? Math.Clamp(v, 50u, 200u)
                            : v > 20u ? Math.Min(v, 80u) : Math.Max(v, 30u);
                        expectedByteOutput = Math.Max(b, (byte)50);
                        if (limitPtr[i] == 5) returned = true;
                        else expectedOutput += (uint)Math.Min(b, (byte)8);
                    }
                    if (outputPtr[i] != expectedOutput || byteOutputPtr[i] != expectedByteOutput)
                        throw new InvalidOperationException(
                            $"static unsigned math staged offset={offset} {count}/{i}: out={outputPtr[i]}/{byteOutputPtr[i]} != {expectedOutput}/{expectedByteOutput}");
                    staticUnsignedMathChecks += 2;
                }
            }
            Console.WriteLine($"PASS: static unsigned/narrow System.Math Min/Max/Clamp: {staticUnsignedMathChecks} values");
            var staticNarrowSignedMathKernel = (delegate* unmanaged[Cdecl]<sbyte*, int, short*, int, ushort*, int, int*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_NarrowSignedMathBeforeReturn");
            sbyte[] signedMathSbytes = { -128, -30, -1, 0, 1, 30, 127, -100 };
            short[] signedMathShorts = { -300, -100, -1, 0, 1, 100, 300, 32767 };
            ushort[] signedMathWords = { 0, 100, 39999, 40000, 40001, 50000, 50001, 65535 };
            int staticNarrowSignedMathChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var sbytes = new NativeArray<sbyte>(count, Allocator.Persistent);
                using var shorts = new NativeArray<short>(count, Allocator.Persistent);
                using var words = new NativeArray<ushort>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                sbyte* sbytePtr = (sbyte*)sbytes.GetUnsafePtr();
                short* shortPtr = (short*)shorts.GetUnsafePtr();
                ushort* wordPtr = (ushort*)words.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    sbytePtr[i] = signedMathSbytes[i % 8];
                    shortPtr[i] = signedMathShorts[i % 8];
                    wordPtr[i] = signedMathWords[i % 8];
                    outputPtr[i] = -999;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticNarrowSignedMathKernel((sbyte*)sbytes.GetUnsafePtr(), count, (short*)shorts.GetUnsafePtr(), count,
                    (ushort*)words.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static narrow signed math staged offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticNarrowSignedMathChecks++;
                }
            }
            Console.WriteLine($"PASS: static narrow signed Math.Sign/Clamp/Min/Max: {staticNarrowSignedMathChecks} values");
            var staticFloatRoundingKernel = (delegate* unmanaged[Cdecl]<float*, int, float*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_FloatRoundingBeforeReturn");
            float[] floatRoundingPattern = { 0f, 0.125f, 0.375f, 0.625f, 1.25f, 1.5f, 2.5f, 3.5f,
                -0.125f, -0.375f, 12.25f, -12.5f, 99.75f, -99.125f, 123.5f, -123.5f };
            int staticFloatRoundingChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var values = new NativeArray<float>(count, Allocator.Persistent);
                using var outputs = new NativeArray<float>(count, Allocator.Persistent);
                using var limits = new NativeArray<int>(count, Allocator.Persistent);
                float* valuePtr = (float*)values.GetUnsafePtr();
                float* outputPtr = (float*)outputs.GetUnsafePtr();
                int* limitPtr = (int*)limits.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    valuePtr[i] = floatRoundingPattern[i % 16];
                    outputPtr[i] = -999f;
                    limitPtr[i] = (i + offset) % 9;
                }
                staticFloatRoundingKernel((float*)values.GetUnsafePtr(), count, (float*)outputs.GetUnsafePtr(), count,
                    (int*)limits.GetUnsafePtr(), count, count);
                bool returned = false;
                for (int i = 0; i < count; i++)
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
                            $"static float rounding staged offset={offset} {count}/{i}: {outputPtr[i]:R} != {expected:R}");
                    staticFloatRoundingChecks++;
                }
            }
            Console.WriteLine($"PASS: static float Round(digits/mode) + Floor/Ceiling/Truncate: {staticFloatRoundingChecks} values");
            var staticCharRangeKernel = (delegate* unmanaged[Cdecl]<char*, int, int*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_NativeTranspilerFixture_AutoSimdLocalLoopStaticFixture_CharRangeBeforeReturn");
            char[] charRangePattern = { '\0', '\u0001', 'A', 'Z', '`', 'a', 'm', 'z', '{', '\u00ff', '\u4e2d', '\uffff' };
            int staticCharRangeChecks = 0;
            foreach (int offset in new[] { 0, 1 })
            foreach (int count in new[] { 1, 7, 8, 9, 17, 33, 127 })
            {
                using var chars = new NativeArray<char>(count, Allocator.Persistent);
                using var outputs = new NativeArray<int>(count, Allocator.Persistent);
                char* charPtr = (char*)chars.GetUnsafePtr();
                int* outputPtr = (int*)outputs.GetUnsafePtr();
                for (int i = 0; i < count; i++)
                {
                    charPtr[i] = charRangePattern[(i + offset) % 12];
                    outputPtr[i] = -999;
                }
                staticCharRangeKernel((char*)chars.GetUnsafePtr(), count, (int*)outputs.GetUnsafePtr(), count, count);
                for (int i = 0; i < count; i++)
                {
                    char c = charRangePattern[(i + offset) % 12];
                    int expected = c >= 'a' && c <= 'z' ? 1 : 2;
                    if (outputPtr[i] != expected)
                        throw new InvalidOperationException(
                            $"static char ordered range offset={offset} {count}/{i}: {outputPtr[i]} != {expected}");
                    staticCharRangeChecks++;
                }
            }
            Console.WriteLine($"PASS: static char ordered range switch: {staticCharRangeChecks} values");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}
