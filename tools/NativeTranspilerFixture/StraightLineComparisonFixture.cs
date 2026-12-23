using System.Diagnostics;
using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct StraightLineCompareTrigJob : IJobParallelFor
{
    public NativeArray<float> Input, Output;
    public void Execute(int index)
    {
        float x = Input[index];
        Output[index] = MathF.Sin(x) + MathF.Cos(x);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct ScalarCompareTrigJob : IJobParallelFor
{
    public NativeArray<float> Input, Output;
    public void Execute(int index)
    {
        float x = Input[index];
        Output[index] = MathF.Sin(x) + MathF.Cos(x);
    }
}

/// <summary>Alternating native StraightLine-vs-scalar comparison on the same generated library and input.</summary>
public static unsafe class StraightLineComparisonFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            const int length = 65536;
            const int reps = 7;
            using var input = new NativeArray<float>(length, Allocator.Persistent);
            using var autosimdOutput = new NativeArray<float>(length, Allocator.Persistent);
            using var scalarOutput = new NativeArray<float>(length, Allocator.Persistent);
            float* inputPtr = (float*)input.GetUnsafePtr();
            float* autosimdPtr = (float*)autosimdOutput.GetUnsafePtr();
            float* scalarPtr = (float*)scalarOutput.GetUnsafePtr();
            for (int i = 0; i < length; i++) inputPtr[i] = (i % 257 - 128) * 0.03125f;

            var autosimdJob = new StraightLineCompareTrigJob { Input = input, Output = autosimdOutput };
            var scalarJob = new ScalarCompareTrigJob { Input = input, Output = scalarOutput };
            Invoke(library, ref autosimdJob, length);
            Invoke(library, ref scalarJob, length);
            for (int i = 0; i < length; i++)
            {
                if (MathF.Abs(autosimdPtr[i] - scalarPtr[i]) > 2e-5f)
                    throw new InvalidOperationException($"StraightLine/scalar comparison mismatch at {i}: {autosimdPtr[i]} != {scalarPtr[i]}");
            }

            double[] autosimdTicks = new double[reps];
            double[] scalarTicks = new double[reps];
            for (int rep = 0; rep < reps; rep++)
            {
                if ((rep & 1) == 0)
                {
                    autosimdTicks[rep] = Time(library, ref autosimdJob, length);
                    scalarTicks[rep] = Time(library, ref scalarJob, length);
                }
                else
                {
                    scalarTicks[rep] = Time(library, ref scalarJob, length);
                    autosimdTicks[rep] = Time(library, ref autosimdJob, length);
                }
            }
            Array.Sort(autosimdTicks);
            Array.Sort(scalarTicks);
            double tickToNs = 1e9 / Stopwatch.Frequency / length;
            double autosimdBest = autosimdTicks[0] * tickToNs, autosimdMedian = autosimdTicks[reps / 2] * tickToNs;
            double scalarBest = scalarTicks[0] * tickToNs, scalarMedian = scalarTicks[reps / 2] * tickToNs;
            Console.WriteLine($"[PERF] StraightLine vs scalar Sin+Cos: IJobParallelFor len={length} reps={reps} alternating; " +
                $"StraightLine best={autosimdBest:F3} median={autosimdMedian:F3} ns/elem; scalar best={scalarBest:F3} median={scalarMedian:F3} ns/elem; " +
                $"speedup best={scalarBest / autosimdBest:F2}x median={scalarMedian / autosimdMedian:F2}x");
        }
        finally { NativeLibrary.Free(library); }
    }

    private static double Time<T>(nint library, ref T job, int length) where T : unmanaged
    {
        long start = Stopwatch.GetTimestamp();
        Invoke(library, ref job, length);
        return Stopwatch.GetTimestamp() - start;
    }

    private static void Invoke<T>(nint library, ref T job, int length) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(
            library, $"SharpNative_Job_NativeTranspilerFixture_{typeof(T).Name}_Execute");
        fixed (T* context = &job)
            kernel(context, 0, length);
    }
}
