using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    public static unsafe partial class NativeJobScheduler
    {
    // 类型化调度 API
    // 回退路径先准备回调缓存，再分配上下文；Raw 入口从调用开始接管清理。
    /// <summary>
    /// 为托管调度路径准备上下文：含引用的 job 走 GCHandle 装箱，纯值 job 走非托管拷贝。
    /// 清理回调必须与分配方式一一对应，否则会在错误的布局上释放（此处是唯一配对点）。
    /// </summary>
    private static IntPtr AllocContextFor<T>(ref T job, out IntPtr cleanup) where T : struct
    {
        bool managedContext = RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        cleanup = managedContext ? NativeJobCore.ManagedCleanupPtr : NativeJobCore.CleanupPtr;
        return managedContext ? NativeJobCore.AllocManagedContext(ref job) : NativeJobCore.AllocContext(ref job);
    }

    public static NativeJobHandle Schedule<T>(ref T job, NativeJobHandle? dependsOn = null)
        where T : struct, IJob
    {

        var cache = NativeJobCore.JobDelegateCacheFor<T>.Cache;
        IntPtr ctx = AllocContextFor(ref job, out IntPtr cleanup);

        NativeJobHandle handle = NativeJobCore.ScheduleRaw(cache.FuncPtr, ctx, cleanup, dependsOn);
        RegisterTypedScheduledJob<T>(handle);
        return handle;
    }

    public static NativeJobHandle ScheduleFor<T>(ref T job, int length, NativeJobHandle? dependsOn = null)
        where T : struct, IJobFor
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0)
        {
            var empty = new EmptyJob();
            return Schedule(ref empty, dependsOn);
        }

        var cache = NativeJobCore.ForDelegateCacheFor<T>.Cache;
        IntPtr ctx = AllocContextFor(ref job, out IntPtr cleanup);

        NativeJobHandle handle = NativeJobCore.ScheduleForRaw(cache.FuncPtr, ctx, cleanup, length, dependsOn);
        RegisterTypedScheduledJob<T>(handle);
        return handle;
    }

        public static NativeJobHandle ScheduleParallelFor<T>(ref T job, int length, int batchSize, NativeJobHandle? dependsOn = null,
            ClaimPolicy claim = ClaimPolicy.Auto)
            where T : struct, IJobParallelFor
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (batchSize == int.MinValue) throw new ArgumentOutOfRangeException(nameof(batchSize));
            if (length == 0)
        {
            var empty = new EmptyJob();
            return Schedule(ref empty, dependsOn);
        }

        var cache = NativeJobCore.GetAutoParallelForCache<T>();
        IntPtr ctx = AllocContextFor(ref job, out IntPtr cleanup);

        NativeJobHandle handle = NativeJobCore.ScheduleParallelForBatchRaw(cache.FuncPtr, ctx, cleanup, length, batchSize, dependsOn, claim);
        RegisterTypedScheduledJob<T>(handle);
        return handle;
    }

        public static NativeJobHandle ScheduleParallelForBatch<T>(ref T job, int length, int batchSize, NativeJobHandle? dependsOn = null,
            ClaimPolicy claim = ClaimPolicy.Auto)
            where T : struct, IJobParallelForBatch
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (batchSize == int.MinValue) throw new ArgumentOutOfRangeException(nameof(batchSize));
            if (length == 0)
        {
            var empty = new EmptyJob();
            return Schedule(ref empty, dependsOn);
        }

        var cache = NativeJobCore.ParallelForBatchDelegateCacheFor<T>.Cache;
        IntPtr ctx = AllocContextFor(ref job, out IntPtr cleanup);

        NativeJobHandle handle = NativeJobCore.ScheduleParallelForBatchRaw(cache.FuncPtr, ctx, cleanup, length, batchSize, dependsOn, claim);
        RegisterTypedScheduledJob<T>(handle);
        return handle;
    }

    private struct EmptyJob : IJob
    {
        public void Execute() { }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RegisterTypedScheduledJob<T>(NativeJobHandle handle)
    {
        if (NativeJobCore.DebugNameCaptureEnabled)
            RegisterScheduledJobWithLease(handle, typeof(T).Name);
    }

    // Complete / IsCompleted / Release
    public static void Complete(ref NativeJobHandle h)
    {
        if (UseFallback) return;
        if (h.IsValid) NativeJobCore.EnsureCanComplete();
        bool retained = false;
        bool pendingNativeErrors = true;
        try { CompleteCore(h, ref retained, ref pendingNativeErrors); }
        finally
        {
            // 只在真正取到引用时释放一次：槽位已被别处释放时再释放会多减一次原生引用，
            // 把另一个仍在等待该作业的线程永久挂住。
            if (retained) NativeHandleStorage.Release(h, pendingNativeErrors);
            h = default;
        }
    }

    private static void CompleteCore(NativeJobHandle h, ref bool retained, ref bool pendingNativeErrors)
    {
        if (UseFallback) return; // 托管路径通过 JobHandle._managedHandle 处理
        // 诊断（CSharpPhaseDiag.Enable()）：把每 job 的 Complete 拆成 5 段，
        // 用来回答"每 job 调度的开销里，哪些是 EntJoy 真的多付的"（对照 Unity 同形状 4.71 µs/job）。
        bool cDiag = CSharpPhaseDiag.Sampling("complete.t0");
        long t0 = cDiag ? CSharpPhaseDiag.Now() : 0;
        // 隐式批：Complete 前先 flush 当前批（Unity ScheduleBatchedJobs 同语义：Complete 隐式刷新）
        long t1 = cDiag ? CSharpPhaseDiag.Now() : 0;
        // 等待窗口持有原生引用，防并发 Release 回收正在等待的状态。
        // 槽位已被释放说明该作业已经完成过（另一副本先完成）：按"已完成"处理，不再重复释放。
        using var handleLease = new NativeJobCore.RetainedNativeDependency((NativeJobHandle?)h);
        IntPtr handle = handleLease.Handle;
        if (handle == IntPtr.Zero) return;
        retained = true;   // 已持有引用：异常路径也必须由调用方释放一次
        long t2 = cDiag ? CSharpPhaseDiag.Now() : 0;

        Exception nativeError = NativeJobCore.JobSystem_Complete(handle, out pendingNativeErrors);
        long t3 = cDiag ? CSharpPhaseDiag.Now() : 0;
        // 性能项 2（收尾）：无待取异常（正常路径）时不付 `JobSystem_GetDiagnosticBatchId`
        // 那次 P/Invoke —— 计数器为 0 ⇒ 本 batch 不可能有已记录异常（记录必先自增，
        // 每 job 省一次跨托管/原生调用（10k jobs/frame 量级下有意义）；异常路径语义不变。
        bool hasManagedErrors = NativeJobCore.HasPendingJobExceptions;
        ulong batchId = hasManagedErrors
            ? NativeJobCore.JobSystem_GetDiagnosticBatchId(handle)
            : 0UL;
        long t4 = cDiag ? CSharpPhaseDiag.Now() : 0;
        if (!hasManagedErrors && !pendingNativeErrors)
        {
            if (nativeError != null) throw nativeError;
        }
        else
        {
            var failures = new List<ExceptionDispatchInfo>();
            if (nativeError != null) failures.Add(ExceptionDispatchInfo.Capture(nativeError));
            var batchIds = new List<ulong>();
            if (batchId != 0) batchIds.Add(batchId);
            NativeHandleStorage.CollectCombinedFailures(h, pendingNativeErrors, hasManagedErrors, batchIds, failures);
            NativeJobCore.ThrowRecordedJobExceptions(batchIds, failures);
        }
        long t5 = cDiag ? CSharpPhaseDiag.Now() : 0;

        if (cDiag)
        {
            CSharpPhaseDiag.Add("complete.flush", CSharpPhaseDiag.Us(t0, t1));
            CSharpPhaseDiag.Add("complete.leaseAcquire", CSharpPhaseDiag.Us(t1, t2));
            CSharpPhaseDiag.Add("complete.native_wait", CSharpPhaseDiag.Us(t2, t3));
            CSharpPhaseDiag.Add("complete.getBatchId", CSharpPhaseDiag.Us(t3, t4));
            CSharpPhaseDiag.Add("complete.excCheck", CSharpPhaseDiag.Us(t4, t5));
            CSharpPhaseDiag.Add("complete.t0", CSharpPhaseDiag.Us(t0, t5));
        }
    }

    public static bool IsCompleted(NativeJobHandle h)
    {
        if (UseFallback) return true; // 托管路径由 ManagedJobHandle 单独处理
        if (!h.IsValid) return true;
        // 槽位已被释放说明它已经完成过：按"已完成"处理而不是抛出。
        using var handleLease = new NativeJobCore.RetainedNativeDependency((NativeJobHandle?)h);
        return handleLease.Handle == IntPtr.Zero || NativeJobCore.JobSystem_IsCompleted(handleLease.Handle) != 0;
    }

    public static void Release(NativeJobHandle h)
    {
        NativeHandleStorage.Release(h);
    }

    public static NativeJobHandle CombineDependencies(params NativeJobHandle[] handles)
        => CombineDependencies((ReadOnlySpan<NativeJobHandle>)handles);

    internal static NativeJobHandle CombineDependencies(ReadOnlySpan<NativeJobHandle> handles)
        => NativeHandleStorage.Combine(default, handles);

    public static NativeJobHandle CombineDependencies(NativeJobHandle handle)
    {
        Span<NativeJobHandle> handles = stackalloc NativeJobHandle[1] { handle };
        return CombineDependencies(handles);
    }

    public static NativeJobHandle CombineDependencies(NativeJobHandle first, NativeJobHandle second)
    {
        Span<NativeJobHandle> handles = stackalloc NativeJobHandle[2] { first, second };
        return CombineDependencies(handles);
    }

    public static NativeJobHandle CombineDependencies(NativeJobHandle first, NativeJobHandle second, NativeJobHandle third)
    {
        Span<NativeJobHandle> handles = stackalloc NativeJobHandle[3] { first, second, third };
        return CombineDependencies(handles);
    }

    // 低级原始接口（transpiler 直调）
    /// <summary>同步复制借用载荷后调度；上下文由调度器持有并归还。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleCopiedRaw(IntPtr funcPtr, IntPtr source, int bytes, NativeJobHandle? dependsOn = null)
        => NativeJobCore.ScheduleCopiedRaw(funcPtr, source, bytes, dependsOn);

    /// <summary>复制后提交区间 adapter；indexedRanges 允许合并连续索引，显式 Batch 保留边界。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleParallelForCopiedRaw(IntPtr funcPtr, IntPtr source, int bytes, int length, int batchSize,
        NativeJobHandle? dependsOn = null, ClaimPolicy claim = ClaimPolicy.Auto, bool indexedRanges = false)
        => NativeJobCore.ScheduleParallelForCopiedRaw(funcPtr, source, bytes, length, batchSize, dependsOn, claim, indexedRanges);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, NativeJobHandle? dependsOn = null)
        => NativeJobCore.ScheduleRaw(funcPtr, contextPtr, cleanupPtr, dependsOn);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleForRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, NativeJobHandle? dependsOn = null)
        => NativeJobCore.ScheduleForRaw(funcPtr, contextPtr, cleanupPtr, length, dependsOn);

    public static NativeJobHandle ScheduleForBatchRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, NativeJobHandle? dependsOn = null)
        => NativeJobCore.ScheduleForBatchRaw(funcPtr, contextPtr, cleanupPtr, length, dependsOn);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleParallelForBatchRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, int batchSize, NativeJobHandle? dependsOn = null, ClaimPolicy claim = ClaimPolicy.Auto)
        => NativeJobCore.ScheduleParallelForBatchRaw(funcPtr, contextPtr, cleanupPtr, length, batchSize, dependsOn, claim);

    /// <summary>提交逐索引 adapter；adapter 须遍历传入区间的每个 index，连续区间可合并。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static NativeJobHandle ScheduleParallelForRangeRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, int batchSize, NativeJobHandle? dependsOn = null, ClaimPolicy claim = ClaimPolicy.Auto)
        => NativeJobCore.ScheduleParallelForBatchRaw(funcPtr, contextPtr, cleanupPtr, length, batchSize, dependsOn, claim, true);

    // transpiler 生成的 Schedule_{Job} 在调度后调用，把 batchId → Job 名注册进调试器字典。
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static void RegisterScheduledJob(NativeJobHandle handle, string jobName)
    {
        if (!NativeJobCore.DebugNameCaptureEnabled && !CSharpPhaseDiag.Enabled) return;
        RegisterScheduledJobWithLease(handle, jobName);
    }

    private static void RegisterScheduledJobWithLease(NativeJobHandle handle, string jobName)
    {
        // 采集期间借用状态引用，保护与 Complete / Release 并发的批次标识读取。
        using var lease = new NativeJobCore.RetainedNativeDependency(handle);
        RegisterScheduledJob(lease.Handle, jobName);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void RegisterScheduledJob(IntPtr handle, string jobName)
    {
        long t0 = CSharpPhaseDiag.Sampling("sched.register") ? CSharpPhaseDiag.Now() : 0;
        NativeJobCore.RegisterScheduledJobName(handle, jobName);
        if (t0 != 0) CSharpPhaseDiag.Add("sched.register", CSharpPhaseDiag.Us(t0, CSharpPhaseDiag.Now()));
    }

    }
}
