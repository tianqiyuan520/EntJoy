using System;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

public static class Program
{
    private const int Guard = 8;
    private static readonly int[] Lengths = { 0, 1, 7, 8, 15, 16, 17, 31, 64, 129 };
    private static readonly int[] Batches = { 1, 7, 8, 32, 64 };
    private static readonly float[] FloatBase =
    {
        0f, -0f, 1f, -1f, 0.5f, -0.5f, 2.75f, -3.125f, 123.5f, -456.25f, 1000f, -1000f, 7.125f, -8.5f
    };

    public static int Main()
    {
        JobScheduler.Initialize();
        try
        {
            if (!NativeJobScheduler.CanUseTranspiledJobs)
            {
                Console.WriteLine("FUZZ FAIL: native transpiled kernels are not available; build the project with native compile enabled.");
                return 1;
            }

            long cases = 0, failures = 0;
            failures += RunInt(ref cases);
            failures += RunInt2(ref cases);
            failures += RunUint(ref cases);
            failures += RunFloat(ref cases);
            failures += RunDouble(ref cases);

            if (failures != 0)
            {
                Console.WriteLine($"FUZZ FAIL: cases={cases} failures={failures}");
                return 1;
            }
            Console.WriteLine($"FUZZ PASS: jobs={FuzzGenerated.Runners.Length + FuzzInt2Generated.Runners.Length + FuzzUintGenerated.Runners.Length + FuzzFloatGenerated.Runners.Length + FuzzDoubleGenerated.Runners.Length} cases={cases}");
            return 0;
        }
        finally
        {
            JobScheduler.Shutdown();
        }
    }

