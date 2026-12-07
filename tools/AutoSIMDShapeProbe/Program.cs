using System;
using System.Diagnostics;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;

// 同一算式在三种 job 形态、两种编译选项下的内核耗时：
//   标量 = [NativeTranspile]（纯 C++ 转译），SIMD = [NativeTranspile(AutoSIMD = Enabled)]。
// 用 Run 立即执行（主线程、无线程池）测量，读数只反映内核本身。

public struct ProbeF32 : IComponentData
{
    public float Value;
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ScalarParallelFor : IJobParallelFor
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute(int index)
    {
        Values[index] = ((((((((Values[index] * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add);
    }
}

[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]
public struct SimdParallelFor : IJobParallelFor
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute(int index)
    {
        Values[index] = ((((((((Values[index] * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add);
    }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ScalarForJob : IJobFor
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute(int index)
    {
        Values[index] = ((((((((Values[index] * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add);
    }
}

[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]
public struct SimdForJob : IJobFor
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute(int index)
    {
        Values[index] = ((((((((Values[index] * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add) * Mul + Add);
    }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct ScalarSingleJob : IJob
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute()
    {
        for (int i = 0; i < Values.Length; i++)
            Values[i] = Values[i] * Mul + Add;
    }
}

[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]
public struct SimdSingleJob : IJob
{
    public NativeArray<float> Values;
    public float Mul;
    public float Add;

    public void Execute()
    {
        for (int i = 0; i < Values.Length; i++)
            Values[i] = Values[i] * Mul + Add;
    }
}

public static class Program
{
    private const int ElementCount = 1 << 20;
    private const int Repetitions = 40;
    private const int Repeat = 16;

    public static void Main()
    {
        JobScheduler.Initialize(1);
        using var world = new World("AutoSIMDShapeProbe");
        World.DefaultWorld = world;

        var scalarData = new NativeArray<float>(ElementCount, Allocator.Persistent);
        var simdData = new NativeArray<float>(ElementCount, Allocator.Persistent);
        try
        {
            Fill(scalarData);
            Fill(simdData);

            double parallelForScalar = Measure(() =>
            {
                var job = new ScalarParallelFor { Values = scalarData, Mul = 1.5f, Add = 2f };
                var h = NativeJobScheduler.ScheduleParallelFor(ref job, ElementCount, ElementCount);
                NativeJobScheduler.Complete(ref h);
            });
            double parallelForSimd = Measure(() =>
            {
                var job = new SimdParallelFor { Values = simdData, Mul = 1.5f, Add = 2f };
                var h = NativeJobScheduler.ScheduleParallelFor(ref job, ElementCount, ElementCount);
                NativeJobScheduler.Complete(ref h);
            });

            double forScalar = Measure(() =>
            {
                var job = new ScalarForJob { Values = scalarData, Mul = 1.5f, Add = 2f };
                var h = NativeJobScheduler.ScheduleFor(ref job, ElementCount);
                NativeJobScheduler.Complete(ref h);
            });
            double forSimd = Measure(() =>
            {
                var job = new SimdForJob { Values = simdData, Mul = 1.5f, Add = 2f };
                var h = NativeJobScheduler.ScheduleFor(ref job, ElementCount);
                NativeJobScheduler.Complete(ref h);
            });

            double singleScalar = Measure(() =>
            {
                var job = new ScalarSingleJob { Values = scalarData, Mul = 1.5f, Add = 2f };
                var handle = NativeJobScheduler.Schedule(ref job);
                NativeJobScheduler.Complete(ref handle);
            });
            double singleSimd = Measure(() =>
            {
                var job = new SimdSingleJob { Values = simdData, Mul = 1.5f, Add = 2f };
                var handle = NativeJobScheduler.Schedule(ref job);
                NativeJobScheduler.Complete(ref handle);
            });

            Console.WriteLine($"elements={ElementCount} reps={Repetitions}");
            Print("IJobParallelFor", parallelForScalar, parallelForSimd);
            Print("IJobFor", forScalar, forSimd);
            Print("IJob", singleScalar, singleSimd);
        }
        finally
        {
            scalarData.Dispose();
            simdData.Dispose();
        }
    }

    private static void Fill(NativeArray<float> values)
    {
        for (int i = 0; i < values.Length; i++) values[i] = i * 0.5f;
    }

    private static double Measure(Action body)
    {
        body();
        double best = double.MaxValue;
        for (int i = 0; i < Repetitions; i++)
        {
            long start = Stopwatch.GetTimestamp();
            body();
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (ms < best) best = ms;
        }
        return best;
    }

    private static void Print(string shape, double scalarMs, double simdMs)
    {
        double scalarNsPerElement = scalarMs * 1_000_000.0 / ElementCount;
        double simdNsPerElement = simdMs * 1_000_000.0 / ElementCount;
        Console.WriteLine(
            $"{shape,-16} scalar={scalarMs,8:F4} ms ({scalarNsPerElement,6:F3} ns/elem)  " +
            $"simd={simdMs,8:F4} ms ({simdNsPerElement,6:F3} ns/elem)  ratio={simdMs / scalarMs,6:F3}");
    }
}
