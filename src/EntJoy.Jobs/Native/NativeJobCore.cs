using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 零依赖的原生调度执行引擎。NativeJobScheduler 和 ChunkJobScheduler 共用。
    /// （委托缓存、上下文池、异常、ThreadStatic、纯 P/Invoke 函数指针）必须独占于此。
    /// </summary>
    internal static unsafe partial class NativeJobCore
    {
        // 成员分布（新增成员放进对应文件）：本文件放委托/结构体/ABI 描述、DLL 函数指针、关停闸门、批名与上下文池入口；
        // Loader 放 DLL 探测/装载/ABI 校验/NativeTranspiled 装载，Reload 放模块重载与导出解析，Settings 放代码侧配置，
        // Contexts 放上下文内存池与托管装箱，Callbacks 放执行回调工厂，Scheduling 放 Raw 调度原语，Exports 放
        // JobSystem_* 导出包装与 Profiler/Trace 桥，LayoutManifest 放布局指纹校验，DelegateCache 放委托缓存代次，
        // JobExceptions 放 Job 异常按 batch 录制与重抛。

        // 委托类型
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void JobFunc(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void IndexJobFunc(IntPtr context, int index);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void BatchJobFunc(IntPtr context, int startIndex, int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CleanupFunc(IntPtr context);

        // 显式批描述符（Exports.h JobBatchDesc 一一对应，Sequential 布局）
        // kind: 0=IJob 1=IJobFor 2=IJobParallelFor
        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct NativeJobBatchDesc
        {
            public byte Kind;
            public byte R0, R1, R2;
            public IntPtr Func;
            public IntPtr Context;
            public IntPtr Cleanup;
            public IntPtr Dependency;
            public int Length;
            public int BatchSize;
        }

        // 委托缓存
        internal sealed class DelegateCache { public readonly Delegate Delegate; public readonly IntPtr FuncPtr; public DelegateCache(Delegate del) { Delegate = del; FuncPtr = Marshal.GetFunctionPointerForDelegate(del); } }

        private static readonly CleanupFunc _cleanup = Cleanup;
        private static readonly IntPtr _cleanupPtr = Marshal.GetFunctionPointerForDelegate(_cleanup);
        internal static readonly CleanupFunc _managedCleanup = ManagedCleanup;
        internal static readonly IntPtr _managedCleanupPtr = Marshal.GetFunctionPointerForDelegate(_managedCleanup);

        internal static IntPtr CleanupPtr => _cleanupPtr;
        internal static IntPtr ManagedCleanupPtr => _managedCleanupPtr;

        // Matches the native copied-context prefix in Exports.cpp.
        private static readonly int ContextHeaderSize = 2 * IntPtr.Size;
        private const int MarshalledContextNativeTag = 0x4E415449;
        private const int MarshalledContextManagedTag = 0x4D414E41;
        private static int s_managedContextsEverAllocated;

        private struct TypedContextHeader
        {
            public int AllocationSize;
            public int PayloadOffset;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ReturnPooledJobContext(void* context)
        {
            if (context == null) return;
            byte* raw = (byte*)context - ContextHeaderSize;
            int size = *(int*)raw + ContextHeaderSize;
            int tag = *(int*)(raw + sizeof(int));
            if (tag == MarshalledContextNativeTag)
                ContextPool.ReturnNative((IntPtr)raw, size);
            else if (tag == MarshalledContextManagedTag)
                ContextPool.ReturnManaged((IntPtr)raw, size);
            else
                ContextPool.Return((IntPtr)raw, size);
        }

        internal static IntPtr PooledJobContextCleanupPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NativeDllHandle != IntPtr.Zero && _jobSystem_ReleaseJobContext != IntPtr.Zero
                && Volatile.Read(ref s_managedContextsEverAllocated) == 0 ? _jobSystem_ReleaseJobContext
                : (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&ReturnPooledJobContext;
        }

        // 重载回调注册表
        // 注册表（字段写入器 / adapter 指针 / 批表绑名）是按 `Type` 键存的指针快照，换句柄后必须重跑
        // 才会指向新模块；生成代码的 `EnsureNativeJobRegistrations()` 把自己登记在这里。
        private static readonly List<Action> _reloadCallbacks = new();

        /// <summary>登记一个"换过 NativeTranspiled 句柄后要重跑"的回调（幂等：同一方法只登记一次）。</summary>
        internal static void RegisterReloadCallback(Action callback)
        {
            if (callback == null) return;
            lock (_reloadCallbacks)
            {
                if (!_reloadCallbacks.Contains(callback)) _reloadCallbacks.Add(callback);
            }
        }

        /// <summary>当前登记的重载回调数（诊断/验收用）。</summary>
        internal static int ReloadCallbackCount
        {
            get { lock (_reloadCallbacks) return _reloadCallbacks.Count; }
        }

        /// <summary>
        /// 在候选模块上运行已登记的回调。回调可以登记后续回调。
        /// </summary>
        private static void RunReloadCallbacks()
        {
            Action[] snapshot;
            lock (_reloadCallbacks) snapshot = _reloadCallbacks.ToArray();
            foreach (var callback in snapshot) callback();
        }

        // 执行深度 / 当前 batch
        [ThreadStatic] private static ulong _currentBatchId;

        internal static bool IsExecutingJob => JobExecutionContext.Depth != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsureCanComplete()
        {
            if (IsExecutingJob)
                throw new InvalidOperationException("Complete cannot be called from an executing job. Pass the handle as a scheduling dependency.");
        }

        internal static ulong CurrentBatchId => NativeDllHandle != IntPtr.Zero && _jobSystem_GetCurrentBatchId != null
            ? _jobSystem_GetCurrentBatchId() : _currentBatchId;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnterJobExecution() => JobExecutionContext.Depth++;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitJobExecution() => JobExecutionContext.Depth--;

        // batchId → Job 名，供 native Dear ImGui Timeline 显示 Job 名。GUI 线程只读并发字典，无锁安全。
        private static readonly ConcurrentDictionary<ulong, string> _batchIdToJobName = new();
        // 仅当调试面板（LaunchDebuggerGUI）开启后才记录 batchId→名字，避免影响正常调度热路径
        private static volatile bool _debugNameCaptureEnabled;
        internal static bool DebugNameCaptureEnabled => _debugNameCaptureEnabled;

        // 记录当前 batch 对应的 Job 名（托管回调路径：执行线程上 native 已 set batch id）。
        internal static void RegisterCurrentBatchJobName(string name)
        {
            if (!_debugNameCaptureEnabled) return;
            ulong batchId = CurrentBatchId;
            if (batchId == 0) return;
            _batchIdToJobName[batchId] = name;
        }

        // 记录某个已调度 handle 的 Job 名（原生直跑路径：调度返回后立读 diagnosticId）。
        internal static void RegisterScheduledJobName(IntPtr handle, string name)
        {
            if (!_debugNameCaptureEnabled || handle == IntPtr.Zero || _jobSystem_GetDiagnosticBatchId == null)
                return;
            ulong id = _jobSystem_GetDiagnosticBatchId(handle);
            if (id != 0)
            {
                _batchIdToJobName.TryAdd(id, name);
            }
        }

        // 仅调试面板开启后才记录 batchId→Job名，避免影响正常调度热路径。
        internal static void SetDebugNameCapture(bool enabled) => _debugNameCaptureEnabled = enabled;

        // DLL 函数指针（纯 P/Invoke）
        private static IntPtr _nativeDll = IntPtr.Zero;
        internal readonly record struct JobContextWriter(Delegate Write, int Size);

        private sealed record TranspiledModule(IntPtr Handle, int Generation, string? Path, string? Size, string? Hash, ulong BindingsFingerprint,
            ConcurrentDictionary<Type, JobContextWriter> FieldWriters)
        {
            public ModuleUsage Usage { get; } = new();
            public bool HasIspc { get; init; }
        }

        private sealed class ModuleUsage
        {
            public long Started;
            public int Active;
        }

        private static TranspiledModule _module = new(IntPtr.Zero, 1, null, null, null, 0, new());
        private static readonly object ModuleGate = new();
        [ThreadStatic] private static TranspiledModule? _candidateModule;
        [ThreadStatic] private static List<(Type Type, IntPtr Pointer)>? _candidateBatchNames;
        [ThreadStatic] private static TranspiledModule? _scopedModule;
        [ThreadStatic] private static int _exportScopeDepth;
        private static int _reloading;
        private static int _nextModuleGeneration = 1;
        private static TranspiledModule CurrentModule => _scopedModule ?? _candidateModule ?? Volatile.Read(ref _module);
        internal static bool IsPreparingNativeReload => _candidateModule != null;

        internal static void EnterNativeExports(bool registration)
        {
            if (_candidateModule != null && !registration)
                throw new InvalidOperationException("Native dispatch is unavailable during candidate registration.");
            if (_exportScopeDepth++ != 0) return;
            lock (ModuleGate)
            {
                var module = CurrentModule;
                module.Usage.Started++;
                module.Usage.Active++;
                _scopedModule = module;
            }
        }

        internal static void ExitNativeExports()
        {
            if (--_exportScopeDepth != 0) return;
            lock (ModuleGate) _scopedModule!.Usage.Active--;
            _scopedModule = null;
        }

        internal static void RegisterJobFieldWriter(Type type, Delegate writer, int size)
        {
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
            var entry = new JobContextWriter(writer, size);
            if (_candidateModule is { } candidate)
            {
                candidate.FieldWriters[type] = entry;
                return;
            }
            lock (ModuleGate) _module.FieldWriters[type] = entry;
        }

        internal static bool TryGetJobFieldWriter(Type type, out JobContextWriter writer)
            => CurrentModule.FieldWriters.TryGetValue(type, out writer);

        internal static bool StageBatchName(Type type, IntPtr pointer)
        {
            if (_candidateBatchNames == null) return false;
            _candidateBatchNames.Add((type, pointer));
            return true;
        }
        private static int _shutdownRequested;
        // NativeDll 与生成内核均须匹配此 ABI（包含 ECS 逐实体过滤数据布局）。
        // ABI 7: 分配器回调携带 owner token（NativeContainers::UnsafeList 按 alignof(T) 分配并校验所有权）。
        private const uint ExpectedJobSystemAbiVersion = 7;
        // ABI 10: NativeContainers.h 的 UnsafeList 分配回调改为携带 owner token；
        // 旧生成内核仍按两参数调用回调，必须拒绝而不是在扩容时错位调用。
        private const uint ExpectedNativeTranspiledAbiVersion = 10;

        internal static IntPtr NativeDllHandle => Volatile.Read(ref _nativeDll);

        /// <summary>
        /// 是否在探测路径上找到了 NativeDll.dll 文件（与"是否成功加载"是两件事）。
        /// 用途：加载失败时区分"本机没构建原生库（回退托管后端是正常路径）"与
        /// "文件在、但装载失败（回退会把整轮运行换成另一个后端，必须显式失败）"。
        /// </summary>
        internal static bool NativeDllFileFound { get; private set; }


        private static delegate* unmanaged[Cdecl]<int, int> _jobSystem_Initialize;
        private static delegate* unmanaged[Cdecl]<int> _jobSystem_GetWorkerCount;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_Shutdown;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_PrewakeWorkers;
        // 可选导出（排空）：老 NativeDll 没有 ⇒ 保持 null（调用方按 false 处理）
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_DrainAll;
        private static delegate* unmanaged[Cdecl]<int, void> _jobSystem_ConfigureTilesPerWorker;
        private static delegate* unmanaged[Cdecl]<int, int, int, void> _jobSystem_ConfigureGuided;
        private static delegate* unmanaged[Cdecl]<int, void> _jobSystem_SetJobCostCacheEnabled;
        // 可选导出（老 DLL 没有 ⇒ null ⇒ 按名批表绑不上，行为 = 该 env 无效）。
        private static delegate* unmanaged[Cdecl]<byte*, IntPtr, int> _jobSystem_BindBatchName;
        private static delegate* unmanaged[Cdecl]<byte*, int, int> _jobSystem_TakeLastError;
        private static delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<int, int, ulong*, void*>, delegate* unmanaged[Cdecl]<void*, ulong, void>, void> _jobSystem_RegisterAllocator;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr> _jobSystem_Schedule;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, IntPtr, IntPtr> _jobSystem_ScheduleParallelForBatch;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, int, IntPtr, IntPtr> _jobSystem_ScheduleParallelForRange;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, IntPtr*, int> _jobSystem_ScheduleCopiedContext;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, int, int, int, int, IntPtr, IntPtr*, int> _jobSystem_ScheduleParallelForCopiedContext;
        // 可选导出（老 DLL 没有 ⇒ null ⇒ 退回上面那个，claim 被忽略）。
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, int, IntPtr, IntPtr> _jobSystem_ScheduleParallelForBatchEx;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr> _jobSystem_ScheduleFor;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr> _jobSystem_ScheduleForBatch;
        private static delegate* unmanaged[Cdecl]<IntPtr, void> _jobSystem_Complete;
        private static delegate* unmanaged[Cdecl]<IntPtr, byte*> _jobSystem_CompleteChecked;
        private static delegate* unmanaged[Cdecl]<IntPtr, void*, int, int, byte*> _jobSystem_RunBatchChecked;
        private static delegate* unmanaged[Cdecl]<IntPtr, void*, byte*> _jobSystem_RunSingleChecked;
        private static delegate* unmanaged[Cdecl]<IntPtr, int*, byte*> _jobSystem_CompleteWithPendingErrors;
        private static delegate* unmanaged[Cdecl]<IntPtr, byte*> _jobSystem_TakeCompletedError;
        private static delegate* unmanaged[Cdecl]<IntPtr, int> _jobSystem_HasCompletedError;
        private static delegate* unmanaged[Cdecl]<NativeJobBatchDesc*, int, IntPtr*, int> _jobSystem_ScheduleBatch;
        private static delegate* unmanaged[Cdecl]<NativeJobBatchDesc*, int, IntPtr*, int> _jobSystem_ScheduleBatchSingle;
        private static delegate* unmanaged[Cdecl]<IntPtr, ulong> _jobSystem_GetDiagnosticBatchId;
        private static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, void>, void> _jobSystem_RegisterCurrentBatchId;
        private static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, byte*, int, int>, delegate* unmanaged[Cdecl]<void>, void> _jobSystem_RegisterNameResolver;
        private static delegate* unmanaged[Cdecl]<IntPtr, void> _jobSystem_RetainHandle;
        private static delegate* unmanaged[Cdecl]<IntPtr, int> _jobSystem_IsCompleted;
        private static delegate* unmanaged[Cdecl]<IntPtr, void> _jobSystem_ReleaseHandle;
        private static delegate* unmanaged[Cdecl]<IntPtr*, int, void> _jobSystem_ReleaseHandles;
        private static delegate* unmanaged[Cdecl]<int, IntPtr> _jobSystem_RentJobContext;
        private static delegate* unmanaged[Cdecl]<IntPtr, int, void> _jobSystem_ReturnJobContext;
        private static IntPtr _jobSystem_ReleaseJobContext;
        private static delegate* unmanaged[Cdecl]<ulong> _jobSystem_GetCurrentBatchId;
        private static delegate* unmanaged[Cdecl]<IntPtr*, int, IntPtr> _jobSystem_CombineDependencies;
        // 可选导出（后加）：枚举组合句柄的传递依赖，用于公开 NativeJobHandle(IntPtr) 包装的异常收集。
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int, int> _jobSystem_CollectDependencyHandles;
        private static delegate* unmanaged[Cdecl]<NativeJobSystemStats*, void> _jobSystem_GetStats;
        private static delegate* unmanaged[Cdecl]<uint> _jobSystem_GetStatsSize;
        // 布局指纹（可选导出，老 DLL 为 null）：比字节数更能抓「同宽字段换序」。
        private static delegate* unmanaged[Cdecl]<ulong> _jobSystem_GetStatsLayoutFingerprint;
        // 诊断（句柄是否被确定性回收）：老 NativeDll.dll 无此导出 ⇒ 用 TryGetExport，缺失时上层报告"不可用"。
        private static delegate* unmanaged[Cdecl]<long> _jobSystem_GetLiveHandleCount;
        private static delegate* unmanaged[Cdecl]<ulong*, int, void> _jobSystem_GetHandleGenCounters;
        // N12 `ENTJOY_WAKE_POLL` 生效证据（可选导出，老 DLL 为 null）。
        private static delegate* unmanaged[Cdecl]<ulong*, ulong*, void> _jobSystem_GetWakePollCounters;
        // 认领几何生效证据（可选导出，老 DLL 为 null）。
        private static delegate* unmanaged[Cdecl]<ulong*, ulong*, ulong*, void> _jobSystem_GetClaimGeomCounters;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_ResetStats;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_ReportStartup;
        private static delegate* unmanaged[Cdecl]<int, int, int, void> _jobSystem_ConfigureClaim;
        // 代码侧配置（设置名 + 值）；环境变量只在未覆盖时作兜底。
        private static delegate* unmanaged[Cdecl]<byte*, byte*, int> _jobSystem_ConfigureSetting;
        private static delegate* unmanaged[Cdecl]<byte*, byte*> _jobSystem_GetSettingValue;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_ReportSummary;
        private static delegate* unmanaged[Cdecl]<int, void> _jobSystem_SetTimingDiagnostics;
        private static delegate* unmanaged[Cdecl]<int, void> _jobSystem_SetMainThreadAssist;
        private static delegate* unmanaged[Cdecl]<int, void> _jobSystem_SetWorkerAffinity;
        private static delegate* unmanaged[Cdecl]<void> _jobSystem_LaunchGUI;
        private static delegate* unmanaged[Cdecl]<byte*, uint, void> _jobSystem_RecordDirectCall;
        private static delegate* unmanaged[Cdecl]<byte*, uint, ulong> _jobSystem_BeginDirectCall;
        private static delegate* unmanaged[Cdecl]<ulong, void> _jobSystem_EndDirectCall;
        // Profiler 函数指针
        private static delegate* unmanaged[Cdecl]<int, void> _profiler_SetEnabled;
        private static delegate* unmanaged[Cdecl]<int> _profiler_IsEnabled;
        private static delegate* unmanaged[Cdecl]<ProfilerEntry*, int, int> _profiler_ReadAll;
        private static delegate* unmanaged[Cdecl]<void> _profiler_Clear;
        private static delegate* unmanaged[Cdecl]<int, void> _trace_SetEnabled;
        private static delegate* unmanaged[Cdecl]<int> _trace_IsEnabled;
        private static delegate* unmanaged[Cdecl]<NativeTraceEvent*, int, int> _trace_ReadAll;
        private static delegate* unmanaged[Cdecl]<ulong> _trace_DroppedEvents;
        private static delegate* unmanaged[Cdecl]<void> _trace_Clear;

        private static IntPtr LoadNativeLibrary(string path)
            => NativeLibrary.Load(Path.GetFullPath(path), typeof(NativeJobCore).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);

        private static bool TryLoadNative(string path, out IntPtr handle, out string error)
        {
            handle = IntPtr.Zero;
            error = string.Empty;
            try
            {
                handle = LoadNativeLibrary(path);
                if (handle != IntPtr.Zero)
                    return true;
                error = $"LoadLibraryEx returned NULL (Win32 {Marshal.GetLastPInvokeError()})";
                return false;
            }
            catch (Exception ex)
            {
                handle = IntPtr.Zero;
                error = $"{ex.GetType().Name}: {ex.Message} (Win32 {Marshal.GetLastPInvokeError()})";
                return false;
            }
        }


        // 当前批次由原生 TLS 保存；托管异常和调试路径按需读取。
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void SetCurrentBatchId(ulong batchId) => _currentBatchId = batchId;

        internal static void RegisterCurrentBatchIdCallback()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_RegisterCurrentBatchId == null) return;
            // 没有 TLS 查询导出的原生库使用回调保持异常归属。
            if (_jobSystem_GetCurrentBatchId == null)
            {
                _jobSystem_RegisterCurrentBatchId(&SetCurrentBatchId);
            }
            else _jobSystem_RegisterCurrentBatchId(null);
            if (_jobSystem_RegisterNameResolver != null)
                _jobSystem_RegisterNameResolver(&ResolveBatchJobName, &ClearBatchJobNames);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int ResolveBatchJobName(ulong batchId, byte* buf, int bufLen)
        {
            if (buf == null || bufLen <= 0) return 0;
            if (_batchIdToJobName.TryGetValue(batchId, out var name) && !string.IsNullOrEmpty(name))
            {
                int n = Math.Min(name.Length, bufLen - 1);
                for (int i = 0; i < n; i++) buf[i] = (byte)name[i];
                buf[n] = 0;
                return n;
            }
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ClearBatchJobNames()
        {
            _batchIdToJobName.Clear();
            _debugNameCaptureEnabled = false;
        }

        // 关闭
        internal static bool CanShutdown()
        {
            if (!IsExecutingJob && CurrentBatchId == 0) return true;
            Console.Error.WriteLine("[JobSystem] Shutdown() called from an executing job — rejected.");
            return false;
        }

        internal static bool SafeShutdown()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_Shutdown == null) return true;
            if (!CanShutdown()) return false;
            int previous = Interlocked.CompareExchange(ref _shutdownRequested, 1, 0);
            if (previous != 0) return previous == 2;
            NativeHandleStorage.SetAccepting(false);
            DumpTimingDiagnosticsIfRequested();
            JobSystem_Shutdown();
            NativeHandleStorage.ReleaseAll();
            Volatile.Write(ref _shutdownRequested, 2);
            return true;
        }

        internal static void ResetShutdownGate()
        {
            NativeHandleStorage.SetAccepting(true);
            Interlocked.Exchange(ref _shutdownRequested, 0);
        }

    private static void DumpTimingDiagnosticsIfRequested()
    {
        if (GetSettingValue("ENTJOY_DIAG_TIMING") != "1") return;
            NativeJobSystemStats s = JobSystem_GetStats();
            static double us(ulong ns) => ns / 1000.0;
            Console.WriteLine("[TIMING] 注意: reservoir 混合 build+query 批次; P50 偏 build(批数多), P99/max + slowBatch 由 query 主导");
            Console.WriteLine($"[TIMING] samples={s.TimingSampleCount} dropped={s.TimingSamplesDropped}");
            Console.WriteLine($"[TIMING] batchTotal    p50={us(s.BatchTotalP50Ns):F1} p95={us(s.BatchTotalP95Ns):F1} p99={us(s.BatchTotalP99Ns):F1} max={us(s.BatchTotalMaxNs):F1} us  (原生侧单batch总耗时分布)");
            Console.WriteLine($"[TIMING] submit2First  p50={us(s.SubmitToFirstWorkerP50Ns):F1} max={us(s.SubmitToFirstWorkerMaxNs):F1} us  (调度→首个worker认领 = wake)");
            Console.WriteLine($"[TIMING] workerSpread  p50={us(s.WorkerStartSpreadP50Ns):F1} max={us(s.WorkerStartSpreadMaxNs):F1} us  (首worker→末worker开始)");
            Console.WriteLine($"[TIMING] executionSpan p50={us(s.ExecutionSpanP50Ns):F1} max={us(s.ExecutionSpanMaxNs):F1} us  (首tile开始→末tile结束 = 纯C++执行段)");
            Console.WriteLine($"[TIMING] maxRange      p50={us(s.MaxRangeP50Ns):F1} p95={us(s.MaxRangeP95Ns):F1} max={us(s.MaxRangeMaxNs):F1} us  (单tile执行耗时分布 = 执行地板)");
            Console.WriteLine($"[TIMING] slowBatch     id={s.SlowBatchId} total={us(s.SlowBatchTotalNs):F1} submit2First={us(s.SlowSubmitToFirstWorkerNs):F1} spread={us(s.SlowWorkerStartSpreadNs):F1} execSpan={us(s.SlowExecutionSpanNs):F1} maxRange={us(s.SlowMaxRangeNs):F1} assistTiles={s.SlowAssistTiles} coreMigrations={s.SlowCoreMigrations} (最慢批次=query 分解)");
            Console.WriteLine($"[TIMING] ewma          wakeLatency={us(s.WakeLatencyEwmaNs):F1} submit2First={us(s.SubmitToFirstWorkerEwmaNs):F1} workerSpread={us(s.WorkerStartSpreadEwmaNs):F1} lastTileToDone={us(s.LastTileToTopologyDoneEwmaNs):F1} us | assistExecPct={s.AssistExecPctEwma}% | prewake={s.PrewakeCount} parkWake={s.ParkWakeCount}");
        }

    }
}