    private static long RunInt(ref long cases)
    {
        long failures = 0;
        var minimized = new bool[FuzzGenerated.Runners.Length];
        foreach (int length in Lengths)
        {
            var input = new NativeArray<int>(length + Guard, Allocator.Persistent);
            var output = new NativeArray<int>(length + Guard, Allocator.Persistent);
            try
            {
                var random = new Random(1234 + length);
                int[] snapshot = new int[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    int value = (i % 7) switch
                    {
                        0 => int.MinValue,
                        1 => int.MaxValue,
                        2 => -1,
                        3 => 0,
                        _ => random.Next(int.MinValue, int.MaxValue)
                    };
                    input[i] = snapshot[i] = value;
                }
                for (int job = 0; job < FuzzGenerated.Runners.Length; job++)
                {
                    foreach (int batch in Batches)
                    {
                        for (int i = 0; i < output.Length; i++) output[i] = 0x5A5A5A5A ^ i;
                        FuzzGenerated.Runners[job](input, output, length, batch);
                        for (int i = 0; i < length; i++)
                        {
                            int expected = FuzzGenerated.References[job](i, snapshot[i]);
                            if (output[i] != expected)
                            {
                                if (failures < 10)
                                    Console.WriteLine($"FUZZ int mismatch job={job} length={length} batch={batch} index={i} actual={output[i]} expected={expected}");
                                if (!minimized[job])
                                {
                                    minimized[job] = true;
                                    MinimizeInt(job, i, snapshot, expected, output[i]);
                                }
                                failures++;
                            }
                            cases++;
                        }
                        CheckTail(output, length, 0x5A5A5A5A, ref failures, "int", job, length, batch);
                        for (int i = 0; i < input.Length; i++)
                        {
                            if (input[i] != snapshot[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ int input modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                    }
                }
            }
            finally
            {
                input.Dispose();
                output.Dispose();
            }
        }
        return failures;
    }

    private static void MinimizeInt(int job, int index, int[] snapshot, int expected, int actual)
    {
        int length = index + 1;
        var input = new NativeArray<int>(length + Guard, Allocator.Persistent);
        var output = new NativeArray<int>(length + Guard, Allocator.Persistent);
        try
        {
            for (int k = 0; k < input.Length; k++) input[k] = k <= index ? snapshot[k] : 0;
            for (int k = 0; k < output.Length; k++) output[k] = 0x5A5A5A5A ^ k;
            FuzzGenerated.Runners[job](input, output, length, 1);
            bool tailOk = true;
            for (int k = length; k < output.Length; k++)
                if (output[k] != (0x5A5A5A5A ^ k)) tailOk = false;
            bool inputOk = true;
            for (int k = 0; k < input.Length; k++)
                if (input[k] != (k <= index ? snapshot[k] : 0)) inputOk = false;
            bool reproduced = output[index] != expected;
            Console.WriteLine($"FUZZ MINIMIZED type=int job={job} length={length} batch=1 index={index} input={snapshot[index]} expected={expected} actual={output[index]} reproduced={reproduced} tailOk={tailOk} inputOk={inputOk}");
        }
        finally
        {
            input.Dispose();
            output.Dispose();
        }
    }

    private static void CheckTail(NativeArray<int> output, int length, int sentinel, ref long failures, string type, int job, int len, int batch)
    {
        for (int i = length; i < output.Length; i++)
        {
            if (output[i] != (sentinel ^ i))
            {
                if (failures < 10) Console.WriteLine($"FUZZ {type} guard overwrite job={job} length={len} batch={batch} index={i}");
                failures++;
            }
        }
    }

    private static long RunInt2(ref long cases)
    {
        long failures = 0;
        var minimized = new bool[FuzzInt2Generated.Runners.Length];
        foreach (int length in Lengths)
        {
            var input = new NativeArray<int>(length + Guard, Allocator.Persistent);
            var input2 = new NativeArray<int>(length + Guard, Allocator.Persistent);
            var output = new NativeArray<int>(length + Guard, Allocator.Persistent);
            try
            {
                var random = new Random(5234 + length);
                int[] snapshot = new int[input.Length];
                int[] snapshot2 = new int[input2.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    int value = (i % 7) switch
                    {
                        0 => int.MinValue,
                        1 => int.MaxValue,
                        2 => -1,
                        3 => 0,
                        _ => random.Next(int.MinValue, int.MaxValue)
                    };
                    input[i] = snapshot[i] = value;
                }
                for (int i = 0; i < input2.Length; i++)
                {
                    int value = (i % 7) switch
                    {
                        0 => int.MaxValue,
                        1 => int.MinValue,
                        2 => 0,
                        3 => -1,
                        _ => random.Next(int.MinValue, int.MaxValue)
                    };
                    input2[i] = snapshot2[i] = value;
                }
                for (int job = 0; job < FuzzInt2Generated.Runners.Length; job++)
                {
                    foreach (int batch in Batches)
                    {
                        for (int i = 0; i < output.Length; i++) output[i] = 0x5A5A5A5A ^ i;
                        FuzzInt2Generated.Runners[job](input, input2, output, length, batch);
                        for (int i = 0; i < length; i++)
                        {
                            int expected = FuzzInt2Generated.References[job](i, snapshot[i], snapshot2[i]);
                            if (output[i] != expected)
                            {
                                if (failures < 10)
                                    Console.WriteLine($"FUZZ int2 mismatch job={job} length={length} batch={batch} index={i} actual={output[i]} expected={expected}");
                                if (!minimized[job])
                                {
                                    minimized[job] = true;
                                    MinimizeInt2(job, i, snapshot, snapshot2, expected, output[i]);
                                }
                                failures++;
                            }
                            cases++;
                        }
                        CheckTail(output, length, 0x5A5A5A5A, ref failures, "int2", job, length, batch);
                        for (int i = 0; i < input.Length; i++)
                        {
                            if (input[i] != snapshot[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ int2 input1 modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                        for (int i = 0; i < input2.Length; i++)
                        {
                            if (input2[i] != snapshot2[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ int2 input2 modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                    }
                }
            }
            finally
            {
                input.Dispose();
                input2.Dispose();
                output.Dispose();
            }
        }
        return failures;
    }

    private static void MinimizeInt2(int job, int index, int[] snapshot, int[] snapshot2, int expected, int actual)
    {
        int length = index + 1;
        var input = new NativeArray<int>(length + Guard, Allocator.Persistent);
        var input2 = new NativeArray<int>(length + Guard, Allocator.Persistent);
        var output = new NativeArray<int>(length + Guard, Allocator.Persistent);
        try
        {
            for (int k = 0; k < input.Length; k++)
            {
                input[k] = k <= index ? snapshot[k] : 0;
                input2[k] = k <= index ? snapshot2[k] : 0;
            }
            for (int k = 0; k < output.Length; k++) output[k] = 0x5A5A5A5A ^ k;
            FuzzInt2Generated.Runners[job](input, input2, output, length, 1);
            bool tailOk = true;
            for (int k = length; k < output.Length; k++)
                if (output[k] != (0x5A5A5A5A ^ k)) tailOk = false;
            bool inputOk = true;
            for (int k = 0; k < input.Length; k++)
                if (input[k] != (k <= index ? snapshot[k] : 0) || input2[k] != (k <= index ? snapshot2[k] : 0))
                    inputOk = false;
            bool reproduced = output[index] != expected;
            Console.WriteLine($"FUZZ MINIMIZED type=int2 job={job} length={length} batch=1 index={index} input={snapshot[index]} input2={snapshot2[index]} expected={expected} actual={output[index]} reproduced={reproduced} tailOk={tailOk} inputOk={inputOk}");
        }
        finally
        {
            input.Dispose();
            input2.Dispose();
            output.Dispose();
        }
    }

    private static long RunUint(ref long cases)
    {
        long failures = 0;
        var minimized = new bool[FuzzUintGenerated.Runners.Length];
        foreach (int length in Lengths)
        {
            var input = new NativeArray<uint>(length + Guard, Allocator.Persistent);
            var output = new NativeArray<uint>(length + Guard, Allocator.Persistent);
            try
            {
                var random = new Random(2234 + length);
                uint[] snapshot = new uint[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    uint value = (i % 6) switch
                    {
                        0 => 0u,
                        1 => uint.MaxValue,
                        2 => 1u,
                        3 => 0x80000000u,
                        4 => 0x7FFFFFFFu,
                        _ => unchecked((uint)random.NextInt64(0, (long)uint.MaxValue + 1))
                    };
                    input[i] = snapshot[i] = value;
                }
                for (int job = 0; job < FuzzUintGenerated.Runners.Length; job++)
                {
                    foreach (int batch in Batches)
                    {
                        for (int i = 0; i < output.Length; i++) output[i] = 0xA5A5A5A5u ^ (uint)i;
                        FuzzUintGenerated.Runners[job](input, output, length, batch);
                        for (int i = 0; i < length; i++)
                        {
                            uint expected = FuzzUintGenerated.References[job](i, snapshot[i]);
                            if (output[i] != expected)
                            {
                                if (failures < 10)
                                    Console.WriteLine($"FUZZ uint mismatch job={job} length={length} batch={batch} index={i} actual={output[i]} expected={expected}");
                                if (!minimized[job])
                                {
                                    minimized[job] = true;
                                    MinimizeUint(job, i, snapshot, expected, output[i]);
                                }
                                failures++;
                            }
                            cases++;
                        }
                        for (int i = length; i < output.Length; i++)
                        {
                            if (output[i] != (0xA5A5A5A5u ^ (uint)i))
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ uint guard overwrite job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                        for (int i = 0; i < input.Length; i++)
                        {
                            if (input[i] != snapshot[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ uint input modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                    }
                }
            }
            finally
            {
                input.Dispose();
                output.Dispose();
            }
        }
        return failures;
    }

    private static void MinimizeUint(int job, int index, uint[] snapshot, uint expected, uint actual)
    {
        int length = index + 1;
        var input = new NativeArray<uint>(length + Guard, Allocator.Persistent);
        var output = new NativeArray<uint>(length + Guard, Allocator.Persistent);
        try
        {
            for (int k = 0; k < input.Length; k++) input[k] = k <= index ? snapshot[k] : 0u;
            for (int k = 0; k < output.Length; k++) output[k] = 0xA5A5A5A5u ^ (uint)k;
            FuzzUintGenerated.Runners[job](input, output, length, 1);
            bool tailOk = true;
            for (int k = length; k < output.Length; k++)
                if (output[k] != (0xA5A5A5A5u ^ (uint)k)) tailOk = false;
            bool inputOk = true;
            for (int k = 0; k < input.Length; k++)
                if (input[k] != (k <= index ? snapshot[k] : 0u)) inputOk = false;
            bool reproduced = output[index] != expected;
            Console.WriteLine($"FUZZ MINIMIZED type=uint job={job} length={length} batch=1 index={index} input={snapshot[index]} expected={expected} actual={output[index]} reproduced={reproduced} tailOk={tailOk} inputOk={inputOk}");
        }
        finally
        {
            input.Dispose();
            output.Dispose();
        }
    }

    private static bool Close(double actual, double expected, double tolerance)
    {
        if (double.IsNaN(actual) || double.IsNaN(expected)) return double.IsNaN(actual) && double.IsNaN(expected);
        if (double.IsInfinity(actual) || double.IsInfinity(expected)) return actual == expected;
        double diff = Math.Abs(actual - expected);
        double scale = Math.Max(1.0, Math.Max(Math.Abs(actual), Math.Abs(expected)));
        return diff <= tolerance * scale;
    }

    private static long RunFloat(ref long cases)
    {
        long failures = 0;
        var minimized = new bool[FuzzFloatGenerated.Runners.Length];
        foreach (int length in Lengths)
        {
            var input = new NativeArray<float>(length + Guard, Allocator.Persistent);
            var output = new NativeArray<float>(length + Guard, Allocator.Persistent);
            try
            {
                var random = new Random(3234 + length);
                float[] snapshot = new float[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    float value = i < FloatBase.Length
                        ? FloatBase[i]
                        : (float)(random.NextDouble() * 2000.0 - 1000.0);
                    input[i] = snapshot[i] = value;
                }
                for (int job = 0; job < FuzzFloatGenerated.Runners.Length; job++)
                {
                    foreach (int batch in Batches)
                    {
                        for (int i = 0; i < output.Length; i++) output[i] = 1000f + i;
                        FuzzFloatGenerated.Runners[job](input, output, length, batch);
                        for (int i = 0; i < length; i++)
                        {
                            float expected = FuzzFloatGenerated.References[job](i, snapshot[i]);
                            if (!Close(output[i], expected, 1e-5))
                            {
                                if (failures < 10)
                                    Console.WriteLine($"FUZZ float mismatch job={job} length={length} batch={batch} index={i} actual={output[i]:R} expected={expected:R}");
                                if (!minimized[job])
                                {
                                    minimized[job] = true;
                                    MinimizeFloat(job, i, snapshot, expected, output[i]);
                                }
                                failures++;
                            }
                            cases++;
                        }
                        for (int i = length; i < output.Length; i++)
                        {
                            if (output[i] != 1000f + i)
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ float guard overwrite job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                        for (int i = 0; i < input.Length; i++)
                        {
                            if (input[i] != snapshot[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ float input modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                    }
                }
            }
            finally
            {
                input.Dispose();
                output.Dispose();
            }
        }
        return failures;
    }

    private static void MinimizeFloat(int job, int index, float[] snapshot, float expected, float actual)
    {
        int length = index + 1;
        var input = new NativeArray<float>(length + Guard, Allocator.Persistent);
        var output = new NativeArray<float>(length + Guard, Allocator.Persistent);
        try
        {
            for (int k = 0; k < input.Length; k++) input[k] = k <= index ? snapshot[k] : 0f;
            for (int k = 0; k < output.Length; k++) output[k] = 1000f + k;
            FuzzFloatGenerated.Runners[job](input, output, length, 1);
            bool tailOk = true;
            for (int k = length; k < output.Length; k++)
                if (output[k] != 1000f + k) tailOk = false;
            bool inputOk = true;
            for (int k = 0; k < input.Length; k++)
                if (input[k] != (k <= index ? snapshot[k] : 0f)) inputOk = false;
            bool reproduced = !Close(output[index], expected, 1e-5);
            Console.WriteLine($"FUZZ MINIMIZED type=float job={job} length={length} batch=1 index={index} input={snapshot[index]:R} expected={expected:R} actual={output[index]:R} reproduced={reproduced} tailOk={tailOk} inputOk={inputOk}");
        }
        finally
        {
            input.Dispose();
            output.Dispose();
        }
    }

    private static long RunDouble(ref long cases)
    {
        long failures = 0;
        var minimized = new bool[FuzzDoubleGenerated.Runners.Length];
        foreach (int length in Lengths)
        {
            var input = new NativeArray<double>(length + Guard, Allocator.Persistent);
            var output = new NativeArray<double>(length + Guard, Allocator.Persistent);
            try
            {
                var random = new Random(4234 + length);
                double[] snapshot = new double[input.Length];
                for (int i = 0; i < input.Length; i++)
                {
                    double value = i < FloatBase.Length
                        ? FloatBase[i]
                        : random.NextDouble() * 2000.0 - 1000.0;
                    input[i] = snapshot[i] = value;
                }
                for (int job = 0; job < FuzzDoubleGenerated.Runners.Length; job++)
                {
                    foreach (int batch in Batches)
                    {
                        for (int i = 0; i < output.Length; i++) output[i] = 1000.0 + i;
                        FuzzDoubleGenerated.Runners[job](input, output, length, batch);
                        for (int i = 0; i < length; i++)
                        {
                            double expected = FuzzDoubleGenerated.References[job](i, snapshot[i]);
                            if (!Close(output[i], expected, 1e-12))
                            {
                                if (failures < 10)
                                    Console.WriteLine($"FUZZ double mismatch job={job} length={length} batch={batch} index={i} actual={output[i]:R} expected={expected:R}");
                                if (!minimized[job])
                                {
                                    minimized[job] = true;
                                    MinimizeDouble(job, i, snapshot, expected, output[i]);
                                }
                                failures++;
                            }
                            cases++;
                        }
                        for (int i = length; i < output.Length; i++)
                        {
                            if (output[i] != 1000.0 + i)
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ double guard overwrite job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                        for (int i = 0; i < input.Length; i++)
                        {
                            if (input[i] != snapshot[i])
                            {
                                if (failures < 10) Console.WriteLine($"FUZZ double input modified job={job} length={length} batch={batch} index={i}");
                                failures++;
                            }
                        }
                    }
                }
            }
            finally
            {
                input.Dispose();
                output.Dispose();
            }
        }
        return failures;
    }

    private static void MinimizeDouble(int job, int index, double[] snapshot, double expected, double actual)
    {
        int length = index + 1;
        var input = new NativeArray<double>(length + Guard, Allocator.Persistent);
        var output = new NativeArray<double>(length + Guard, Allocator.Persistent);
        try
        {
            for (int k = 0; k < input.Length; k++) input[k] = k <= index ? snapshot[k] : 0.0;
            for (int k = 0; k < output.Length; k++) output[k] = 1000.0 + k;
            FuzzDoubleGenerated.Runners[job](input, output, length, 1);
            bool tailOk = true;
            for (int k = length; k < output.Length; k++)
                if (output[k] != 1000.0 + k) tailOk = false;
            bool inputOk = true;
            for (int k = 0; k < input.Length; k++)
                if (input[k] != (k <= index ? snapshot[k] : 0.0)) inputOk = false;
            bool reproduced = !Close(output[index], expected, 1e-12);
            Console.WriteLine($"FUZZ MINIMIZED type=double job={job} length={length} batch=1 index={index} input={snapshot[index]:R} expected={expected:R} actual={output[index]:R} reproduced={reproduced} tailOk={tailOk} inputOk={inputOk}");
        }
        finally
        {
            input.Dispose();
            output.Dispose();
        }
    }
}
