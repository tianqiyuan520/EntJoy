using System;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;

/// <summary>块作业与实体批作业的并行伸缩：一个进程固定一个块容量与 worker 池，进程内逐档限制每次调度的 worker 数。</summary>
/// <remarks>计时走 <see cref="ComparisonTiming"/>（50 预热、12 采样 × 8192 次取样本中位），与其余臂同口径；单次调用单独计时量到的是唤醒延迟，不是吞吐。</remarks>
public static class ChunkParallelBench
{
    public static void Run(int entities, int workers)
    {
        JobScheduler.Initialize(workers);
        int pool = JobScheduler.WorkerCount;
        var probe = new SystemComparison { Components = 2, EntityCount = entities };
        try
        {
            probe.Setup();
            int chunks = probe.ChunkCount();
            foreach (int cap in new[] { 1, 2, 4, 8, 16 })
            {
                if (cap > pool) continue;
                Print(pool, cap, "two", chunks, entities, Median(() => new EntChunkTwo().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "two-idx", chunks, entities, Median(() => new EntChunkTwoIndexed().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "ent-two", chunks, entities, Median(() => new EntUpdateTwo().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "noop", chunks, entities, Median(() => new EntChunkNoop().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "cpp", chunks, entities, Median(() => new EntChunkTwoCpp().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "cpp-ent", chunks, entities, Median(() => new EntUpdateTwoCpp().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
                Print(pool, cap, "cpp-ent-noop", chunks, entities, Median(() => new EntEmptyTwoCpp().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()));
            }
            Print(pool, 0, "two-def", chunks, entities, Median(() => new EntChunkTwo().Schedule(probe.Query, probe.World).Complete()));
            Print(pool, 0, "ent-two-def", chunks, entities, Median(() => new EntUpdateTwo().Schedule(probe.Query, probe.World).Complete()));
            Print(pool, 0, "cpp-def", chunks, entities, Median(() => new EntChunkTwoCpp().Schedule(probe.Query, probe.World).Complete()));
            Print(pool, 0, "cpp-ent-def", chunks, entities, Median(() => new EntUpdateTwoCpp().Schedule(probe.Query, probe.World).Complete()));
            Print(pool, 0, "two-run", chunks, entities, Median(() => probe.EntJoyChunkJobCSharp()));
            Print(pool, 0, "ent-two-run", chunks, entities, Median(() => new EntUpdateTwo().Run(probe.Query, probe.World)));
        }
        finally { probe.Cleanup(); }
    }

    private static double Median(Action run)
    {
        double[] times = ComparisonTiming.Measure(run, ComparisonTiming.Warmup, ComparisonTiming.Repetitions);
        Array.Sort(times);
        return (times[times.Length / 2 - 1] + times[times.Length / 2]) / 2;
    }

    /// <summary>计算型块作业：每调用几百微秒，用来判断超订池对长作业是否也亏。</summary>
    /// <remarks>单调用耗时长，批量次数必须比轻量臂低两个数量级，否则一个进程跑不完；口径按 rep 数写在输出里。</remarks>
    public static void RunHeavy(int entities, int workers)
    {
        JobScheduler.Initialize(workers);
        int pool = JobScheduler.WorkerCount;
        var probe = new SystemComparison { Components = 2, EntityCount = entities };
        try
        {
            probe.Setup();
            int chunks = probe.ChunkCount();
            foreach (int cap in new[] { 1, 2, 4, 8, 16 })
            {
                if (cap > pool) continue;
                Print(pool, cap, "heavy", chunks, entities, MedianHeavy(() => new EntChunkHeavy().ScheduleWithWorkerCap(probe.Query, cap, probe.World).Complete()), 16);
            }
            Print(pool, 0, "heavy-def", chunks, entities, MedianHeavy(() => new EntChunkHeavy().Schedule(probe.Query, probe.World).Complete()), 16);
        }
        finally { probe.Cleanup(); }
    }

    private static double MedianHeavy(Action run)
    {
        double[] times = ComparisonTiming.Measure(run, 4, 16);
        Array.Sort(times);
        return (times[times.Length / 2 - 1] + times[times.Length / 2]) / 2;
    }

    private static void Print(int pool, int cap, string arm, int chunks, int entities, double us, int reps = ComparisonTiming.Repetitions)
        => Console.WriteLine($"PLCHUNK capacity={EntJoy.ECS.Archetype.ChunkCapacityOverride} pool={pool} workers={(cap == 0 ? "all" : cap.ToString())} arm={arm} entities={entities} chunks={chunks} reps={reps} median_us={us:F1} ns_per_entity={us * 1000 / entities:F4}");
}
