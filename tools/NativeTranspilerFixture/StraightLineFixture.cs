using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineFillJob : IJobParallelFor
{
    public NativeArray<float> Output;

    public void Execute(int index)
    {
        Output[index] = 1.0f;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineFixedLoopJob : IJobParallelFor
{
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int sum = index;
        for (int k = 0; k < 3; k++) sum += k * 2 + 1;
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineRuntimeLoopJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public int Limit;

    public void Execute(int index)
    {
        int sum = index;
        for (int k = 0; k < Limit; k += 2) sum += k + 1;
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineClampJob : IJobParallelFor
{
    public NativeArray<float> Value;
    public float Low;

    public void Execute(int index)
    {
        Value[index] = MathF.Max(Value[index], Low);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineNearestPointJob : IJobParallelFor
{
    public NativeArray<float> Distances;
    public NativeArray<int> Indices, Results;
    public int Length;

    public void Execute(int index)
    {
        int bestIdx = -1;
        float best = 1000000f;
        for (int i = 0; i < Length; i++)
        {
            float delta = Distances[i] - Distances[index];
            float distance = delta * delta;
            if (distance < best) { best = distance; bestIdx = i; }
        }
        if (bestIdx != -1) Results[index] = Indices[bestIdx];
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineEntryMaskReductionJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends;
    public NativeArray<float> Values, Output;

    public void Execute(int index)
    {
        float best = 1000000f;
        int end = Ends[index];
        if (Starts[index] >= 0)
        {
            for (int i = Starts[index]; i <= end; i++)
            {
                float candidate = Values[i];
                if (candidate < 0f) continue;
                if (candidate < best) best = candidate;
            }
        }
        Output[index] = best;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLinePairFieldJob : IJobParallelFor
{
    public NativeArray<int> Values, Output;
    public int2 Offset;

    public void Execute(int index)
    {
        Output[index] = Values[index] + Offset.x + Offset.y;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLinePairGatherJob : IJobParallelFor
{
    public float GridResolutionInv;
    public NativeArray<float2> Input;
    public NativeArray<int2> Offsets;
    public NativeArray<float> Output;
    public NativeArray<int> HashOutput;

    public void Execute(int index)
    {
        float2 q = Input[index];
        int2 cell = (int2)q;
        cell = cell + Offsets[index];
        float scaled = q.x * GridResolutionInv;
        Output[index] = scaled + q.y;
        HashOutput[index] = cell.x + cell.y;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineUnrolledReturnJob : IJobParallelFor
{
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int sum = index;
        for (int k = 0; k < 8; k += 2)
        {
            if (k == index)
            {
                Output[index] = sum;
                return;
            }
            sum += k;
        }
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineVaryingReturnJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;

    public void Execute(int index)
    {
        int end = Ends[index];
        int best = int.MaxValue;
        for (int i = Starts[index]; i < end; i++)
        {
            int candidate = Values[index] - i;
            if (candidate < best) best = candidate;
            if (i == 2) return;
        }
        Output[index] = best;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineDynamicBoundLoopJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Output;

    public void Execute(int index)
    {
        int sum = index;
        int end = Ends[index];
        for (int i = Starts[index]; i < end; i++)
        {
            sum += i;
            end--;
        }
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineVaryingReductionJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;

    public void Execute(int index)
    {
        int end = Ends[index];
        int best = int.MaxValue;
        for (int i = Starts[index]; i < end; i++)
        {
            int candidate = Values[index] - i;
            if (candidate < best) best = candidate;
            if (i == 2) break;
        }
        Output[index] = best;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineVaryingMaskLoopJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Output;

    public void Execute(int index)
    {
        int sum = index;
        for (int k = Starts[index]; k < Ends[index]; k += 2)
        {
            if (k == 2) continue;
            sum += k;
        }
        for (int m = Starts[index]; Ends[index] <= m; m -= 3)
        {
            if (m == 2) break;
            sum += m;
        }
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineNestedLoopJob : IJobParallelFor
{
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int sum = index;
        for (int j = 0; j < 4; j++)
            for (int k = 0; k < 3; k++)
                sum += j + k;
        Output[index] = sum;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineJob : IJobParallelFor
{
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int x = index * 3 + 1;
        Output[index] = x;
    }
}

public static unsafe class StraightLineFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineJob { Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = i * 3 + 1;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine straightline {i}: {output[i]} != {expected}");
                        checks++;
                    }
                }
            }
            int fillChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((float*)output.GetUnsafePtr())[i] = -7f;
                    var job = new SimdStraightLineFillJob { Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        if (output[i] != 1.0f)
                            throw new InvalidOperationException($"StraightLine fill {i}: {output[i]} != 1.0f");
                        fillChecks++;
                    }
                }
            }
            int loopChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineFixedLoopJob { Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = i + 9;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine fixed loop {i}: {output[i]} != {expected}");
                        loopChecks++;
                    }
                }
            }
            int runtimeLoopChecks = 0;
            foreach (int limit in new[] { 0, 1, 2, 5, 9 })
            {
                foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
                {
                    using var output = new NativeArray<int>(length, Allocator.Persistent);
                    foreach (int chunk in new[] { 1, 7, 8, 13 })
                    {
                        for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                        var job = new SimdStraightLineRuntimeLoopJob { Output = output, Limit = limit };
                        RunRange(library, ref job, length, chunk);
                        int added = 0;
                        for (int k = 0; k < limit; k += 2) added += k + 1;
                        for (int i = 0; i < length; i++)
                        {
                            int expected = i + added;
                            if (output[i] != expected)
                                throw new InvalidOperationException($"StraightLine runtime loop {i} limit {limit}: {output[i]} != {expected}");
                            runtimeLoopChecks++;
                        }
                    }
                }
            }
            int nestedChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineNestedLoopJob { Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = i + 30;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine nested loop {i}: {output[i]} != {expected}");
                        nestedChecks++;
                    }
                }
            }
            int maskedLoopChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int start = i % 4 + 1;
                    startsPtr[i] = start;
                    endsPtr[i] = i % 2 == 0 ? start + 5 : start - 5;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineVaryingMaskLoopJob { Starts = starts, Ends = ends, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int s = startsPtr[i], e = endsPtr[i];
                        int expected = i;
                        for (int k = s; k < e; k += 2) { if (k == 2) continue; expected += k; }
                        for (int m = s; e <= m; m -= 3) { if (m == 2) break; expected += m; }
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine varying mask loop {i}: {output[i]} != {expected}");
                        maskedLoopChecks++;
                    }
                }
            }
            int reductionChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                int* valuesPtr = (int*)values.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int start = i % 3;
                    startsPtr[i] = start;
                    endsPtr[i] = start + 5;
                    valuesPtr[i] = i * 10 + 7;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineVaryingReductionJob { Starts = starts, Ends = ends, Values = values, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = int.MaxValue;
                        for (int j = startsPtr[i]; j < endsPtr[i]; j++)
                        {
                            int candidate = valuesPtr[i] - j;
                            if (candidate < expected) expected = candidate;
                            if (j == 2) break;
                        }
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine varying reduction {i}: {output[i]} != {expected}");
                        reductionChecks++;
                    }
                }
            }
            int dynamicBoundChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int start = i % 3;
                    startsPtr[i] = start;
                    endsPtr[i] = start + 6;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineDynamicBoundLoopJob { Starts = starts, Ends = ends, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = i;
                        int end = endsPtr[i];
                        for (int j = startsPtr[i]; j < end; j++) { expected += j; end--; }
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine dynamic bound loop {i}: {output[i]} != {expected}");
                        dynamicBoundChecks++;
                    }
                }
            }
            int varyingReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                int* valuesPtr = (int*)values.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    int start = i % 4;
                    startsPtr[i] = start;
                    endsPtr[i] = start + 5;
                    valuesPtr[i] = i * 10 + 7;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineVaryingReturnJob { Starts = starts, Ends = ends, Values = values, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = -999;
                        bool returned = false;
                        int best = int.MaxValue;
                        for (int j = startsPtr[i]; j < endsPtr[i]; j++)
                        {
                            int candidate = valuesPtr[i] - j;
                            if (candidate < best) best = candidate;
                            if (j == 2) { returned = true; break; }
                        }
                        if (!returned) expected = best;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine varying return {i}: {output[i]} != {expected}");
                        varyingReturnChecks++;
                    }
                }
            }
            int unrolledReturnChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineUnrolledReturnJob { Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = -999;
                        int sum = i;
                        bool finished = false;
                        for (int k = 0; k < 8; k += 2)
                        {
                            if (k == i) { expected = sum; finished = true; break; }
                            sum += k;
                        }
                        if (!finished) expected = sum;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine unrolled return {i}: {output[i]} != {expected}");
                        unrolledReturnChecks++;
                    }
                }
            }
            int pairFieldChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var values = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                int* valuesPtr = (int*)values.GetUnsafePtr();
                for (int i = 0; i < length; i++) valuesPtr[i] = i * 3 + 1;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLinePairFieldJob { Values = values, Output = output, Offset = new int2(4, 7) };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expected = i * 3 + 1 + 4 + 7;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine pair field {i}: {output[i]} != {expected}");
                        pairFieldChecks++;
                    }
                }
            }
            int pairGatherChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<float2>(length, Allocator.Persistent);
                using var offsets = new NativeArray<int2>(length, Allocator.Persistent);
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                using var hashOutput = new NativeArray<int>(length, Allocator.Persistent);
                float2* inputPtr = (float2*)input.GetUnsafePtr();
                int2* offsetsPtr = (int2*)offsets.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    inputPtr[i] = new float2(i * 0.5f - 3.25f, i * 1.25f + 0.5f);
                    offsetsPtr[i] = new int2(i % 5 - 2, i % 3 + 1);
                }
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++)
                    {
                        ((float*)output.GetUnsafePtr())[i] = -999f;
                        ((int*)hashOutput.GetUnsafePtr())[i] = -999;
                    }
                    var job = new SimdStraightLinePairGatherJob { GridResolutionInv = 2.0f, Input = input, Offsets = offsets, Output = output, HashOutput = hashOutput };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        float2 q = new float2(i * 0.5f - 3.25f, i * 1.25f + 0.5f);
                        int2 cell = (int2)q;
                        int2 off = new int2(i % 5 - 2, i % 3 + 1);
                        cell = cell + off;
                        float expectedOutput = MathF.FusedMultiplyAdd(q.x, 2.0f, q.y);
                        if (output[i] != expectedOutput || hashOutput[i] != cell.x + cell.y)
                            throw new InvalidOperationException($"StraightLine pair gather {i}: {output[i]}/{hashOutput[i]} != {expectedOutput}/{cell.x + cell.y}");
                        pairGatherChecks++;
                    }
                }
            }
            int entryMaskReductionChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var starts = new NativeArray<int>(length, Allocator.Persistent);
                using var ends = new NativeArray<int>(length, Allocator.Persistent);
                using var values = new NativeArray<float>(length + 8, Allocator.Persistent);
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                int* startsPtr = (int*)starts.GetUnsafePtr();
                int* endsPtr = (int*)ends.GetUnsafePtr();
                float* valuesPtr = (float*)values.GetUnsafePtr();
                for (int j = 0; j < values.Length; j++) valuesPtr[j] = j % 3 == 0 ? -5f : j * 3 + 1;
                for (int i = 0; i < length; i++)
                {
                    int start = i % 5 - 1;
                    startsPtr[i] = start;
                    endsPtr[i] = start + 4;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((float*)output.GetUnsafePtr())[i] = -999f;
                    var job = new SimdStraightLineEntryMaskReductionJob { Starts = starts, Ends = ends, Values = values, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        float expected = 1000000f;
                        if (startsPtr[i] >= 0)
                        {
                            for (int j = startsPtr[i]; j <= endsPtr[i]; j++)
                            {
                                float candidate = valuesPtr[j];
                                if (candidate < 0f) continue;
                                if (candidate < expected) expected = candidate;
                            }
                        }
                        if (output[i] != expected)
                            throw new InvalidOperationException($"StraightLine entry-mask reduction {i}: {output[i]} != {expected}");
                        entryMaskReductionChecks++;
                    }
                }
            }
            int nearestPointChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var distances = new NativeArray<float>(length, Allocator.Persistent);
                using var indices = new NativeArray<int>(length, Allocator.Persistent);
                using var results = new NativeArray<int>(length, Allocator.Persistent);
                float* distancesPtr = (float*)distances.GetUnsafePtr();
                int* indicesPtr = (int*)indices.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    distancesPtr[i] = i * 1.5f - 7f;
                    indicesPtr[i] = i * 10 + 3;
                }
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) ((int*)results.GetUnsafePtr())[i] = -999;
                    var job = new SimdStraightLineNearestPointJob { Distances = distances, Indices = indices, Results = results, Length = length };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        int expectedIdx = -1;
                        float best = 1000000f;
                        for (int j = 0; j < length; j++)
                        {
                            float delta = distancesPtr[j] - distancesPtr[i];
                            float distance = delta * delta;
                            if (distance < best) { best = distance; expectedIdx = j; }
                        }
                        int expected = expectedIdx != -1 ? indicesPtr[expectedIdx] : -999;
                        if (results[i] != expected)
                            throw new InvalidOperationException($"StraightLine nearest point {i}: {results[i]} != {expected}");
                        nearestPointChecks++;
                    }
                }
            }
            int clampChecks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var value = new NativeArray<float>(length, Allocator.Persistent);
                float* valuePtr = (float*)value.GetUnsafePtr();
                foreach (int chunk in new[] { 1, 7, 8, 13 })
                {
                    for (int i = 0; i < length; i++) valuePtr[i] = (i % 5 - 1) * 1.5f;
                    var job = new SimdStraightLineClampJob { Value = value, Low = 3.5f };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        float expected = MathF.Max((i % 5 - 1) * 1.5f, 3.5f);
                        if (valuePtr[i] != expected)
                            throw new InvalidOperationException($"StraightLine clamp {i}: {valuePtr[i]} != {expected}");
                        clampChecks++;
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine float2/int2 pair gather, convert, component math: {pairGatherChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine MathF.Max read-modify-write clamp: {clampChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine uniform-bound nearest point reduction (scalar loads): {nearestPointChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine entry-mask float reduction (continue guard): {entryMaskReductionChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine uniform int2 field component broadcast: {pairFieldChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine unrolled loop store+return (finished mask): {unrolledReturnChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine varying loop return guard (finished mask): {varyingReturnChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine dynamic-bound mask loop (end--): {dynamicBoundChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine varying reduction (mask-if + mid-body break): {reductionChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine varying mask loop (continue/break guards): {maskedLoopChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine nested loop (outer unrolled, inner runtime): {nestedChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine uniform runtime loop: {runtimeLoopChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine unrolled fixed loop: {loopChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine contiguous fill store: {fillChecks} native comparisons");
            Console.WriteLine($"[PASS] StraightLine StraightLine IR: {checks} native comparisons");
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
