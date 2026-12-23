using System;

namespace EntJoy.JobSystem
{

/// <summary>
/// 纯 IJob 族（IJob / IJobParallelFor / IJobFor / IJobParallelForBatch）调度扩展。
/// 仅依赖 Jobs/Collections，可单独调度普通作业。
/// 通过 JobScheduler 统一调度，自动选择 Native / Managed 后端。
/// </summary>
public static class JobExtensions
{
    // IJob 调度

    /// <summary>调度 IJob（无依赖）</summary>
    public static JobHandle Schedule<T>(this T job) where T : struct, IJob
        => JobScheduler.Schedule(ref job);

    /// <summary>调度 IJob（带依赖）</summary>
    public static JobHandle Schedule<T>(this T job, JobHandle dependsOn) where T : struct, IJob
        => JobScheduler.Schedule(ref job, dependsOn);

    // IJobParallelFor 调度

    /// <summary>调度 IJobParallelFor</summary>
    /// <param name="claim">
    /// 认领几何（<see cref="ClaimPolicy"/>）：由调用点声明该内核要 Spread 还是 Adjacent。
    /// 缺省 <see cref="ClaimPolicy.Auto"/> ⇒ 框架按批表字段/学习结果/env 解析，末端落到 <see cref="ClaimPolicy.Adjacent"/>。
    /// </param>
    public static JobHandle Schedule<T>(this T job, int arrayLength, int innerBatchCount,
        JobHandle dependsOn = default, ClaimPolicy claim = ClaimPolicy.Auto) where T : struct, IJobParallelFor
        => JobScheduler.ScheduleParallelFor(ref job, arrayLength, innerBatchCount, dependsOn, claim);

    // IJobFor 调度

    /// <summary>调度 IJobFor（串行 for 循环）</summary>
    public static JobHandle Schedule<T>(this T job, int arrayLength,
        JobHandle dependsOn = default) where T : struct, IJobFor
        => JobScheduler.ScheduleFor(ref job, arrayLength, dependsOn);

    // IJobParallelForBatch 调度

    /// <summary>调度 IJobParallelForBatch（<paramref name="claim"/> 同 <see cref="Schedule{T}(T,int,int,JobHandle,ClaimPolicy)"/>）</summary>
    public static JobHandle ScheduleBatch<T>(this T job, int arrayLength, int batchSize,
        JobHandle dependsOn = default, ClaimPolicy claim = ClaimPolicy.Auto) where T : struct, IJobParallelForBatch
        => JobScheduler.ScheduleBatch(ref job, arrayLength, batchSize, dependsOn, claim);

    // ThreadCounter 重载

    /// <summary>调度 IJobParallelFor（带 ThreadCounter，调试用）</summary>
    public static JobHandle Schedule<T>(this T job, int arrayLength, int innerBatchCount,
        JobHandle dependsOn, ThreadCounter counter) where T : struct, IJobParallelFor
    {
        if (counter != null) throw new NotSupportedException("ThreadCounter scheduling is not supported.");
        return JobScheduler.ScheduleParallelFor(ref job, arrayLength, innerBatchCount, dependsOn);
    }

    /// <summary>调度 IJobParallelForBatch（带 ThreadCounter，调试用）</summary>
    public static JobHandle ScheduleBatch<T>(this T job, int arrayLength, int batchSize,
        JobHandle dependsOn, ThreadCounter counter) where T : struct, IJobParallelForBatch
    {
        if (counter != null) throw new NotSupportedException("ThreadCounter scheduling is not supported.");
        return JobScheduler.ScheduleBatch(ref job, arrayLength, batchSize, dependsOn);
    }

    // Run 方法（主线程执行，调试用）

    public static void Run(this IJob job) => job.Execute();

    public static void Run(this IJobParallelFor job, int arrayLength)
    {
        for (int i = 0; i < arrayLength; i++) job.Execute(i);
    }

    public static void Run(this IJobFor job, int arrayLength)
    {
        for (int i = 0; i < arrayLength; i++) job.Execute(i);
    }

}
}
