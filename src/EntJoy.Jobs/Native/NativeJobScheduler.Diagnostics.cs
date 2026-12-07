using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    public static unsafe partial class NativeJobScheduler
    {
    // 面板 / 状态
    public static NativeJobSystemStats GetStats()
    {
        if (NativeJobCore.IsExecutingJob)
            throw new InvalidOperationException("GetStats cannot wait for backend batches from an executing job.");
        return NativeJobCore.JobSystem_GetStats();
    }

    /// <summary>N12 `ENTJOY_WAKE_POLL` 的生效证据：提交侧 [跳过写唤醒字, 真的广播] 次数。
    /// 只看耗时曲线无法区分"开关没生效"与"生效了但无用"，所以必须读这两个数：
    /// 连发小 job 的形状下 skips 应比 wakes 大 2~3 个数量级。老 DLL 无该导出时返回 false。</summary>
    public static bool TryGetWakePollCounters(out ulong skips, out ulong wakes) =>
        NativeJobCore.TryGetWakePollCounters(out skips, out wakes);

    /// <summary>认领几何（<see cref="ClaimPolicy"/>）的生效证据：按声明值分桶的批数 [spread, adjacent, auto]。
    /// 验收判据：调用点传了 <c>ClaimPolicy.Spread</c> 就必须看到 spread&gt;0；否则说明该调用点静默
    /// 绑到了托管的 <c>JobExtensions.Schedule&lt;T&gt;</c>（键会从模块内 RVA 变成堆地址，09）。
    /// 老 DLL 无该导出时返回 false。</summary>
    public static bool TryGetClaimGeomCounters(out ulong spread, out ulong adjacent, out ulong autoDecl) =>
        NativeJobCore.TryGetClaimGeomCounters(out spread, out adjacent, out autoDecl);

    /// <summary>运行时开关主线程 assist（第 N+1 个执行者）。默认关闭。</summary>
    public static void SetMainThreadAssistEnabled(bool enabled) =>
        NativeJobCore.JobSystem_SetMainThreadAssist(enabled);


    /// <summary>运行时开关 worker CPU 亲和性。默认关闭（OS 自由调度）。</summary>
    public static void SetWorkerAffinityEnabled(bool enabled) =>
        NativeJobCore.JobSystem_SetWorkerAffinity(enabled);

    /// <summary>运行时开关 guided tile 调度（chunk ∝ 剩余）。默认关闭（uniform 更通用）。</summary>
    public static void SetGuidedEnabled(bool enabled)
    {
        GuidedEnabled = enabled;
        NativeJobCore.JobSystem_ConfigureGuided(enabled ? 1 : 0, GuidedK, GuidedFloor);
    }

    /// <summary>设置 guided 的切分粒度与收尾阈值；同时按当前开关重新下发一次。</summary>
    public static void SetGuidedTuning(int k, int floor)
    {
        if (k > 0) GuidedK = k;
        if (floor > 0) GuidedFloor = floor;
        NativeJobCore.JobSystem_ConfigureGuided(GuidedEnabled ? 1 : 0, GuidedK, GuidedFloor);
    }

    /// <summary>认领几何配置；null 项保持当前值（环境变量与内置默认已在此前生效）。</summary>
    public static void ConfigureClaim(int? spanElems, int? batchCap, bool? adaptive)
    {
        NativeJobCore.JobSystem_ConfigureClaim(
            spanElems ?? -1,
            batchCap ?? -1,
            adaptive is null ? -1 : (adaptive.Value ? 1 : 0));
    }
    public static void ResetStats()
    {
        if (NativeJobCore.IsExecutingJob)
            throw new InvalidOperationException("ResetStats cannot wait for backend batches from an executing job.");
        NativeJobCore.JobSystem_ResetStats();
    }

    /// <summary>
    /// 打印诊断报告：本进程实际绑定的原生库自证行、guided 配置回显，
    /// 以及原生侧的启动期 banner 与收尾摘要。只在调用本方法时输出。
    /// </summary>
    public static void Report()
    {
        NativeJobCore.ReportLoadProof();
        Console.WriteLine($"JobSystem|guided={GuidedEnabled}|k={GuidedK}|floor={GuidedFloor}");
        NativeJobCore.JobSystem_ReportStartup();
        NativeJobCore.JobSystem_ReportSummary();
    }

    public static void SetTimingDiagnosticsEnabled(bool enabled) =>
        NativeJobCore.JobSystem_SetTimingDiagnostics(enabled);

    // Profiler 透传（内部）
    internal static void Profiler_SetEnabled(int enabled) => NativeJobCore.Profiler_SetEnabled(enabled);
    internal static int Profiler_IsEnabled() => NativeJobCore.Profiler_IsEnabled();
    internal static unsafe int Profiler_ReadAll(ProfilerEntry[] buffer, int maxCount) => NativeJobCore.Profiler_ReadAll(buffer, maxCount);
    internal static void Profiler_Clear() => NativeJobCore.Profiler_Clear();

    // Trace 透传
    public static void TraceSetEnabled(bool enabled) => NativeJobCore.Trace_SetEnabled(enabled);
    public static bool TraceIsEnabled() => NativeJobCore.Trace_IsEnabled();
    public static ulong TraceDroppedEvents() => NativeJobCore.Trace_DroppedEvents();
    public static void TraceClear() => NativeJobCore.Trace_Clear();
    public static int TraceReadAll(NativeTraceEvent[] buffer, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return NativeJobCore.Trace_ReadAll(buffer, maxCount);
    }

    // 执行中 / 异常冲排（透传）
    /// <summary>当前线程是否正在执行某个 job。</summary>
    public static bool IsExecutingJob => NativeJobCore.IsExecutingJob;

    /// <summary>抛出所有已记录的 Job 异常（跨所有 batch）。</summary>
    public static void FlushRecordedExceptions() => NativeJobCore.FlushRecordedExceptions();

    }
}
