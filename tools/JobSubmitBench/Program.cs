using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.JobSystem;

// 单臂单进程测速：一次只测一种调度形态，避免同进程内多臂互相污染缓存与调度状态。
// 用法：JobSubmitBench <jobs> <elements> <batch> <reps> [ijob|parfor]
internal struct BenchParallelJob : IJobParallelFor
{
    public int Seed;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Execute(int index) { }
}

internal struct BenchJob : IJob
{
    public int Seed;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Execute() { }
}

internal static class Program
{
    private static unsafe int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: JobSubmitBench <jobs> <elements> <batch> <reps> [ijob|parfor]");
            return 2;
        }
        int jobCount = int.Parse(args[0]);
        int elements = int.Parse(args[1]);
        int batch = int.Parse(args[2]);
        int reps = int.Parse(args[3]);
        string kind = args.Length > 4 ? args[4] : "parfor";   // parfor | ijob | batch

        JobScheduler.Initialize();
        if (!JobScheduler.IsNative)
        {
            Console.Error.WriteLine("native backend unavailable");
            return 3;
        }

        var handles = new JobHandle[jobCount];
        var samples = new double[reps];

        Run(handles, jobCount, elements, batch, kind);   // 预热
        for (int r = 0; r < reps; r++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Run(handles, jobCount, elements, batch, kind);
            samples[r] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
        Array.Sort(samples);
        double median = samples[reps / 2];
        Console.WriteLine($"jobs={jobCount} elements={elements} batch={batch} kind={kind} " +
                          $"median_ms={median:F4} ns_per_job={median * 1e6 / jobCount:F1} reps={reps}");
        if (Environment.GetEnvironmentVariable("ENTJOY_PUB_PHASE") != null
            && NativeLibrary.TryLoad("NativeDll", out IntPtr lib))
        {
            try
            {
                if (NativeLibrary.TryGetExport(lib, "JobSystem_DumpPubPhases", out IntPtr dump))
                    ((delegate* unmanaged[Cdecl]<void>)dump)();
            }
            finally { NativeLibrary.Free(lib); }
        }
        JobScheduler.Shutdown();
        return 0;
    }

    private static void Run(JobHandle[] handles, int jobCount, int elements, int batch, string kind)
    {
        if (kind is "batch-single" or "batch-single-ijob")
        {
            var scope = new BatchScope();
            for (int i = 0; i < jobCount; i++)
            {
                if (kind == "batch-single-ijob")
                {
                    var serial = new BenchJob { Seed = i };
                    scope.Add(ref serial);
                }
                else
                {
                    var batched = new BenchParallelJob { Seed = i };
                    scope.AddParallelFor(ref batched, elements, batch);
                }
            }
            scope.SubmitSingleHandle().Complete();
            scope.Dispose();
            return;
        }
        if (kind is "batch" or "batch-submit" or "batch-combine")
        {
            var scope = new BatchScope();
            for (int i = 0; i < jobCount; i++)
            {
                var batched = new BenchParallelJob { Seed = i };
                scope.AddParallelFor(ref batched, elements, batch);
            }
            JobHandle[] submitted = scope.Submit();
            if (kind is "batch" or "batch-combine")
            {
                JobHandle combined = JobHandle.CombineDependencies(submitted);
                if (kind == "batch") combined.Complete();
            }
            scope.Dispose();
            return;
        }
        for (int i = 0; i < jobCount; i++)
        {
            if (kind is "ijob" or "ijob-each")
            {
                var job = new BenchJob { Seed = i };
                handles[i] = job.Schedule();
            }
            else
            {
                var job = new BenchParallelJob { Seed = i };
                handles[i] = job.Schedule(elements, batch);
            }
        }
        if (kind == "ijob-each" || kind == "parfor-each")
        {
            for (int i = 0; i < jobCount; i++) handles[i].Complete();
            return;
        }
        JobHandle.CombineDependencies(handles).Complete();
    }
}
