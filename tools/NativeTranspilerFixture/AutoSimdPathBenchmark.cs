using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

// Paired native benchmark of the three code-generation paths on identical input buffers:
//   StraightLine          - IJobParallelFor, AutoSIMD.Enabled, lowered by SimdStraightLine
//   FullEngine  - IJob with a single data-parallel for loop, AutoSIMD.Enabled, lowered by SimdControlFlowGenerator
//   Scalar      - the same job structs compiled with AutoSIMD.Disabled
// Every kernel is invoked directly through its exported native entry so only kernel time is measured.

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct BenchStraightLineArithJob : IJobParallelFor
{
    public NativeArray<float> A, B, C, Output;
    public void Execute(int index) { Output[index] = A[index] * B[index] + C[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct BenchScalarPFArithJob : IJobParallelFor
{
    public NativeArray<float> A, B, C, Output;
    public void Execute(int index) { Output[index] = A[index] * B[index] + C[index]; }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct BenchFullArithJob : IJob
{
    public NativeArray<float> A, B, C, Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++) Output[index] = A[index] * B[index] + C[index];
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct BenchScalarIJobArithJob : IJob
{
    public NativeArray<float> A, B, C, Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++) Output[index] = A[index] * B[index] + C[index];
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct BenchFullTrigJob : IJob
{
    public NativeArray<float> Input, Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++)
        {
            float x = Input[index];
            Output[index] = MathF.Sin(x) + MathF.Cos(x);
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct BenchScalarIJobTrigJob : IJob
{
    public NativeArray<float> Input, Output;
    public int Count;
    public void Execute()
    {
        for (int index = 0; index < Count; index++)
        {
            float x = Input[index];
            Output[index] = MathF.Sin(x) + MathF.Cos(x);
        }
    }
}

internal static unsafe class AutoSimdPathBenchmark
{
    private const int Warmup = 8;
    private const int Reps = 15;
    private static readonly int[] Lengths = [65536, 1048576];

    public static void Run(string reportPath)
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            var report = new StringBuilder();
            report.AppendLine("# AutoSIMD code-generation path paired benchmark");
            report.AppendLine();
            report.AppendLine($"- Generated at: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            report.AppendLine($"- Runtime: {RuntimeInformation.FrameworkDescription}; process architecture {RuntimeInformation.ProcessArchitecture}");
            report.AppendLine($"- Configuration: {(IsReleaseBuild() ? "Release" : "Debug")} fixture host and native library");
            report.AppendLine($"- Stopwatch frequency: {Stopwatch.Frequency} ticks/s");
            report.AppendLine($"- Method: direct calls to exported native kernels (Cdecl) on the calling thread; scheduler submission, context packing and job completion are excluded.");
            report.AppendLine($"- Order: each round runs every arm once; even rounds run listed order, odd rounds run the reverse order. {Warmup} warm-up calls per arm and length before timing; {Reps} timed rounds; raw value per arm/round is one whole-kernel wall-clock time divided by the element count.");
            report.AppendLine("- Statistics: best = minimum, median = middle of the sorted per-round ns/element, mean = arithmetic mean. Paired speedup = median over rounds of (baseline round time / arm round time); ratio of medians = baseline median / arm median.");
            report.AppendLine("- Code-generation paths are confirmed from the generated C++ in the fixture obj directory; see the accompanying handoff entry for the exact markers.");
            report.AppendLine();

            RunArithmetic(library, report);
            RunTrig(library, report);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"[PERF] paired path report written: {Path.GetFullPath(reportPath)}");
        }
        finally { NativeLibrary.Free(library); }
    }

    private static bool IsReleaseBuild()
    {
#if DEBUG
        return false;
#else
        return true;
#endif
    }

    private static void RunArithmetic(nint library, StringBuilder report)
    {
        report.AppendLine("## Workload A: three-input multiply-add (memory traffic + arithmetic)");
        report.AppendLine();
        report.AppendLine("Body: `Output[index] = A[index] * B[index] + C[index]` on `NativeArray<float>`; StraightLine/scalar-prefix arms are `IJobParallelFor.Execute(int index)`, full-engine/scalar-IJob arms are `IJob.Execute()` with one `for (int index = 0; index < Count; index++)` loop (local counter name `index`).");
        report.AppendLine();
        report.AppendLine("| Length | Arm | Path | Job type | best ns/elem | median ns/elem | mean ns/elem |");
        report.AppendLine("|---:|---|---|---|---:|---:|---:|");
        foreach (int length in Lengths)
        {
            using var a = new NativeArray<float>(length, Allocator.Persistent);
            using var b = new NativeArray<float>(length, Allocator.Persistent);
            using var c = new NativeArray<float>(length, Allocator.Persistent);
            using var oStraightLine = new NativeArray<float>(length, Allocator.Persistent);
            using var oSp = new NativeArray<float>(length, Allocator.Persistent);
            using var oFull = new NativeArray<float>(length, Allocator.Persistent);
            using var oSi = new NativeArray<float>(length, Allocator.Persistent);
            float* aPtr = (float*)a.GetUnsafePtr();
            float* bPtr = (float*)b.GetUnsafePtr();
            float* cPtr = (float*)c.GetUnsafePtr();
            for (int i = 0; i < length; i++)
            {
                aPtr[i] = (i % 251 - 125) * 0.015625f;
                bPtr[i] = ((i * 37) % 199 - 99) * 0.03125f;
                cPtr[i] = ((i * 13) % 97 - 48) * 0.0625f;
            }
            var autosimd = new BenchStraightLineArithJob { A = a, B = b, C = c, Output = oStraightLine };
            var sp = new BenchScalarPFArithJob { A = a, B = b, C = c, Output = oSp };
            var full = new BenchFullArithJob { A = a, B = b, C = c, Output = oFull, Count = length };
            var si = new BenchScalarIJobArithJob { A = a, B = b, C = c, Output = oSi, Count = length };
            InvokeRange(library, ref autosimd, 0, length);
            InvokeRange(library, ref sp, 0, length);
            InvokeSingle(library, ref full);
            InvokeSingle(library, ref si);
            double maxErrorStraightLine = MaxErrorArith(a, b, c, oStraightLine, length);
            double maxErrorSp = MaxErrorArith(a, b, c, oSp, length);
            double maxErrorFull = MaxErrorArith(a, b, c, oFull, length);
            double maxErrorSi = MaxErrorArith(a, b, c, oSi, length);
            RequireClose("arithmetic StraightLine vs managed", maxErrorStraightLine, 1e-4);
            RequireClose("arithmetic scalar PF vs managed", maxErrorSp, 1e-4);
            RequireClose("arithmetic full engine vs managed", maxErrorFull, 1e-4);
            RequireClose("arithmetic scalar IJob vs managed", maxErrorSi, 1e-4);

            string[] names = ["StraightLine", "ScalarPF", "FullEngine", "ScalarIJob"];
            double[][] ticks = [new double[Reps], new double[Reps], new double[Reps], new double[Reps]];
            int[] order = [0, 1, 2, 3];
            for (int w = 0; w < Warmup; w++)
            {
                InvokeRange(library, ref autosimd, 0, length);
                InvokeRange(library, ref sp, 0, length);
                InvokeSingle(library, ref full);
                InvokeSingle(library, ref si);
            }
            for (int rep = 0; rep < Reps; rep++)
            {
                bool reverse = (rep & 1) == 1;
                for (int k = 0; k < 4; k++)
                {
                    int arm = order[reverse ? 3 - k : k];
                    ticks[arm][rep] = arm switch
                    {
                        0 => TimeRange(library, ref autosimd, 0, length),
                        1 => TimeRange(library, ref sp, 0, length),
                        2 => TimeSingle(library, ref full),
                        _ => TimeSingle(library, ref si),
                    };
                }
            }
            double tickToNs = 1e9 / Stopwatch.Frequency / length;
            for (int arm = 0; arm < 4; arm++)
            {
                double[] ns = new double[Reps];
                for (int rep = 0; rep < Reps; rep++) ns[rep] = ticks[arm][rep] * tickToNs;
                report.AppendLine($"| {length} | {names[arm]} | {PathName(arm)} | {(arm < 2 ? "IJobParallelFor" : "IJob")} | {Best(ns):F3} | {Median(ns):F3} | {Mean(ns):F3} |");
            }
            report.AppendLine();
            report.AppendLine($"Length {length}: same-job-type speedups (paired median, ratio of medians): StraightLine over ScalarPF = {PairedSpeedup(ticks[1], ticks[0]):F2}x, {Median(ticks[1]) / Median(ticks[0]):F2}x; FullEngine over ScalarIJob = {PairedSpeedup(ticks[3], ticks[2]):F2}x, {Median(ticks[3]) / Median(ticks[2]):F2}x; cross-job-type StraightLine over FullEngine = {PairedSpeedup(ticks[2], ticks[0]):F2}x, {(Median(ticks[0]) == 0 ? 0 : Median(ticks[2]) / Median(ticks[0])):F2}x. Max abs error vs managed: StraightLine {maxErrorStraightLine:E2}, ScalarPF {maxErrorSp:E2}, FullEngine {maxErrorFull:E2}, ScalarIJob {maxErrorSi:E2}.");
            report.AppendLine();
        }
    }

    private static void RunTrig(nint library, StringBuilder report)
    {
        report.AppendLine("## Workload B: Sin + Cos per element (Fastest math tier)");
        report.AppendLine();
        report.AppendLine("Body: `float x = Input[index]; Output[index] = MathF.Sin(x) + MathF.Cos(x);`; StraightLine arm reuses `StraightLineCompareTrigJob` (IJobParallelFor, AutoSIMD.Enabled), scalar-prefix arm reuses `ScalarCompareTrigJob` (IJobParallelFor, Disabled); full-engine/scalar-IJob arms are `IJob.Execute()` with one `for (int index = 0; index < Count; index++)` loop.");
        report.AppendLine();
        report.AppendLine("| Length | Arm | Path | Job type | best ns/elem | median ns/elem | mean ns/elem |");
        report.AppendLine("|---:|---|---|---|---:|---:|---:|");
        foreach (int length in Lengths)
        {
            using var input = new NativeArray<float>(length, Allocator.Persistent);
            using var oStraightLine = new NativeArray<float>(length, Allocator.Persistent);
            using var oSp = new NativeArray<float>(length, Allocator.Persistent);
            using var oFull = new NativeArray<float>(length, Allocator.Persistent);
            using var oSi = new NativeArray<float>(length, Allocator.Persistent);
            float* inputPtr = (float*)input.GetUnsafePtr();
            for (int i = 0; i < length; i++) inputPtr[i] = (i % 257 - 128) * 0.03125f;
            var autosimd = new StraightLineCompareTrigJob { Input = input, Output = oStraightLine };
            var sp = new ScalarCompareTrigJob { Input = input, Output = oSp };
            var full = new BenchFullTrigJob { Input = input, Output = oFull, Count = length };
            var si = new BenchScalarIJobTrigJob { Input = input, Output = oSi, Count = length };
            InvokeRange(library, ref autosimd, 0, length);
            InvokeRange(library, ref sp, 0, length);
            InvokeSingle(library, ref full);
            InvokeSingle(library, ref si);
            double autosimdVsSp = MaxError(oStraightLine, oSp), fullVsSi = MaxError(oFull, oSi), autosimdVsFull = MaxError(oStraightLine, oFull);
            RequireClose("trig StraightLine vs scalar PF", autosimdVsSp, 1e-3);
            RequireClose("trig full engine vs scalar IJob", fullVsSi, 1e-3);
            RequireClose("trig StraightLine vs full engine", autosimdVsFull, 1e-3);

            string[] names = ["StraightLine", "ScalarPF", "FullEngine", "ScalarIJob"];
            double[][] ticks = [new double[Reps], new double[Reps], new double[Reps], new double[Reps]];
            for (int w = 0; w < Warmup; w++)
            {
                InvokeRange(library, ref autosimd, 0, length);
                InvokeRange(library, ref sp, 0, length);
                InvokeSingle(library, ref full);
                InvokeSingle(library, ref si);
            }
            for (int rep = 0; rep < Reps; rep++)
            {
                bool reverse = (rep & 1) == 1;
                for (int k = 0; k < 4; k++)
                {
                    int arm = reverse ? 3 - k : k;
                    ticks[arm][rep] = arm switch
                    {
                        0 => TimeRange(library, ref autosimd, 0, length),
                        1 => TimeRange(library, ref sp, 0, length),
                        2 => TimeSingle(library, ref full),
                        _ => TimeSingle(library, ref si),
                    };
                }
            }
            double tickToNs = 1e9 / Stopwatch.Frequency / length;
            for (int arm = 0; arm < 4; arm++)
            {
                double[] ns = new double[Reps];
                for (int rep = 0; rep < Reps; rep++) ns[rep] = ticks[arm][rep] * tickToNs;
                report.AppendLine($"| {length} | {names[arm]} | {PathName(arm)} | {(arm < 2 ? "IJobParallelFor" : "IJob")} | {Best(ns):F3} | {Median(ns):F3} | {Mean(ns):F3} |");
            }
            report.AppendLine();
            report.AppendLine($"Length {length}: same-job-type speedups (paired median, ratio of medians): StraightLine over ScalarPF = {PairedSpeedup(ticks[1], ticks[0]):F2}x, {Median(ticks[1]) / Median(ticks[0]):F2}x; FullEngine over ScalarIJob = {PairedSpeedup(ticks[3], ticks[2]):F2}x, {Median(ticks[3]) / Median(ticks[2]):F2}x; cross-job-type StraightLine over FullEngine = {PairedSpeedup(ticks[2], ticks[0]):F2}x, {(Median(ticks[0]) == 0 ? 0 : Median(ticks[2]) / Median(ticks[0])):F2}x. Max abs difference between arms: StraightLine vs ScalarPF {autosimdVsSp:E2}, FullEngine vs ScalarIJob {fullVsSi:E2}, StraightLine vs FullEngine {autosimdVsFull:E2}.");
            report.AppendLine();
        }
    }

    private static string ExportName<T>() => $"SharpNative_Job_NativeTranspilerFixture_{typeof(T).Name}_Execute";

    private static string PathName(int arm) => arm switch
    {
        0 => "StraightLine (SimdStraightLine)",
        1 => "scalar (IJobParallelFor disabled)",
        2 => "full engine (SimdControlFlowGenerator)",
        _ => "scalar (IJob disabled)",
    };

    private static void RequireClose(string label, double error, double limit)
    {
        if (!(error <= limit)) throw new InvalidOperationException($"{label}: max abs error {error:G6} exceeds {limit:G6}");
    }

    private static double MaxErrorArith(NativeArray<float> a, NativeArray<float> b, NativeArray<float> c, NativeArray<float> output, int length)
    {
        double max = 0;
        for (int i = 0; i < length; i++)
        {
            float expected = a[i] * b[i] + c[i];
            double diff = Math.Abs(output[i] - expected);
            if (diff > max) max = diff;
        }
        return max;
    }

    private static double MaxError(NativeArray<float> a, NativeArray<float> b)
    {
        double max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double diff = Math.Abs(a[i] - b[i]);
            if (diff > max) max = diff;
        }
        return max;
    }

    private static double TimeRange<T>(nint library, ref T job, int start, int count) where T : unmanaged
    {
        long begin = Stopwatch.GetTimestamp();
        InvokeRange(library, ref job, start, count);
        return Stopwatch.GetTimestamp() - begin;
    }

    private static void InvokeRange<T>(nint library, ref T job, int start, int count) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library, ExportName<T>());
        fixed (T* context = &job) kernel(context, start, count);
    }

    private static double TimeSingle<T>(nint library, ref T job) where T : unmanaged
    {
        long begin = Stopwatch.GetTimestamp();
        InvokeSingle(library, ref job);
        return Stopwatch.GetTimestamp() - begin;
    }

    private static void InvokeSingle<T>(nint library, ref T job) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, void>)NativeLibrary.GetExport(library, ExportName<T>());
        fixed (T* context = &job) kernel(context);
    }

    private static double Best(double[] values)
    {
        double best = double.MaxValue;
        foreach (double v in values) if (v < best) best = v;
        return best;
    }

    private static double Mean(double[] values)
    {
        double sum = 0;
        foreach (double v in values) sum += v;
        return sum / values.Length;
    }

    private static double Median(double[] values)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int n = sorted.Length;
        return (n & 1) == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
    }

    private static double PairedSpeedup(double[] baselineTicks, double[] armTicks)
    {
        double[] ratios = new double[baselineTicks.Length];
        for (int i = 0; i < ratios.Length; i++) ratios[i] = baselineTicks[i] / armTicks[i];
        return Median(ratios);
    }
}
