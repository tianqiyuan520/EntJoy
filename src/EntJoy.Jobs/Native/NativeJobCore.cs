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
        // 成员分布（新增成员放进对应文件）：本文件放委托/结构体/ABI 描述、关停闸门、分桶上下文分配器、
        // 回调工厂与 Raw 调度助手；Loader 放 DLL 探测/装载/ABI 校验/NativeTranspiled 装载，Exports 放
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
            public bool HasUnscopedExports;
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
        private const uint ExpectedJobSystemAbiVersion = 5;
        private const uint ExpectedNativeTranspiledAbiVersion = 8;

        internal static IntPtr NativeDllHandle => Volatile.Read(ref _nativeDll);

        /// <summary>
        /// 是否在探测路径上找到了 NativeDll.dll 文件（与"是否成功加载"是两件事）。
        /// 用途：加载失败时区分"本机没构建原生库（回退托管后端是正常路径）"与
        /// "文件在、但装载失败（回退会把整轮运行换成另一个后端，必须显式失败）"。
        /// </summary>
        internal static bool NativeDllFileFound { get; private set; }

        /// <summary>
        /// 再尝试一次装载。ModuleInitializer 在程序集装载早期运行，此时宿主可能仍在初始化，
        /// `LoadLibraryExW` 会以 ERROR_DLL_INIT_FAILED 瞬态失败，这里给第二次机会。
        /// </summary>
        internal static bool TryReloadNative()
        {
            if (NativeDllHandle != IntPtr.Zero) return true;
            LoadNativeDll();
            return NativeDllHandle != IntPtr.Zero;
        }

        /// <summary>等所有已提交 job 跑完并物理退役（不关 worker）。false = 当前 NativeDll 没有该导出。</summary>
        internal static bool DrainAllCore()
        {
            if (!HasDrainAll) return false;
            _jobSystem_DrainAll();
            return true;
        }

        /// <summary>该 NativeDll 是否提供排空导出。</summary>
        internal static bool HasDrainAll => NativeDllHandle != IntPtr.Zero && _jobSystem_DrainAll != null;

        /// <summary>
        /// 在派发暂停后，用新文件名载入并验证候选模块，再发布新句柄和注册表。
        /// 已排空且无裸导出借用的模块在发布新模块后释放。
        /// </summary>
        /// <returns>成功 = `Swapped`；其余为带原因的拒绝，不抛异常。</returns>
        internal static NativeReloadResult ReloadNativeTranspiledCore(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentNullException(nameof(path));
            if (IsExecutingJob || CurrentBatchId != 0 || _scopedModule != null || Interlocked.CompareExchange(ref _reloading, 1, 0) != 0)
                return NativeReloadResult.Refuse(NativeReloadOutcome.Busy, "Reload requires a safe point outside job execution.", false, DelegateCacheGeneration);
            try { return ReloadModule(path); }
            finally { Volatile.Write(ref _reloading, 0); }
        }

        private static NativeReloadResult ReloadModule(string path)
        {
            if (!File.Exists(path))
                return NativeReloadResult.Refuse(NativeReloadOutcome.FileNotFound,
                    $"NativeTranspiled not found for reload: {path}", false, DelegateCacheGeneration);

            TranspiledModule candidate;
            try
            {
                candidate = LoadNativeTranspiledModule(path);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[HOTRELOAD] REFUSED: loading '{path}' failed: {ex.GetType().Name}: {ex.Message}");
                return NativeReloadResult.Refuse(NativeReloadOutcome.LoadFailed,
                    $"loading '{path}' failed: {ex.GetType().Name}: {ex.Message}", false, DelegateCacheGeneration);
            }

            bool published = false;
            try
            {
                TranspiledModule current;
                long dispatchVersion;
                bool active;
                lock (ModuleGate)
                {
                    current = _module;
                    dispatchVersion = current.Usage.Started;
                    active = current.Usage.Active != 0;
                }
                if (candidate.Handle == current.Handle)
                    return new NativeReloadResult(NativeReloadOutcome.NoChange, "", false, current.Generation);
                if (active)
                    return NativeReloadResult.Refuse(NativeReloadOutcome.Busy,
                        "Native exports are in use. Retry from a dispatch safe point.", false, current.Generation);
                if (current.Handle != IntPtr.Zero && candidate.BindingsFingerprint != current.BindingsFingerprint)
                    return NativeReloadResult.Refuse(NativeReloadOutcome.LayoutMismatch,
                        "Generated bindings changed. Reload the managed assembly with its native kernels.", false, current.Generation);
                LayoutVerdict layout = CheckComponentLayoutManifest(path);
                if (!layout.Ok)
                    return NativeReloadResult.Refuse(layout.Outcome, layout.Message, false, DelegateCacheGeneration);
                if (!DrainAllCore())
                    return NativeReloadResult.Refuse(NativeReloadOutcome.DrainNotAvailable,
                        "NativeDll does not support draining in-flight jobs.", false, DelegateCacheGeneration);

                lock (ModuleGate)
                {
                    candidate = candidate with { Generation = ++_nextModuleGeneration };
                }
                _candidateBatchNames = new();
                _candidateModule = candidate;
                try { RunReloadCallbacks(); }
                catch (Exception ex)
                {
                    return NativeReloadResult.Refuse(NativeReloadOutcome.RegistrationFailed,
                        $"{ex.GetType().Name}: {ex.Message}", true, Volatile.Read(ref _module).Generation);
                }
                finally { _candidateModule = null; }

                bool releaseCurrent;
                lock (ModuleGate)
                {
                    if (!ReferenceEquals(current, _module) || current.Usage.Started != dispatchVersion)
                        return NativeReloadResult.Refuse(NativeReloadOutcome.Busy,
                            "Native bindings or dispatch changed while preparing the candidate.", true, _module.Generation);
                    foreach (var (type, writer) in current.FieldWriters)
                        candidate.FieldWriters.TryAdd(type, writer);
                    foreach (var (type, pointer) in _candidateBatchNames)
                        JobSystem_BindBatchName(type.Name, pointer);
                    Volatile.Write(ref _module, candidate);
                    published = true;
                    releaseCurrent = !current.Usage.HasUnscopedExports;
                }
                if (releaseCurrent) ReleaseTranspiledModule(current.Handle);
                return new NativeReloadResult(NativeReloadOutcome.Swapped, "", true, candidate.Generation);
            }
            finally
            {
                _candidateBatchNames = null;
                if (!published && !candidate.Usage.HasUnscopedExports)
                    ReleaseTranspiledModule(candidate.Handle);
            }
        }

        /// <summary>
        /// 在当前 NativeTranspiled 句柄上按名解析导出函数地址（adapter 自身即导出，无需取址函数）。
        /// 名字不存在时由 <see cref="NativeLibrary.GetExport"/> 抛异常，显式失败而不是返回零。
        /// </summary>
        internal static IntPtr GetNativeExportPtr(string entryPointName)
        {
            lock (ModuleGate)
            {
                var module = CurrentModule;
                var pointer = GetNativeExportPtr(module.Handle, entryPointName);
                module.Usage.HasUnscopedExports = true;
                return pointer;
            }
        }

        internal static void ValidateNativeExport(string entryPointName)
            => GetNativeExportPtr((_scopedModule ?? throw new InvalidOperationException("A native export scope is required.")).Handle, entryPointName);

        internal static void ValidateNativeBindings(ulong expectedFingerprint)
        {
            if (CurrentModule.BindingsFingerprint != expectedFingerprint)
                throw new InvalidOperationException("NativeTranspiled was built for different managed bindings. Rebuild the managed assembly and its native kernels together.");
        }

        private static IntPtr GetNativeExportPtr(IntPtr handle, string entryPointName)
        {
            if (string.IsNullOrEmpty(entryPointName))
                throw new ArgumentNullException(nameof(entryPointName));
            if (handle == IntPtr.Zero)
                throw new DllNotFoundException("No compatible NativeTranspiled module is loaded.");
            IntPtr address = NativeLibrary.GetExport(handle, entryPointName);
            if (address == IntPtr.Zero)
                throw new InvalidOperationException($"NativeTranspiled export '{entryPointName}' resolved to NULL.");
            return address;
        }

        // 代码侧配置：设置名是 UTF-8 字面量，原生只存指针内容副本。
        internal static bool ConfigureSetting(string name, string? value)
        {
            if (NativeDllHandle == IntPtr.Zero || _jobSystem_ConfigureSetting == null) return false;
            IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(name);
            IntPtr valuePtr = value == null ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                return _jobSystem_ConfigureSetting((byte*)namePtr, (byte*)valuePtr) != 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
                if (valuePtr != IntPtr.Zero) Marshal.FreeCoTaskMem(valuePtr);
            }
        }

        internal static string? GetSettingValue(string name)
        {
            if (NativeDllHandle == IntPtr.Zero || _jobSystem_GetSettingValue == null) return null;
            IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(name);
            try
            {
                byte* raw = _jobSystem_GetSettingValue((byte*)namePtr);
                return raw == null ? null : Marshal.PtrToStringUTF8((IntPtr)raw);
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
            }
        }

        /// <summary>按名解析 NativeTranspiled 导出地址；模块不存在或导出缺失时返回 false。</summary>
        internal static bool TryGetNativeTranspiledExport(string entryPointName, out IntPtr address)
        {
            address = IntPtr.Zero;
            IntPtr handle = CurrentModule.Handle;
            return handle != IntPtr.Zero && NativeLibrary.TryGetExport(handle, entryPointName, out address);
        }

        internal static bool HasNativeTranspiledModule
            => CurrentModule.Handle != IntPtr.Zero;

        internal static bool HasNativeIspcKernels => CurrentModule.HasIspc;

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
        private static delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<int, void*>, delegate* unmanaged[Cdecl]<void*, void>, void> _jobSystem_RegisterAllocator;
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

        // 上下文内存池
        internal static unsafe class ContextPool
        {
            private const int BucketShift = 6;
            private const int MaxBucket = 64;
            private struct Bucket { public IntPtr Head; public int Count; public int Gate; }
            private static readonly Bucket[] _buckets = new Bucket[MaxBucket];
            private static readonly object ManagedTrackingGate = new();
            private static readonly HashSet<IntPtr> ManagedAllocations = new();
            private static int _managedAllocationCount;

            private static IntPtr TrackManaged(IntPtr ptr)
            {
                lock (ManagedTrackingGate)
                {
                    ManagedAllocations.Add(ptr);
                    Volatile.Write(ref _managedAllocationCount, ManagedAllocations.Count);
                }
                return ptr;
            }

            private static bool UntrackManaged(IntPtr ptr)
            {
                if (Volatile.Read(ref _managedAllocationCount) == 0) return false;
                lock (ManagedTrackingGate)
                {
                    if (!ManagedAllocations.Remove(ptr)) return false;
                    Volatile.Write(ref _managedAllocationCount, ManagedAllocations.Count);
                    return true;
                }
            }

            private static void Enter(ref int gate)
            {
                var spin = new SpinWait();
                while (Interlocked.CompareExchange(ref gate, 1, 0) != 0) spin.SpinOnce();
            }

            private static int GetBucketIndex(int size)
            {
                return size > 0 && size <= (MaxBucket << BucketShift)
                    ? (size - 1) >> BucketShift : -1;
            }

            private static int GetBucketAllocSize(int idx)
            {
                return (idx + 1) << BucketShift;
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public static IntPtr Rent(int size) => Rent(size, out _);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public static IntPtr Rent(int size, out bool nativeAllocated)
            {
                nativeAllocated = false;
                if (NativeDllHandle != IntPtr.Zero && _jobSystem_RentJobContext != null)
                {
                    IntPtr ptr = _jobSystem_RentJobContext(size);
                    if (ptr == IntPtr.Zero) throw new OutOfMemoryException();
                    nativeAllocated = true;
                    return ptr;
                }
                int idx = GetBucketIndex(size);
                if (idx < 0) return TrackManaged(Marshal.AllocHGlobal(size));
                ref var bucket = ref _buckets[idx];
                Enter(ref bucket.Gate);
                try
                {
                    if (bucket.Head != IntPtr.Zero)
                    {
                        IntPtr ptr = bucket.Head;
                        bucket.Head = *(IntPtr*)ptr;
                        bucket.Count--;
                        return TrackManaged(ptr);
                    }
                }
                finally { Volatile.Write(ref bucket.Gate, 0); }
                return TrackManaged(Marshal.AllocHGlobal(GetBucketAllocSize(idx)));
            }

            public static void Return(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                if (UntrackManaged(ptr)) { ReturnManagedCore(ptr, size); return; }
                ReturnNative(ptr, size);
            }

            public static void ReturnNative(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                // 原模块未卸载时函数指针仍有效；卸载后宁可不释放也不能用错误分配器释放。
                if (_jobSystem_ReturnJobContext != null) _jobSystem_ReturnJobContext(ptr, size);
            }

            public static void ReturnManaged(IntPtr ptr, int size)
            {
                if (ptr == IntPtr.Zero) return;
                UntrackManaged(ptr);
                ReturnManagedCore(ptr, size);
            }

            private static void ReturnManagedCore(IntPtr ptr, int size)
            {
                int idx = GetBucketIndex(size);
                if (idx < 0) { Marshal.FreeHGlobal(ptr); return; }
                ref var bucket = ref _buckets[idx];
                const int MaxPerBucket = 256;
                Enter(ref bucket.Gate);
                try
                {
                    if (bucket.Count < MaxPerBucket)
                    {
                        *(IntPtr*)ptr = bucket.Head;
                        bucket.Head = ptr;
                        bucket.Count++;
                        return;
                    }
                }
                finally { Volatile.Write(ref bucket.Gate, 0); }
                Marshal.FreeHGlobal(ptr);
            }
        }

        // 辅助方法

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool JobHasManagedReferences<T>() where T : struct
            => RuntimeHelpers.IsReferenceOrContainsReferences<T>();

        // 含托管引用的作业必须装箱才能跨原生执行存活；装箱体按 T 复用，
        // 否则每次 Schedule 都新分配一个（稳态分配契约要求零）。
        private interface IManagedJobBox
        {
            void ReturnToPool();
        }

        private sealed class ManagedJobBox<T> : IManagedJobBox where T : struct
        {
            public T Job;

            public ManagedJobBox(T job)
            {
                Job = job;
            }

            public void ReturnToPool() => ManagedJobBoxPool<T>.Return(this);
        }

        private static class ManagedJobBoxPool<T> where T : struct
        {
            private static readonly object Gate = new();
            private static readonly Stack<ManagedJobBox<T>> Free = new();

            public static ManagedJobBox<T> Rent(ref T job)
            {
                ManagedJobBox<T> box = null;
                lock (Gate) { if (Free.Count > 0) box = Free.Pop(); }
                if (box == null) box = new ManagedJobBox<T>(job);
                else box.Job = job;
                return box;
            }

            public static void Return(ManagedJobBox<T> box)
            {
                box.Job = default;      // 断开引用：池不能长期持有用户对象
                lock (Gate) { Free.Push(box); }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe static ref T GetJob<T>(IntPtr ctx, bool managedContext) where T : struct
        {
            if (managedContext)
            {
                return ref GetManagedJob<T>(ctx);
            }

            return ref Unsafe.AsRef<T>((void*)ctx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref T GetManagedJob<T>(IntPtr ctx) where T : struct
        {
            var handle = GCHandle.FromIntPtr(ctx);
            var box = (ManagedJobBox<T>)handle.Target;
            return ref box.Job;
        }

        internal static IntPtr AllocManagedContext<T>(ref T job) where T : struct
        {
            var handle = GCHandle.Alloc(ManagedJobBoxPool<T>.Rent(ref job), GCHandleType.Normal);
            return GCHandle.ToIntPtr(handle);
        }

        internal static void ManagedCleanup(IntPtr ctx)
        {
            if (ctx == IntPtr.Zero) return;
            // job 完整结束点（RunBatchCleanup 只认领一次，在所有 tile 之后）：
            // 释放本 ctx 的写声明与读声明。两者都必须在 job 完成点释放：
            // 主线程访问不再被拦截（契约见 Runtime-Contracts）。
            SafetyHandleManager.ReleaseJobDeclarations(ctx);
            var handle = GCHandle.FromIntPtr(ctx);
            if (handle.IsAllocated)
            {
                // 先归还装箱体再释放 GCHandle：Free 之后 Target 不可再访问。
                if (handle.Target is IManagedJobBox pooled) pooled.ReturnToPool();
                handle.Free();
            }
        }

        internal unsafe static IntPtr AllocContext<T>(ref T job) where T : struct
        {
            int size = Unsafe.SizeOf<T>();
            int alignment = ValueAlignment<T>.Bytes;
            int totalSize = checked(size + sizeof(TypedContextHeader) + UnsafeUtility.AlignmentPadding(alignment));
            long t0 = CSharpPhaseDiag.Sampling("ctx.alloc") ? CSharpPhaseDiag.Now() : 0;
            byte* raw = (byte*)ContextPool.Rent(totalSize);
            var jobPtr = (byte*)UnsafeUtility.AlignAddress((nuint)(raw + sizeof(TypedContextHeader)), alignment);
            *((TypedContextHeader*)jobPtr - 1) = new TypedContextHeader
            {
                AllocationSize = totalSize,
                PayloadOffset = (int)(jobPtr - raw)
            };
            Unsafe.CopyBlockUnaligned(ref *jobPtr, ref Unsafe.As<T, byte>(ref job), (uint)size);
            if (t0 != 0) CSharpPhaseDiag.Add("ctx.alloc", CSharpPhaseDiag.Us(t0, CSharpPhaseDiag.Now()));
            return (IntPtr)jobPtr;
        }

        /// <summary>
        /// 按生成代码的逐字段布局租一块 ctx（供原生 adapter 直调）。
        /// 使用原生 copied-context 的长度前缀，由 <see cref="PooledJobContextCleanupPtr"/> 归还。
        /// 调用方随后用生成代码的 `JobFieldWriter&lt;T&gt;` 把字段写进返回指针（布局与 C++ adapter 的偏移一致）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe static IntPtr RentMarshalledContext(int contextSize)
        {
            if (contextSize <= 0) return IntPtr.Zero;
            int totalSize = checked(contextSize + ContextHeaderSize);
            IntPtr dataPtr = ContextPool.Rent(totalSize, out bool nativeAllocated);
            *(int*)dataPtr = contextSize;
            *(int*)((byte*)dataPtr + sizeof(int)) =
                nativeAllocated ? MarshalledContextNativeTag : MarshalledContextManagedTag;
            if (!nativeAllocated)
                Volatile.Write(ref s_managedContextsEverAllocated, 1);
            return (IntPtr)((byte*)dataPtr + ContextHeaderSize);
        }

        internal unsafe static void Cleanup(IntPtr dataPtr)
        {
            if (dataPtr == IntPtr.Zero) return;
            // job 完整结束点（RunBatchCleanup 只认领一次，在所有 tile 之后）：
            // 释放本 ctx 的写声明与读声明（理由同 ManagedCleanup：按 tile 释放会提前清空兄弟 tile 的读者计数）。
            SafetyHandleManager.ReleaseJobDeclarations(dataPtr);
            var header = *((TypedContextHeader*)dataPtr - 1);
            ContextPool.Return(dataPtr - header.PayloadOffset, header.AllocationSize);
        }

        // 回调工厂
        internal unsafe static JobFunc CreateJobCallback<T>() where T : struct, IJob
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long start = 0;
                    if (JobProfiler.Enabled) start = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute();
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long end = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, start, end, threadId, 0); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static IndexJobFunc CreateForCallback<T>() where T : struct, IJobFor
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int i) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long start = 0;
                    if (JobProfiler.Enabled) start = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute(i);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long end = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, start, end, threadId, 1); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static BatchJobFunc CreateParallelForIndexCallback<T>() where T : struct, IJobParallelFor
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int start, int count) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long startTicks = 0;
                    if (JobProfiler.Enabled) startTicks = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    int end = start + count;
                    for (int i = start; i < end; i++) job.Execute(i);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long endTicks = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, startTicks, endTicks, threadId, 2); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static BatchJobFunc CreateParallelForBatchCallback<T>() where T : struct, IJobParallelForBatch
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int start, int count) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long startTicks = 0;
                    if (JobProfiler.Enabled) startTicks = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute(start, count);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long endTicks = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, startTicks, endTicks, threadId, 3); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        // 低级原语
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static NativeJobHandle ScheduleCopiedRaw(IntPtr funcPtr, IntPtr source, int bytes, NativeJobHandle? dependsOn)
        {
            ValidateContextSource(source, bytes);
            if (_jobSystem_ScheduleCopiedContext == null)
                return ScheduleRaw(funcPtr, RentCopiedContext(source, bytes), PooledJobContextCleanupPtr, dependsOn);
            IntPtr handle;
            using (var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn))
                CheckCopiedSchedule(_jobSystem_ScheduleCopiedContext(funcPtr, source, bytes, dependencyLease.Handle, &handle));
            return NativeHandleStorage.Create(RequireScheduledHandle(handle));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static NativeJobHandle ScheduleParallelForCopiedRaw(IntPtr funcPtr, IntPtr source, int bytes,
            int length, int batchSize, NativeJobHandle? dependsOn, ClaimPolicy claim, bool indexedRanges)
        {
            ValidateContextSource(source, bytes);
            if (_jobSystem_ScheduleParallelForCopiedContext == null)
                return ScheduleParallelForBatchRaw(funcPtr, RentCopiedContext(source, bytes), PooledJobContextCleanupPtr,
                    length, batchSize, dependsOn, claim, indexedRanges);
            long t0 = CSharpPhaseDiag.Sampling("parfor.pinvoke") ? CSharpPhaseDiag.Now() : 0;
            IntPtr handle;
            using (var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn))
                CheckCopiedSchedule(_jobSystem_ScheduleParallelForCopiedContext(funcPtr, source, bytes, length, batchSize,
                    (int)claim, indexedRanges ? 1 : 0, dependencyLease.Handle, &handle));
            var result = NativeHandleStorage.Create(RequireScheduledHandle(handle));
            if (t0 != 0) CSharpPhaseDiag.Add("parfor.pinvoke", CSharpPhaseDiag.Us(t0, CSharpPhaseDiag.Now()));
            return result;
        }

        private static void ValidateContextSource(IntPtr source, int bytes)
        {
            if (bytes < 0 || bytes > int.MaxValue - ContextHeaderSize) throw new ArgumentOutOfRangeException(nameof(bytes));
            if (bytes > 0 && source == IntPtr.Zero) throw new ArgumentNullException(nameof(source));
        }

        private static IntPtr RentCopiedContext(IntPtr source, int bytes)
        {
            IntPtr context = RentMarshalledContext(bytes);
            if (bytes > 0) Unsafe.CopyBlockUnaligned((void*)context, (void*)source, (uint)bytes);
            return context;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>取走原生侧记录的最后一条失败原因；通道不存在或为空时返回 null。</summary>
        private static unsafe string TakeNativeScheduleError()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_TakeLastError == null) return null;
            const int kCapacity = 512;
            byte* buffer = stackalloc byte[kCapacity];
            int n = _jobSystem_TakeLastError(buffer, kCapacity);
            return n > 0 ? System.Text.Encoding.UTF8.GetString(buffer, n) : null;
        }

        private static void CheckCopiedSchedule(int status)
        {
            if (status == 0) return;
            string reason = TakeNativeScheduleError();
            string suffix = reason != null ? " Native: " + reason : string.Empty;
            if (status == 2) throw new OutOfMemoryException("Native job context allocation failed." + suffix);
            if (status == 1) throw new ArgumentException("Invalid native job context source, size or output." + suffix);
            throw new InvalidOperationException("Native copied-context job submission failed." + suffix);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        /// <summary>
        /// 调度返回空句柄只可能来自原生侧拒绝/异常（关停期走的是"已完成句柄"，不是 0）。
        /// 直接返回 default 会让调用方拿到 IsCompleted==true 的假句柄 ⇒ 作业从未执行却无人知晓。
        /// </summary>
        private static IntPtr RequireScheduledHandle(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                string reason = TakeNativeScheduleError();
                throw new InvalidOperationException(
                    "Native job scheduling returned a null handle; the job was not submitted."
                    + (reason != null ? " Native: " + reason : string.Empty));
            }
            return handle;
        }

        internal static NativeJobHandle ScheduleRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, NativeJobHandle? dependsOn = null)
        {
            IntPtr handle;
            try
            {
                using var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn);
                handle = JobSystem_Schedule(funcPtr, contextPtr, cleanupPtr, dependencyLease.Handle);
            }
            catch { CleanupUnsubmittedContext(contextPtr, cleanupPtr); throw; }
            return NativeHandleStorage.Create(RequireScheduledHandle(handle));
        }

        internal static NativeJobHandle ScheduleForRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, NativeJobHandle? dependsOn = null)
        {
            IntPtr handle;
            try
            {
                using var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn);
                handle = JobSystem_ScheduleFor(funcPtr, contextPtr, cleanupPtr, length, dependencyLease.Handle);
            }
            catch { CleanupUnsubmittedContext(contextPtr, cleanupPtr); throw; }
            return NativeHandleStorage.Create(RequireScheduledHandle(handle));
        }

        internal static NativeJobHandle ScheduleForBatchRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, NativeJobHandle? dependsOn = null)
        {
            IntPtr handle;
            try
            {
                using var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn);
                handle = JobSystem_ScheduleForBatch(funcPtr, contextPtr, cleanupPtr, length, dependencyLease.Handle);
            }
            catch { CleanupUnsubmittedContext(contextPtr, cleanupPtr); throw; }
            return NativeHandleStorage.Create(RequireScheduledHandle(handle));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static NativeJobHandle ScheduleParallelForBatchRaw(IntPtr funcPtr, IntPtr contextPtr, IntPtr cleanupPtr, int length, int batchSize, NativeJobHandle? dependsOn = null, ClaimPolicy claim = ClaimPolicy.Auto, bool indexedRanges = false)
        {
            long t0 = CSharpPhaseDiag.Sampling("parfor.pinvoke") ? CSharpPhaseDiag.Now() : 0;
            IntPtr handle;
            try
            {
                using var dependencyLease = RetainedNativeDependency.RequireForSchedule(dependsOn);
                handle = indexedRanges && _jobSystem_ScheduleParallelForRange != null
                    ? _jobSystem_ScheduleParallelForRange(funcPtr, contextPtr, cleanupPtr, length, batchSize, (int)claim, dependencyLease.Handle)
                    : (claim == ClaimPolicy.Auto)
                    ? JobSystem_ScheduleParallelForBatch(funcPtr, contextPtr, cleanupPtr, length, batchSize, dependencyLease.Handle)
                    : JobSystem_ScheduleParallelForBatchEx(funcPtr, contextPtr, cleanupPtr, length, batchSize, (int)claim, dependencyLease.Handle);
            }
            catch { CleanupUnsubmittedContext(contextPtr, cleanupPtr); throw; }
            var ret = NativeHandleStorage.Create(RequireScheduledHandle(handle));
            if (t0 != 0) CSharpPhaseDiag.Add("parfor.pinvoke", CSharpPhaseDiag.Us(t0, CSharpPhaseDiag.Now()));
            return ret;
        }

        // Raw 调度从入口接管上下文；所有权登记发生在原生提交之后，不能再次清理。
        private static void CleanupUnsubmittedContext(IntPtr context, IntPtr cleanup)
        {
            if (cleanup != IntPtr.Zero)
                ((delegate* unmanaged[Cdecl]<IntPtr, void>)cleanup)(context);
        }

        internal readonly struct RetainedNativeDependency : IDisposable
        {
            public readonly IntPtr Handle;

            /// <summary>
            /// 可空依赖的取引用：句柄已失效（被 Complete/Release 消费）时降级成"无依赖"。
            /// 只有"等它/查它"的语义允许降级（Complete/IsCompleted：槽位已被释放 ⇒ 该作业已完成过）；
            /// 调度路径一律走 <see cref="RequireForSchedule"/>，否则依赖会被静默丢弃、下游提前开跑。
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public RetainedNativeDependency(NativeJobHandle? dependency)
            {
                Handle = dependency.HasValue && dependency.Value.Slot != IntPtr.Zero
                    ? dependency.Value.RetainForUse() : IntPtr.Zero;
            }

            /// <summary>
            /// 调度路径取依赖引用：有依赖却拿不到引用（已被 Complete/Release 消费）必须显式失败。
            /// 降级成"无依赖"会让下游作业越过依赖提前执行，顺序保证消失且调用方看不出任何异常。
            /// </summary>
            public static RetainedNativeDependency RequireForSchedule(NativeJobHandle? dependency)
            {
                var lease = new RetainedNativeDependency(dependency);
                if (lease.Handle == IntPtr.Zero && dependency.HasValue && dependency.Value.Slot != IntPtr.Zero)
                    throw new InvalidOperationException(
                        "The dependsOn handle is no longer valid; it was already completed or released.");
                return lease;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public RetainedNativeDependency(NativeJobHandle dependency)
            {
                Handle = dependency.RetainForUse();
                // 句柄失效（已被 Complete/Release/依赖方消费）时静默降级成"无依赖"，
                // 会让下游作业提前开跑、顺序保证消失，且调用方看不出任何异常。
                if (Handle == IntPtr.Zero && dependency.Slot != IntPtr.Zero)
                    throw new InvalidOperationException(
                        "The dependsOn handle is no longer valid; it was already completed or released.");
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Dispose()
            {
                if (Handle != IntPtr.Zero)
                    JobSystem_ReleaseHandle(Handle);
            }
        }
    }
}
