using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{

/// <summary>
/// HandleState 的 C# 侧视图（与 C++ HandleState 内存布局一一对应）
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeJobSystemStats
{
    public ulong CompleteWaitLoops;
    public ulong AssistAttempts;
    public ulong AssistExecuted;
    public ulong FrameTasksSubmitted;
    public ulong FrameTasksCompleted;
    public ulong WorkerExecutedRanges;
    public ulong MainExecutedRanges;
    public ulong StealCount;
    public ulong ParkWakeCount;
    public ulong DeferredRuns;
    public ulong PublishedJobs;
    public ulong PrewakeCount;
    public ulong HotSpinHits;
    public ulong WaitFallbacks;
    public ulong NotifiedWorkers;
    public ulong WorkerClaimedTokens;
    public ulong MainClaimedTokens;
    public ulong ColdBatches;
    public ulong ActiveWorkersPeak;
    public ulong WakeLatencyEwmaNs;
    public ulong ScheduleModePublishNoAssist;
    public ulong ScheduleModePublishAssist;
    public ulong ScheduleModeDeferTinyOnly;
    public ulong ScheduleModeImmediateNative;
    public ulong ScheduleModeDeferredPublish;
    public ulong ScheduleModeDeferredPublishNoAssist;
    public int FrameQueueDepthPeak;
    // 本结构体的字段顺序与 `src/NativeDll/JobSystem.h` + `Exports.h` 及 Unity 侧 port 逐字段同序（ABI 版本 3）：
    // 改序/增删必须三处同批修改，否则错位读错。
    public ulong PublishToCompletionEwmaNs;
    public ulong PerRangeExecEwmaNs;       // 每个 range 平均执行时间 (ns, EWMA)
    public ulong AssistExecPctEwma;        // assist 有效率 (0~100)
    public ulong CompletionOverheadUs;     // 调度/等待开销 = completionUs - perRangeExecUs
    // Tile/partition fields; keep order in sync with Exports.h.
    public ulong WorkerTargetTotal;
    public ulong TotalTilesPublished;
    public ulong LocalTiles;
    public ulong StolenTiles;
    public ulong AssistTiles;
    public ulong StealAttempts;
    public ulong StealSuccesses;
    public ulong PermitsReleased;
    public ulong VictimScans;
    public ulong StealEmptyExits;
    public ulong BatchStorageCreated;
    public ulong BatchStorageReused;
    public ulong BatchStorageReturned;
    public ulong BatchStorageDropped;
    public ulong SubmitToFirstWorkerEwmaNs;
    public ulong WorkerStartSpreadEwmaNs;
    public ulong LastTileToTopologyDoneEwmaNs;
    public ulong CompleteWakeToReturnEwmaNs;
    public ulong NativeBatches;
    public ulong InvalidBackendSelections;
    // Exact per-batch timing distribution; keep order in sync with Exports.h.
    public ulong TimingSampleCount;
    public ulong TimingSamplesDropped;
    public ulong BatchTotalP50Ns;
    public ulong BatchTotalP95Ns;
    public ulong BatchTotalP99Ns;
    public ulong BatchTotalMaxNs;
    public ulong SubmitToFirstWorkerP50Ns;
    public ulong SubmitToFirstWorkerP95Ns;
    public ulong SubmitToFirstWorkerP99Ns;
    public ulong SubmitToFirstWorkerMaxNs;
    public ulong WorkerStartSpreadP50Ns;
    public ulong WorkerStartSpreadP95Ns;
    public ulong WorkerStartSpreadP99Ns;
    public ulong WorkerStartSpreadMaxNs;
    public ulong ExecutionSpanP50Ns;
    public ulong ExecutionSpanP95Ns;
    public ulong ExecutionSpanP99Ns;
    public ulong ExecutionSpanMaxNs;
    public ulong MaxRangeP50Ns;
    public ulong MaxRangeP95Ns;
    public ulong MaxRangeP99Ns;
    public ulong MaxRangeMaxNs;
    public ulong SlowBatchId;
    public ulong SlowBatchTotalNs;
    public ulong SlowSubmitToFirstWorkerNs;
    public ulong SlowWorkerStartSpreadNs;
    public ulong SlowExecutionSpanNs;
    public ulong SlowMaxRangeNs;
    public ulong SlowCoreMigrations;
    public ulong SlowAssistTiles;
    public ulong SlowRangeThreadCpuNs;
    public ulong SlowRangeThreadCycles;
    public ulong SlowBatchMinRangeThreadCycles;
    public ulong SlowBatchAverageRangeThreadCycles;
    public int SlowRangeIndex;
    public int SlowRangeWorker;
    public int SlowRangeStartLogicalCore;
    public int SlowRangeEndLogicalCore;
    public int SlowRangeStartPhysicalCore;
    public int SlowRangeEndPhysicalCore;
}

public enum NativeTraceEventType : ushort
{
    Publish,
    CompleteEnter,
    Claim,
    ExecuteBegin,
    ExecuteEnd,
    FinalizeBegin,
    HandleComplete,
    Park,
    Wake
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeTraceEvent
{
    public ulong TimestampNs;
    public ulong Sequence;
    public ulong BatchId;
    public int TileIndex;
    public int EntityStart;
    public int EntityCount;
    public int ThreadId;
    public int ProcessorIndex;
    public short WorkerIndex;
    public NativeTraceEventType EventType;
}

/// <summary>
/// 原生调度器门面（P/Invoke → C++ Chase-Lev）。零跨层依赖。
/// 所有共享状态（委托缓存、上下文池、异常、ThreadStatic、纯 P/Invoke 指针）由
/// <see cref="NativeJobCore"/> 独占持有；上层 chunk 调度层与本文共用。
/// </summary>
public static unsafe partial class NativeJobScheduler
{
    // 配置
        /// <summary>当 NativeDll 不可用时自动回退到 ManagedJobScheduler。</summary>
        public static bool UseFallback { get; set; }

        /// <summary>
        /// 原生库此刻是否可用（不可用时再尝试装载一次：程序集初始化可能早于宿主就绪）。
        /// 生成的绑定在静态构造里先问这一项，避免在无库环境下让类型初始化失败。
        /// </summary>
        public static bool IsNativeAvailable => NativeJobCore.TryReloadNative();
    /// <summary>
    /// 自动并行 for 的参考分块密度，按可用执行者计入启用协助的调用线程。
    /// 只影响 flat 路径；ECS chunk 路径按实体数及已学成本分段。
    /// 可用 `ENTJOY_TILES_PER_WORKER` 覆盖。
    /// </summary>
    public static int TilesPerWorker = 512;

    /// <summary>Guided（chunk ∝ 剩余工作量）tile 调度。默认关闭（uniform 更通用）。</summary>
    public static bool GuidedEnabled = false;
    public static int GuidedK = 4;
    public static int GuidedFloor = 16;

    /// <summary>
    /// 启用 per-job 自动 batch（JobCostCache）。默认开启：按每 job 每元素成本 EWMA
    /// 自动求解最优 tile 数，轻任务减 tiles（减参与 worker → 减唤醒成本），重任务维持并行度。
    /// </summary>
    public static bool JobCostCacheEnabled
    {
        get => _jobCostCacheEnabled;
        set
        {
            if (_jobCostCacheEnabled == value) return;
            _jobCostCacheEnabled = value;
            NativeJobCore.JobSystem_SetJobCostCacheEnabled(value ? 1 : 0);
        }
    }
    private static bool _jobCostCacheEnabled = true;

    private static void ApplyGuidedPreset()
    {
        if (GuidedEnabled)
            NativeJobCore.JobSystem_ConfigureGuided(1, GuidedK, GuidedFloor);
        else
            NativeJobCore.JobSystem_ConfigureGuided(0, GuidedK, GuidedFloor);
        // 配置回显由 Report() 按需输出，初始化不打印。
    }

    // 生命周期
    public static void Initialize(int numThreads = 0, SchedulerInitPolicy policy = SchedulerInitPolicy.RequireNativeIfPresent, int fallbackWorkers = 0)
    {
        try
        {
            // Re-arm the idempotent shutdown gate after a previous ProcessExit/DomainUnload callback.
            NativeJobCore.ResetShutdownGate();
            // ModuleInitializer 在程序集装载早期运行，宿主未就绪时装载会瞬态失败；这里补一次。
            NativeJobCore.TryReloadNative();
            if (NativeJobCore.JobSystem_Initialize(numThreads) != 0)
                throw new InvalidOperationException("Native JobSystem failed to initialize (worker creation/OOM).");
            UseFallback = false;
            RegisterPersistentAllocator();
            NativeJobCore.ValidateStatsLayout();
            NativeJobCore.RegisterCurrentBatchIdCallback();
            if (TilesPerWorker > 0)
                NativeJobCore.JobSystem_ConfigureTilesPerWorker(TilesPerWorker);
            ApplyGuidedPreset();
            NativeJobCore.ClearNativeFailure();
        }
        catch (Exception ex)
        {
            NativeJobCore.RecordNativeFailure($"{ex.GetType().Name}: {ex.Message}");
            // 文件在、却装载/初始化失败：回退会让整轮运行悄悄换成另一个后端（语义、性能、通过率全部改变）。
            // 这种"文件存在但坏"的情形必须显式失败；只有本机确实没构建原生库时才允许回退。
            if (policy == SchedulerInitPolicy.RequireNativeIfPresent && NativeJobCore.NativeDllFileFound)
            {
                NativeJobCore.SafeShutdown();
                throw new InvalidOperationException(
                    "NativeDll.dll 存在但无法装载/初始化；回退到托管后端会改变本次运行的语义，故显式失败。", ex);
            }

            // C++ 调度器不可用 → 自动回退到纯 C# ManagedJobScheduler
            NativeJobCore.SafeShutdown();
            UseFallback = true;
            System.Console.Error.WriteLine(
                $"[EntJoy][WARN] Native JobSystem (NativeDll.dll/C++ Chase-Lev) failed to initialize; " +
                $"falling back to pure C# ManagedJobScheduler. Native kernels will NOT run. Reason: {ex.GetType().Name}: {ex.Message}");
            global::EntJoy.JobSystem.Managed.ManagedJobScheduler.Initialize(
                fallbackWorkers > 0 ? fallbackWorkers
                : numThreads <= 0 ? Math.Max(1, Environment.ProcessorCount - 1) : numThreads);
        }
    }

    public static int JobWorkerCount
    {
        get => NativeJobCore.JobSystem_GetWorkerCount();
    }

    public static void Shutdown() { if (UseFallback) { Managed.ManagedJobScheduler.Shutdown(); return; } NativeJobCore.SafeShutdown(); }
    public static void PrewakeWorkersOnce() => NativeJobCore.JobSystem_PrewakeWorkers();

    /// <summary>让全部委托缓存换代（清字典 + 自增代次，静态泛型缓存按代次惰性重建）。</summary>
    public static void InvalidateDelegateCaches() => NativeJobCore.InvalidateDelegateCaches();

    /// <summary>当前委托缓存代次（每次 <see cref="InvalidateDelegateCaches"/> +1）。</summary>
    public static int DelegateCacheGeneration => NativeJobCore.DelegateCacheGeneration;
    public static bool IsPreparingNativeReload => NativeJobCore.IsPreparingNativeReload;

    /// <summary>供转译绑定租用字段布局上下文，与 PooledJobContextCleanupPtr 配对。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static IntPtr RentJobContext(int size) => NativeJobCore.RentMarshalledContext(size);
    public static IntPtr PooledJobContextCleanupPtr => NativeJobCore.PooledJobContextCleanupPtr;

    /// <summary>
    /// 热重载：布局校验 → 排空 → 缓存换代 → 换句柄 → 重跑注册（前两步失败不改变任何状态）。
    /// 调用方必须先停派发；`newPath` 必须是新文件名（同路径 `Load` 返回旧模块）。
    /// 拒绝不抛异常，看 <see cref="NativeReloadResult.Outcome"/> / <see cref="NativeReloadResult.Message"/>。
    /// </summary>
    public static NativeReloadResult ReloadNativeLibrary(string newPath)
    {
        if (string.IsNullOrEmpty(newPath)) throw new ArgumentNullException(nameof(newPath));
        if (UseFallback)
            return NativeReloadResult.Refuse(NativeReloadOutcome.NotApplicable,
                "managed fallback tier: no native NativeTranspiled module to reload.", false, DelegateCacheGeneration);
        return NativeJobCore.ReloadNativeTranspiledCore(newPath);
    }

    /// <summary>登记"换过 NativeTranspiled 句柄后要重跑"的回调（幂等；生成物在 `[ModuleInitializer]` 里登记自己）。</summary>
    public static void RegisterReloadCallback(Action callback)
        => NativeJobCore.RegisterReloadCallback(callback);

    /// <summary>当前登记的重载回调数（诊断用）。</summary>
    public static int ReloadCallbackCount => NativeJobCore.ReloadCallbackCount;

    /// <summary>登记一个组件的布局哈希（`ComponentMetaRegistry.Register` 在模块初始化期逐组件调用）。</summary>
    public static void RecordComponentLayout(System.Reflection.Assembly owner, string typeName, ulong layoutHash)
        => NativeJobCore.RecordComponentLayout(owner, typeName, layoutHash);

    /// <summary>当前加载程序集的组件布局指纹（逐类型哈希异或，与顺序无关）。</summary>
    public static ulong ComponentLayoutFingerprint => NativeJobCore.ComponentLayoutFingerprint;

    /// <summary>当前档位是否提供排空导出（托管回退档恒为 false）。</summary>
    public static bool SupportsDrainAll => !UseFallback && NativeJobCore.HasDrainAll;

    /// <summary>
    /// 在当前 NativeTranspiled 句柄上按名取导出函数指针（生成代码用它替代
    /// `[DllImport(EntryPoint="Get_…_AdapterPtr")]`：DllImport 的解析结果被运行时缓存、换不掉）。
    /// 返回的原始指针不附模块租约：只保证在本次热重载安全点之前有效，不得缓存跨
    /// <see cref="ReloadNativeLibrary"/> 使用；需要跨调度/重载的生命周期请用
    /// <see cref="EnterNativeExports"/> 作用域或 <c>NativeExportSlot.GetScoped</c>。
    /// 仅需探测导出是否存在时用 <see cref="TryGetNativeExportPtr"/>。
    /// ⚠ 名字不存在 ⇒ 抛（显式失败，不返回 0）。
    /// </summary>
    public static IntPtr GetNativeExportPtr(string entryPointName)
        => NativeJobCore.GetNativeExportPtr(entryPointName);

    /// <summary>探测当前 NativeTranspiled 模块是否存在指定导出；不取得裸指针租约、不抛。</summary>
    public static bool TryGetNativeExportPtr(string entryPointName, out IntPtr address)
        => NativeJobCore.TryGetNativeTranspiledExport(entryPointName, out address);

    /// <summary>
    /// 当前进程是否已加载兼容的 NativeTranspiled 模块。
    /// </summary>
    public static bool HasNativeTranspiledModule => NativeJobCore.HasNativeTranspiledModule;

    /// <summary>生成内核可用时，绑定可以解析原生入口。普通 C# 作业独立选择调度核心。</summary>
    public static bool CanUseTranspiledJobs => !UseFallback && HasNativeTranspiledModule;
    public static bool CanUseIspcJobs => !UseFallback && NativeJobCore.HasNativeIspcKernels;

    /// <summary>
        /// 按设置名写入原生调度器设置（设置名沿用 <c>ENTJOY_*</c> 命名，如 <c>ENTJOY_SPIN_BUSY</c>）。
        /// null 值清除覆盖，回到内置默认。必须在原生首次初始化/派发前调用。
    /// 返回 false 表示不能覆盖：托管回退后端或名字未知。
    /// </summary>
    public static bool ConfigureNativeSetting(string name, string? value)
        => NativeJobCore.ConfigureSetting(name, value);

    /// <summary>按设置名读取显式设置值；未知名字或未设置返回 null。</summary>
    public static string? GetNativeSetting(string name)
        => NativeJobCore.GetSettingValue(name);

    public static void LaunchDebuggerGUI()
    {
        NativeJobCore.SetDebugNameCapture(true);
        NativeJobCore.JobSystem_LaunchGUI();
    }

    // 持久分配器（托管回调注册到 native）
    // C++ UnsafeList<T> 扩容会按 alignof(T) 要求对齐（可 >16）；不对齐的缓冲区会让 SIMD 读写 UB。
    private static int NormalizeNativeAlignment(int alignment)
    {
        if (alignment <= IntPtr.Size) return IntPtr.Size;
        if (alignment > 4096 || (alignment & (alignment - 1)) != 0) return 0;
        return alignment;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void* PersistentAllocUnmanaged(int size, int alignment, ulong* outOwnerToken)
    {
        // 异常不得穿越原生边界（fail-fast 终止进程）；分配失败按原生契约返回 nullptr。
        try
        {
            int normalized = NormalizeNativeAlignment(alignment);
            if (outOwnerToken != null) *outOwnerToken = 0;
            if (normalized == 0) return null;
            var handle = PersistentAllocator.AllocTracked(size, normalized);
            if (outOwnerToken != null) *outOwnerToken = (ulong)handle.Generation;
            return handle.Pointer;
        }
        catch { return null; }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void PersistentFreeUnmanaged(void* ptr, ulong ownerToken)
    {
        try
        {
            if (ptr != null)
                PersistentAllocator.FreeTracked(new PersistentAllocator.AllocationHandle(ptr, (long)ownerToken));
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void* TempAllocUnmanaged(int size, int alignment, ulong* outOwnerToken)
    {
        try
        {
            if (outOwnerToken != null) *outOwnerToken = 0;
            int normalized = NormalizeNativeAlignment(alignment);
            return normalized == 0 ? null : (void*)TempAllocator.Alloc(size, -1, normalized);
        }
        catch { return null; }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void TempFreeUnmanaged(void* ptr, ulong ownerToken)
    {
        try { TempAllocator.Free((IntPtr)ptr); } catch { }
    }

    internal static void RegisterPersistentAllocator()
    {
        NativeJobCore.JobSystem_RegisterAllocator((int)Allocator.Persistent, &PersistentAllocUnmanaged, &PersistentFreeUnmanaged);
        NativeJobCore.JobSystem_RegisterAllocator((int)Allocator.Temp, &TempAllocUnmanaged, &TempFreeUnmanaged);
        NativeJobCore.JobSystem_RegisterAllocator((int)Allocator.TempJob, &TempAllocUnmanaged, &TempFreeUnmanaged);
    }

    // 直调面板
    public static unsafe void RecordDirectCall(string jobName, uint tiles)
    {
        if (NativeJobCore.NativeDllHandle == IntPtr.Zero) return;
        if (jobName.Length > 127) jobName = jobName.Substring(0, 127);
        Span<byte> nameBuf = stackalloc byte[128];
        int n = jobName.Length;
        for (int i = 0; i < n; i++) nameBuf[i] = (byte)jobName[i];
        nameBuf[n] = 0;
        fixed (byte* p = nameBuf) NativeJobCore.JobSystem_RecordDirectCall(p, tiles);
    }

    public static unsafe ulong BeginDirectCall(string jobName, uint tiles)
    {
        if (NativeJobCore.NativeDllHandle == IntPtr.Zero) return 0;
        if (jobName.Length > 127) jobName = jobName.Substring(0, 127);
        Span<byte> nameBuf = stackalloc byte[128];
        int n = jobName.Length;
        for (int i = 0; i < n; i++) nameBuf[i] = (byte)jobName[i];
        nameBuf[n] = 0;
        fixed (byte* p = nameBuf) return NativeJobCore.JobSystem_BeginDirectCall(p, tiles);
    }

    public static void EndDirectCall(ulong id)
    {
        if (NativeJobCore.NativeDllHandle == IntPtr.Zero) return;
        NativeJobCore.JobSystem_EndDirectCall(id);
    }

    }
}
