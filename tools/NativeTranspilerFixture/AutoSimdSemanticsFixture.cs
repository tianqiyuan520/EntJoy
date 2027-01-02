using System.Runtime.InteropServices;
using System.Linq;
using System.Reflection;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdUintFloatJob : IJobParallelFor
{
    public NativeArray<uint> Input;
    public NativeArray<float> Output;
    public void Execute(int index) { Output[index] = Input[index] * 0.5f; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdLogicalShiftJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = Input[index] >>> 1; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdAliasLocalJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        var alias = Output;
        alias[index] += 1;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdCrossFieldAliasJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index + 1] = Input[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdOverlapWriteJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = index;
        Output[index + 1] = 1000 + index;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMixedCompareJob : IJobParallelFor
{
    public NativeArray<uint> Input;
    public NativeArray<int> Other;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = Input[index] == Other[index] ? 1 : 0; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMaskedUintJob : IJobParallelFor
{
    public NativeArray<uint> Flags;
    public NativeArray<uint> Output;
    public void Execute(int index)
    {
        if (Flags[index] != 0) Output[index] = 7u;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdShadowIndexJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int slot)
    {
        int index = slot + 1;
        Output[slot] = Input[index];
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdSameViewJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = Input[index] + 1; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdFloatRemainderJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<float> Divisor;
    public NativeArray<float> Output;
    public void Execute(int index) { Output[index] = Input[index] % Divisor[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdUintVariableShiftJob : IJobParallelFor
{
    public NativeArray<uint> Input;
    public NativeArray<int> Shift;
    public NativeArray<uint> Output;
    public void Execute(int index) { Output[index] = Input[index] >> Shift[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdUniformLeftRemainderJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = 100 % Input[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdUniformLeftShiftJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = 1 << Input[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMixedAddJob : IJobParallelFor
{
    public NativeArray<uint> Input;
    public NativeArray<int> Other;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = (int)(Input[index] + Other[index]); }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMixedDivideJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<uint> Other;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = (int)(Input[index] / Other[index]); }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMixedRemainderJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<uint> Other;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = (int)(Input[index] % Other[index]); }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdMaskedEmptyGatherJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Gate;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = Gate[index] != 0 ? Input[index % 3] : 0; }
}

public struct AutoSimdChunkDivisionValue : IComponentData
{
    public int Id;
    public int Divisor;
    public int Quotient;
    public int Remainder;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdChunkMaskedDivisionJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<AutoSimdChunkDivisionValue>();
        for (int i = 0; i < values.Length; i++)
        {
            values[i].Quotient = values[i].Divisor != 0 ? 100 / values[i].Divisor : 0;
            values[i].Remainder = values[i].Divisor != 0 ? 100 % values[i].Divisor : 0;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdLongLocalJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<long> Output;
    public long Offset;
    public void Execute(int index)
    {
        long value = Input[index];
        value = value * 3L + Offset;
        Output[index] = value;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdLongFieldJob : IJobParallelFor
{
    public long Limit;
    public NativeArray<int> Input;
    public NativeArray<long> Output;
    public void Execute(int index) { Output[index] = Limit + Input[index]; }
}

internal static unsafe class AutoSimdSemanticsFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            RunUintFloat(library);
            RunLogicalShift(library);
            RunAliasLocal(library);
            RunCrossFieldAlias(library);
            RunOverlapWrite(library);
            RunMixedCompare(library);
            RunMaskedUint(library);
            RunShadowIndex(library);
            RunSameView(library);
            RunFloatRemainder(library);
            RunUintVariableShift(library);
            RunUniformLeftRemainder(library);
            RunUniformLeftShift(library);
            RunMixedAdd(library);
            RunMixedDivide(library);
            RunMixedRemainder(library);
            RunMaskedEmptyGather(library);
            RunChunkMaskedDivision();
            RunLongFallbacks(library);
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void RunUintFloat(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdUintFloatJob_Execute");
        uint[] inputs = { 0u, 1u, 3000000000u, uint.MaxValue, 0x80000000u, 1234567890u };
        using var input = new NativeArray<uint>(inputs.Length, Allocator.Persistent);
        using var output = new NativeArray<float>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < inputs.Length; i++) inputSpan[i] = inputs[i];
        var job = new AutoSimdUintFloatJob { Input = input, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            float expected = inputs[i] * 0.5f;
            if (BitConverter.SingleToInt32Bits(output[i]) != BitConverter.SingleToInt32Bits(expected))
                throw new InvalidOperationException($"uint->float {inputs[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD uint to float uses unsigned conversion");
    }

    private static void RunLogicalShift(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdLogicalShiftJob_Execute");
        int[] inputs = { 0, 1, -1, int.MinValue, int.MaxValue, -2, 0x55555555, unchecked((int)0xAAAAAAAA) };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < inputs.Length; i++) inputSpan[i] = inputs[i];
        var job = new AutoSimdLogicalShiftJob { Input = input, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = unchecked((int)((uint)inputs[i] >> 1));
            if (output[i] != expected)
                throw new InvalidOperationException($"logical shift {inputs[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD >>> uses logical shift");
    }

    private static void RunAliasLocal(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdAliasLocalJob_Execute");
        using var output = new NativeArray<int>(33, Allocator.Persistent);
        var outputSpan = output.AsSpan();
        for (int i = 0; i < output.Length; i++) outputSpan[i] = i * 3;
        var job = new AutoSimdAliasLocalJob { Output = output };
        kernel(&job, 0, output.Length);
        for (int i = 0; i < output.Length; i++)
            if (output[i] != i * 3 + 1)
                throw new InvalidOperationException($"local alias fallback at {i}: {output[i]} != {i * 3 + 1}");
        Console.WriteLine("PASS: AutoSIMD local array alias falls back to a complete scalar loop");
    }

    private static void RunCrossFieldAlias(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdCrossFieldAliasJob_Execute");
        int[] lengths = { 2, 7, 8, 9, 33 };
        foreach (int length in lengths)
        {
            using var input = new NativeArray<int>(length, Allocator.Persistent);
            using var output = new NativeArray<int>(length, Allocator.Persistent);
            var inputSpan = input.AsSpan();
            for (int i = 0; i < length; i++) inputSpan[i] = 100 + i;
            output.AsSpan().Fill(-1);
            var job = new AutoSimdCrossFieldAliasJob { Input = input, Output = output };
            kernel(&job, 0, length - 1);
            for (int i = 1; i < length; i++)
                if (output[i] != 100 + i - 1)
                    throw new InvalidOperationException($"distinct alias guard {length}/{i}: {output[i]}");

            for (int i = 0; i < length; i++) inputSpan[i] = 100 + i;
            var same = new AutoSimdCrossFieldAliasJob { Input = input, Output = input };
            kernel(&same, 0, length - 1);
            for (int i = 1; i < length; i++)
                if (input[i] != 100)
                    throw new InvalidOperationException($"same-array alias fallback {length}/{i}: {input[i]}");
        }
        Console.WriteLine("PASS: AutoSIMD cross-field alias guard and scalar fallback preserve semantics");
    }

    private static void RunOverlapWrite(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdOverlapWriteJob_Execute");
        foreach (int length in new[] { 2, 7, 8, 9, 33 })
        {
            using var output = new NativeArray<int>(length, Allocator.Persistent);
            using var expected = new NativeArray<int>(length, Allocator.Persistent);
            var expectedSpan = expected.AsSpan();
            for (int i = 0; i < length - 1; i++)
            {
                expectedSpan[i] = i;
                expectedSpan[i + 1] = 1000 + i;
            }
            var job = new AutoSimdOverlapWriteJob { Output = output };
            kernel(&job, 0, length - 1);
            for (int i = 0; i < length; i++)
                if (output[i] != expected[i])
                    throw new InvalidOperationException($"overlapping write fallback {length}/{i}: {output[i]} != {expected[i]}");
        }
        Console.WriteLine("PASS: AutoSIMD overlapping writes fall back to scalar order");
    }

    private static void RunMixedCompare(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMixedCompareJob_Execute");
        uint[] inputs = { 0u, 1u, 0xFFFFFFFFu, 0x80000000u, 5u, 123456u };
        int[] others = { 0, 1, -1, int.MinValue, 6, 123456 };
        using var input = new NativeArray<uint>(inputs.Length, Allocator.Persistent);
        using var other = new NativeArray<int>(others.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var otherSpan = other.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; otherSpan[i] = others[i]; }
        var job = new AutoSimdMixedCompareJob { Input = input, Other = other, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = (long)inputs[i] == others[i] ? 1 : 0;
            if (output[i] != expected)
                throw new InvalidOperationException($"mixed compare {inputs[i]}/{others[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD mixed uint/int comparison falls back to 64-bit scalar semantics");
    }

    private static void RunMaskedUint(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMaskedUintJob_Execute");
        uint[] flags = { 0u, 1u, 0u, 0x80000000u, uint.MaxValue, 2u, 0u, 4u, 0u };
        using var flagsArray = new NativeArray<uint>(flags.Length, Allocator.Persistent);
        using var output = new NativeArray<uint>(flags.Length, Allocator.Persistent);
        var flagsSpan = flagsArray.AsSpan();
        for (int i = 0; i < flags.Length; i++) flagsSpan[i] = flags[i];
        var job = new AutoSimdMaskedUintJob { Flags = flagsArray, Output = output };
        kernel(&job, 0, flags.Length);
        for (int i = 0; i < flags.Length; i++)
        {
            uint expected = flags[i] != 0 ? 7u : 0u;
            if (output[i] != expected)
                throw new InvalidOperationException($"masked uint {i}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD masked uint store uses the int register representation");
    }

    private static void RunShadowIndex(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdShadowIndexJob_Execute");
        using var input = new NativeArray<int>(65, Allocator.Persistent);
        using var output = new NativeArray<int>(64, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < input.Length; i++) inputSpan[i] = i * 7;
        var job = new AutoSimdShadowIndexJob { Input = input, Output = output };
        kernel(&job, 0, output.Length);
        for (int i = 0; i < output.Length; i++)
            if (output[i] != (i + 1) * 7)
                throw new InvalidOperationException($"shadowed index {i}: {output[i]}");
        Console.WriteLine("PASS: AutoSIMD custom index parameter survives local shadowing");
    }

    private static void RunSameView(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdSameViewJob_Execute");
        using var values = new NativeArray<int>(64, Allocator.Persistent);
        var valuesSpan = values.AsSpan();
        for (int i = 0; i < values.Length; i++) valuesSpan[i] = i;
        var job = new AutoSimdSameViewJob { Input = values, Output = values };
        kernel(&job, 0, values.Length);
        for (int i = 0; i < values.Length; i++)
            if (values[i] != i + 1)
                throw new InvalidOperationException($"same-view guard {i}: {values[i]}");
        Console.WriteLine("PASS: AutoSIMD same-index same-view guard preserves in-place updates");
    }

    private static void RunFloatRemainder(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdFloatRemainderJob_Execute");
        float[] inputs = { -7.5f, 7.5f, 0f, -3.25f, 3.25f, 100f, -100f };
        float[] divisors = { 2f, -2f, 1.5f, 1.5f, -1.5f, 7.25f, 7.25f };
        using var input = new NativeArray<float>(inputs.Length, Allocator.Persistent);
        using var divisor = new NativeArray<float>(divisors.Length, Allocator.Persistent);
        using var output = new NativeArray<float>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var divisorSpan = divisor.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; divisorSpan[i] = divisors[i]; }
        var job = new AutoSimdFloatRemainderJob { Input = input, Divisor = divisor, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            float expected = inputs[i] % divisors[i];
            if (BitConverter.SingleToInt32Bits(output[i]) != BitConverter.SingleToInt32Bits(expected))
                throw new InvalidOperationException($"float remainder {inputs[i]}/{divisors[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD float remainder uses fmod vector semantics");
    }

    private static void RunUintVariableShift(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdUintVariableShiftJob_Execute");
        uint[] inputs = { 0u, 1u, 0x80000000u, 0xFFFFFFFFu, 0xDEADBEEFu, 123456789u, 7u, 0xAAAAAAAAu, 0x55555555u };
        int[] shifts = { 0, 1, 7, 16, 31, 32, 33, -1, 5 };
        using var input = new NativeArray<uint>(inputs.Length, Allocator.Persistent);
        using var shift = new NativeArray<int>(shifts.Length, Allocator.Persistent);
        using var output = new NativeArray<uint>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var shiftSpan = shift.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; shiftSpan[i] = shifts[i]; }
        var job = new AutoSimdUintVariableShiftJob { Input = input, Shift = shift, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            uint expected = inputs[i] >> shifts[i];
            if (output[i] != expected)
                throw new InvalidOperationException($"uint variable shift {inputs[i]} >> {shifts[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD uint variable right shift is logical");
    }

    private static void RunUniformLeftRemainder(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdUniformLeftRemainderJob_Execute");
        int[] inputs = { 1, 2, 3, 7, -7, 100, -100, int.MaxValue, int.MinValue };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < inputs.Length; i++) inputSpan[i] = inputs[i];
        var job = new AutoSimdUniformLeftRemainderJob { Input = input, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = 100 % inputs[i];
            if (output[i] != expected)
                throw new InvalidOperationException($"uniform left remainder {inputs[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD uniform left remainder broadcasts the dividend");
    }

    private static void RunUniformLeftShift(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdUniformLeftShiftJob_Execute");
        int[] inputs = { 0, 1, 5, 30, 31, 32, 33, -1 };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < inputs.Length; i++) inputSpan[i] = inputs[i];
        var job = new AutoSimdUniformLeftShiftJob { Input = input, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = 1 << inputs[i];
            if (output[i] != expected)
                throw new InvalidOperationException($"uniform left shift {inputs[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD uniform left shift broadcasts the left operand");
    }

    private static void RunMixedAdd(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMixedAddJob_Execute");
        uint[] inputs = { 0u, 1u, uint.MaxValue, 0x80000000u, 5u, 123456789u, 0xFFFFFFFEu };
        int[] others = { 0, 1, 1, -1, -10, -123456789, -2 };
        using var input = new NativeArray<uint>(inputs.Length, Allocator.Persistent);
        using var other = new NativeArray<int>(others.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var otherSpan = other.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; otherSpan[i] = others[i]; }
        var job = new AutoSimdMixedAddJob { Input = input, Other = other, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = (int)((long)inputs[i] + others[i]);
            if (output[i] != expected)
                throw new InvalidOperationException($"mixed add {inputs[i]}+{others[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD mixed uint/int add falls back to 64-bit scalar semantics");
    }

    private static void RunMixedDivide(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMixedDivideJob_Execute");
        int[] inputs = { -10, 10, int.MinValue, int.MaxValue, -1, 7, -7, 123456789, -123456789 };
        uint[] others = { 2u, 3u, 4u, 2u, 2u, 3u, 3u, 0x80000001u, 0x80000000u };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var other = new NativeArray<uint>(others.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var otherSpan = other.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; otherSpan[i] = others[i]; }
        var job = new AutoSimdMixedDivideJob { Input = input, Other = other, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = (int)((long)inputs[i] / (long)others[i]);
            if (output[i] != expected)
                throw new InvalidOperationException($"mixed divide {inputs[i]}/{others[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD mixed uint/int division uses signed 64-bit scalar semantics");
    }

    private static void RunMixedRemainder(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMixedRemainderJob_Execute");
        int[] inputs = { -10, 10, int.MinValue, int.MaxValue, -1, 7, -7, 123456789, -123456789 };
        uint[] others = { 2u, 3u, 4u, 2u, 2u, 3u, 3u, 0x80000001u, 0x80000000u };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var other = new NativeArray<uint>(others.Length, Allocator.Persistent);
        using var output = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        var otherSpan = other.AsSpan();
        for (int i = 0; i < inputs.Length; i++) { inputSpan[i] = inputs[i]; otherSpan[i] = others[i]; }
        var job = new AutoSimdMixedRemainderJob { Input = input, Other = other, Output = output };
        kernel(&job, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            int expected = (int)((long)inputs[i] % (long)others[i]);
            if (output[i] != expected)
                throw new InvalidOperationException($"mixed remainder {inputs[i]}%{others[i]}: {output[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD mixed uint/int remainder uses signed 64-bit scalar semantics");
    }

    private static void RunMaskedEmptyGather(nint library)
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdMaskedEmptyGatherJob_Execute");
        using (var empty = new NativeArray<int>(0, Allocator.Persistent))
        using (var gate = new NativeArray<int>(65, Allocator.Persistent))
        using (var output = new NativeArray<int>(65, Allocator.Persistent))
        {
            gate.AsSpan().Fill(0);
            output.AsSpan().Fill(-7);
            var job = new AutoSimdMaskedEmptyGatherJob { Input = empty, Gate = gate, Output = output };
            kernel(&job, 0, gate.Length);
            for (int i = 0; i < output.Length; i++)
                if (output[i] != 0)
                    throw new InvalidOperationException($"masked empty gather lane {i}: {output[i]} != 0");
        }
        using (var input = new NativeArray<int>(3, Allocator.Persistent))
        using (var gate = new NativeArray<int>(65, Allocator.Persistent))
        using (var output = new NativeArray<int>(65, Allocator.Persistent))
        {
            var inputSpan = input.AsSpan();
            inputSpan[0] = 10; inputSpan[1] = 20; inputSpan[2] = 30;
            var gateSpan = gate.AsSpan();
            for (int i = 0; i < gate.Length; i++) gateSpan[i] = i % 4 == 1 ? 1 : 0;
            output.AsSpan().Fill(-7);
            var job = new AutoSimdMaskedEmptyGatherJob { Input = input, Gate = gate, Output = output };
            kernel(&job, 0, gate.Length);
            for (int i = 0; i < output.Length; i++)
            {
                int expected = gate[i] != 0 ? input[i % 3] : 0;
                if (output[i] != expected)
                    throw new InvalidOperationException($"masked gather lane {i}: {output[i]} != {expected}");
            }
        }
        Console.WriteLine("PASS: AutoSIMD masked gather is safe for zero-length arrays and active lanes");
    }

    private static void RunChunkMaskedDivision()
    {
        var immediate = typeof(NativeTranspiler.Bindings.NativeExports)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name.StartsWith("RunImmediate_AutoSimdChunkMaskedDivisionJob_", StringComparison.Ordinal));
        using var world = new World("AutoSimdChunkMaskedDivision");
        var em = world.EntityManager;
        const int count = 130;
        for (int i = 0; i < count; i++)
        {
            int divisor = i % 5 == 0 ? 0 : (i % 2 == 0 ? i % 7 - 3 : -(i % 4 + 1));
            var entity = em.NewEntity(typeof(AutoSimdChunkDivisionValue));
            em.Set(entity, new AutoSimdChunkDivisionValue
            {
                Id = i,
                Divisor = divisor,
                Quotient = -777,
                Remainder = -777
            });
        }
        var query = new QueryBuilder().WithAll<AutoSimdChunkDivisionValue>();
        var job = new AutoSimdChunkMaskedDivisionJob();
        immediate.Invoke(null, new object[] { job, query, world });
        int seen = 0;
        foreach (var archetype in em.GetAllArchetypes())
        foreach (var chunk in archetype.GetChunks())
        {
            var values = (AutoSimdChunkDivisionValue*)chunk.GetComponentArrayPointer(
                archetype.GetComponentTypeIndex<AutoSimdChunkDivisionValue>());
            for (int i = 0; i < chunk.EntityCount; i++)
            {
                int divisor = values[i].Divisor;
                int expectedQuotient = divisor != 0 ? 100 / divisor : 0;
                int expectedRemainder = divisor != 0 ? 100 % divisor : 0;
                if (values[i].Quotient != expectedQuotient || values[i].Remainder != expectedRemainder)
                    throw new InvalidOperationException(
                        $"chunk masked division id {values[i].Id} divisor {divisor}: {values[i].Quotient}/{values[i].Remainder} != {expectedQuotient}/{expectedRemainder}");
                seen++;
            }
        }
        if (seen != count)
            throw new InvalidOperationException($"chunk masked division visited {seen} entities, expected {count}");
        Console.WriteLine("PASS: AutoSIMD chunk masked integer division and remainder guard inactive lanes");
    }

    private static void RunLongFallbacks(nint library)
    {
        int[] inputs = { int.MaxValue, int.MinValue, -1, 0, 1, 123456789 };
        using var input = new NativeArray<int>(inputs.Length, Allocator.Persistent);
        using var output = new NativeArray<long>(inputs.Length, Allocator.Persistent);
        var inputSpan = input.AsSpan();
        for (int i = 0; i < inputs.Length; i++) inputSpan[i] = inputs[i];

        var localKernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdLongLocalJob_Execute");
        const long offset = 5L;
        var localJob = new AutoSimdLongLocalJob { Input = input, Output = output, Offset = offset };
        localKernel(&localJob, 0, inputs.Length);
        var outputSpan = output.AsSpan();
        for (int i = 0; i < inputs.Length; i++)
        {
            long expected = (long)inputs[i] * 3L + offset;
            if (outputSpan[i] != expected)
                throw new InvalidOperationException($"long local fallback {inputs[i]}: {outputSpan[i]} != {expected}");
        }

        var fieldKernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
            "SharpNative_Job_NativeTranspilerFixture_AutoSimdLongFieldJob_Execute");
        const long limit = 7L;
        var fieldJob = new AutoSimdLongFieldJob { Limit = limit, Input = input, Output = output };
        fieldKernel(&fieldJob, 0, inputs.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            long expected = limit + inputs[i];
            if (outputSpan[i] != expected)
                throw new InvalidOperationException($"long field fallback {inputs[i]}: {outputSpan[i]} != {expected}");
        }
        Console.WriteLine("PASS: AutoSIMD long locals, arrays and fields fall back to scalar 64-bit semantics");
    }
}
