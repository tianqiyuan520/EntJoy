using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        // 加载期自证信息：记录实际绑定的文件，由 NativeJobScheduler.Report() 按需打印。
        private static string? s_loadedNativePath;

        /// <summary>把实际加载路径与 NativeTranspiled 绑定信息打到 stderr。</summary>
        internal static void ReportLoadProof()
        {
            if (s_loadedNativePath != null)
            {
                string size = File.Exists(s_loadedNativePath) ? new FileInfo(s_loadedNativePath).Length.ToString() : "n/a";
                string sha = File.Exists(s_loadedNativePath) ? ShortHash(FileSha256(s_loadedNativePath)) : "n/a";
                Console.Error.WriteLine(
                    $"[NativeJobScheduler] NativeDll: path={s_loadedNativePath} size={size} sha256={sha}");
            }
            var module = CurrentModule;
            if (module.Path != null)
            {
                Console.Error.WriteLine(
                    $"[NativeJobScheduler] NativeTranspiled self-proof: path={module.Path} size={module.Size} sha256={module.Hash}");
            }
        }

        private static string FileSha256(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var sha = System.Security.Cryptography.SHA256.Create();
                return Convert.ToHexString(sha.ComputeHash(fs));
            }
            catch (Exception ex)
            {
                return "hash-error:" + ex.GetType().Name;
            }
        }

        private static string ShortHash(string hash) => string.IsNullOrEmpty(hash) || hash.Length <= 16
            ? hash
            : hash.Substring(0, 16);

        private static readonly object CoreLoadGate = new();

        [ModuleInitializer]
        internal static void LoadNativeDll()
        {
            if (IntPtr.Size != sizeof(long)) return;
            lock (CoreLoadGate)
            {
                if (_nativeDll != IntPtr.Zero) return;
                string? path = FindNativeDll();
                NativeDllFileFound = path != null;
                if (path == null)
                {
                    RecordNativeFailure("NativeDll.dll not found in the probe paths.");
                    return;
                }

                if (!TryLoadNative(path, out IntPtr handle, out string error))
                {
                    RecordNativeFailure(error);
                    Console.Error.WriteLine($"[NativeJobScheduler] NativeDll load failed: {error}");
                    return;
                }

                try
                {
                    var abi = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(handle, "JobSystem_GetAbiVersion");
                    if (abi() != ExpectedJobSystemAbiVersion)
                        throw new BadImageFormatException("NativeDll ABI mismatch.");
                    BindNativeCore(handle);
                    ClearNativeFailure();
                    s_loadedNativePath = path;
                    Volatile.Write(ref _nativeDll, handle);
                    TryLoadNativeTranspiled(path);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
                {
                    NativeLibrary.Free(handle);
                    RecordNativeFailure($"{ex.GetType().Name}: {ex.Message}");
                    Console.Error.WriteLine($"[NativeJobScheduler] NativeDll rejected: {ex.Message}");
                }
            }
        }

        private static string? FindNativeDll()
        {
            var applicationDirectories = new[]
            {
                AppContext.BaseDirectory,
                Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location),
                Path.GetDirectoryName(typeof(NativeJobCore).Assembly.Location)
            };
            var layouts = new List<string> { "", "Debug", "Release" };
            if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
            {
                string rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
                layouts.Add(Path.Combine("runtimes", rid, "native"));
            }
            foreach (var directory in applicationDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(directory)) continue;
                foreach (var layout in layouts)
                {
                    string candidate = Path.Combine(directory, layout, "NativeDll.dll");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        private static void BindNativeCore(IntPtr dllHandle)
        {
            IntPtr registerAllocatorPtr = NativeLibrary.GetExport(dllHandle, "JobSystem_RegisterAllocator");
            _jobSystem_Initialize = (delegate* unmanaged[Cdecl]<int, int>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_Initialize");
            _jobSystem_GetWorkerCount = (delegate* unmanaged[Cdecl]<int>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetWorkerCount");
            _jobSystem_Shutdown = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_Shutdown");
            _jobSystem_PrewakeWorkers = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_PrewakeWorkers");
            // 可选（排空）：老 NativeDll 没有该导出 ⇒ 保持 null
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_DrainAll", out IntPtr drainAllPtr))
                _jobSystem_DrainAll = (delegate* unmanaged[Cdecl]<void>)drainAllPtr;
            _jobSystem_ConfigureTilesPerWorker = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ConfigureTilesPerWorker");
            _jobSystem_ConfigureGuided = (delegate* unmanaged[Cdecl]<int, int, int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ConfigureGuided");
            _jobSystem_SetJobCostCacheEnabled = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_SetJobCostCacheEnabled");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_TakeLastError", out IntPtr takeLastErrorPtr))
            _jobSystem_TakeLastError = (delegate* unmanaged[Cdecl]<byte*, int, int>)takeLastErrorPtr;
        if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_BindBatchName", out IntPtr bindBatchNamePtr))
                _jobSystem_BindBatchName = (delegate* unmanaged[Cdecl]<byte*, IntPtr, int>)bindBatchNamePtr;
            _jobSystem_RegisterAllocator = (delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<int, int, ulong*, void*>, delegate* unmanaged[Cdecl]<void*, ulong, void>, void>)
                registerAllocatorPtr;
            _jobSystem_Schedule = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_Schedule");
            _jobSystem_ScheduleParallelForBatch = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, IntPtr, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ScheduleParallelForBatch");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleParallelForRange", out IntPtr rangeSchedule))
                _jobSystem_ScheduleParallelForRange = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, int, IntPtr, IntPtr>)rangeSchedule;
            _jobSystem_ScheduleCopiedContext = NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleCopiedContext", out IntPtr copiedSchedule)
                ? (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, IntPtr*, int>)copiedSchedule : null;
            _jobSystem_ScheduleParallelForCopiedContext = NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleParallelForCopiedContext", out IntPtr copiedParallel)
                ? (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, int, int, int, int, IntPtr, IntPtr*, int>)copiedParallel : null;
            // 能力探测（非必需）：老 NativeDll 没有该导出 ⇒ 保持 null，claim 参数被忽略（行为与改动前一致）。
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleParallelForBatchEx", out IntPtr fnSchedBatchEx))
                _jobSystem_ScheduleParallelForBatchEx = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, int, int, IntPtr, IntPtr>)fnSchedBatchEx;
            if (_jobSystem_ScheduleParallelForBatchEx != null)
            {

            }
            else
                Console.Error.WriteLine("[NativeJobScheduler] ClaimPolicy API: NOT present in this NativeDll (claim parameters ignored)");
            _jobSystem_ScheduleFor = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ScheduleFor");
            _jobSystem_ScheduleForBatch = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ScheduleForBatch");
            _jobSystem_Complete = (delegate* unmanaged[Cdecl]<IntPtr, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_Complete");
            _jobSystem_CompleteChecked = NativeLibrary.TryGetExport(dllHandle, "JobSystem_CompleteChecked", out var completeChecked)
                ? (delegate* unmanaged[Cdecl]<IntPtr, byte*>)completeChecked : null;
            _jobSystem_CompleteWithPendingErrors = NativeLibrary.TryGetExport(dllHandle, "JobSystem_CompleteWithPendingErrors", out var completeWithErrors)
                ? (delegate* unmanaged[Cdecl]<IntPtr, int*, byte*>)completeWithErrors : null;
            _jobSystem_TakeCompletedError = NativeLibrary.TryGetExport(dllHandle, "JobSystem_TakeCompletedError", out var takeCompletedError)
                ? (delegate* unmanaged[Cdecl]<IntPtr, byte*>)takeCompletedError : null;
            _jobSystem_HasCompletedError = NativeLibrary.TryGetExport(dllHandle, "JobSystem_HasCompletedError", out var hasCompletedError)
                ? (delegate* unmanaged[Cdecl]<IntPtr, int>)hasCompletedError : null;
            _jobSystem_RunBatchChecked = NativeLibrary.TryGetExport(dllHandle, "JobSystem_RunBatchChecked", out var runBatchChecked)
                ? (delegate* unmanaged[Cdecl]<IntPtr, void*, int, int, byte*>)runBatchChecked : null;
            _jobSystem_RunSingleChecked = NativeLibrary.TryGetExport(dllHandle, "JobSystem_RunSingleChecked", out var runSingleChecked)
                ? (delegate* unmanaged[Cdecl]<IntPtr, void*, byte*>)runSingleChecked : null;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleBatch", out IntPtr scheduleBatchPtr))
                _jobSystem_ScheduleBatch = (delegate* unmanaged[Cdecl]<NativeJobBatchDesc*, int, IntPtr*, int>)scheduleBatchPtr;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ScheduleBatchSingle", out IntPtr singlePtr))
                _jobSystem_ScheduleBatchSingle = (delegate* unmanaged[Cdecl]<NativeJobBatchDesc*, int, IntPtr*, int>)singlePtr;

            _jobSystem_GetDiagnosticBatchId = (delegate* unmanaged[Cdecl]<IntPtr, ulong>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetDiagnosticBatchId");
            _jobSystem_RegisterCurrentBatchId = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, void>, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_RegisterCurrentBatchId");
            _jobSystem_RegisterNameResolver = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<ulong, byte*, int, int>, delegate* unmanaged[Cdecl]<void>, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_RegisterNameResolver");
            _jobSystem_RetainHandle = (delegate* unmanaged[Cdecl]<IntPtr, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_RetainHandle");
            _jobSystem_IsCompleted = (delegate* unmanaged[Cdecl]<IntPtr, int>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_IsCompleted");
            _jobSystem_ReleaseHandle = (delegate* unmanaged[Cdecl]<IntPtr, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ReleaseHandle");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ReleaseHandles", out IntPtr releaseHandles))
                _jobSystem_ReleaseHandles = (delegate* unmanaged[Cdecl]<IntPtr*, int, void>)releaseHandles;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetCurrentBatchId", out IntPtr currentBatchId))
                _jobSystem_GetCurrentBatchId = (delegate* unmanaged[Cdecl]<ulong>)currentBatchId;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_RentJobContext", out IntPtr rentContext)
                && NativeLibrary.TryGetExport(dllHandle, "JobSystem_ReturnJobContext", out IntPtr returnContext))
            {
                _jobSystem_RentJobContext = (delegate* unmanaged[Cdecl]<int, IntPtr>)rentContext;
                _jobSystem_ReturnJobContext = (delegate* unmanaged[Cdecl]<IntPtr, int, void>)returnContext;
                NativeLibrary.TryGetExport(dllHandle, "JobSystem_ReleaseJobContext", out _jobSystem_ReleaseJobContext);
            }
            _jobSystem_CombineDependencies = (delegate* unmanaged[Cdecl]<IntPtr*, int, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_CombineDependencies");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_CollectDependencyHandles", out IntPtr collectDependencyHandles))
                _jobSystem_CollectDependencyHandles = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int, int>)collectDependencyHandles;
            _jobSystem_GetStats = (delegate* unmanaged[Cdecl]<NativeJobSystemStats*, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetStats");
            _jobSystem_GetStatsSize = (delegate* unmanaged[Cdecl]<uint>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetStatsSize");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetStatsLayoutFingerprint", out IntPtr statsFingerprintPtr))
                _jobSystem_GetStatsLayoutFingerprint = (delegate* unmanaged[Cdecl]<ulong>)statsFingerprintPtr;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetLiveHandleCount", out IntPtr fnLiveHandleCount))
                _jobSystem_GetLiveHandleCount = (delegate* unmanaged[Cdecl]<long>)fnLiveHandleCount;
                if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetHandleGenCounters", out IntPtr fnHandleGen))
                    _jobSystem_GetHandleGenCounters = (delegate* unmanaged[Cdecl]<ulong*, int, void>)fnHandleGen;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetWakePollCounters", out IntPtr fnWakePollCounters))
                _jobSystem_GetWakePollCounters = (delegate* unmanaged[Cdecl]<ulong*, ulong*, void>)fnWakePollCounters;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetClaimGeomCounters", out IntPtr fnClaimGeomCounters))
                _jobSystem_GetClaimGeomCounters = (delegate* unmanaged[Cdecl]<ulong*, ulong*, ulong*, void>)fnClaimGeomCounters;
            _jobSystem_ResetStats = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ResetStats");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ConfigureClaim", out IntPtr fnConfigureClaim))
                _jobSystem_ConfigureClaim = (delegate* unmanaged[Cdecl]<int, int, int, void>)fnConfigureClaim;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ConfigureSetting", out IntPtr fnConfigureSetting))
                _jobSystem_ConfigureSetting = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)fnConfigureSetting;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetSettingValue", out IntPtr fnGetSettingValue))
                _jobSystem_GetSettingValue = (delegate* unmanaged[Cdecl]<byte*, byte*>)fnGetSettingValue;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ReportStartup", out IntPtr fnReportStartup))
                _jobSystem_ReportStartup = (delegate* unmanaged[Cdecl]<void>)fnReportStartup;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_ReportSummary", out IntPtr fnReportSummary))
                _jobSystem_ReportSummary = (delegate* unmanaged[Cdecl]<void>)fnReportSummary;
            _jobSystem_SetTimingDiagnostics = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_SetTimingDiagnostics");
            _jobSystem_SetMainThreadAssist = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_SetMainThreadAssist");
            _jobSystem_SetWorkerAffinity = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_SetWorkerAffinity");
            _jobSystem_LaunchGUI = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobDebuggerGUI_Launch");
            _jobSystem_RecordDirectCall = (delegate* unmanaged[Cdecl]<byte*, uint, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_RecordDirectCall");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_BeginDirectCall", out IntPtr fnBeginDirectCall))
                _jobSystem_BeginDirectCall = (delegate* unmanaged[Cdecl]<byte*, uint, ulong>)fnBeginDirectCall;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_EndDirectCall", out IntPtr fnEndDirectCall))
                _jobSystem_EndDirectCall = (delegate* unmanaged[Cdecl]<ulong, void>)fnEndDirectCall;

            _profiler_SetEnabled = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "JobProfiler_SetEnabled");
            _profiler_IsEnabled = (delegate* unmanaged[Cdecl]<int>)
                NativeLibrary.GetExport(dllHandle, "JobProfiler_IsEnabled");
            _profiler_ReadAll = (delegate* unmanaged[Cdecl]<ProfilerEntry*, int, int>)
                NativeLibrary.GetExport(dllHandle, "JobProfiler_ReadAll");
            _profiler_Clear = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobProfiler_Clear");
            _trace_SetEnabled = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(dllHandle, "Trace_SetEnabled");
            _trace_IsEnabled = (delegate* unmanaged[Cdecl]<int>)
                NativeLibrary.GetExport(dllHandle, "Trace_IsEnabled");
            _trace_ReadAll = (delegate* unmanaged[Cdecl]<NativeTraceEvent*, int, int>)
                NativeLibrary.GetExport(dllHandle, "Trace_ReadAll");
            _trace_DroppedEvents = (delegate* unmanaged[Cdecl]<ulong>)
                NativeLibrary.GetExport(dllHandle, "Trace_DroppedEvents");
            _trace_Clear = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "Trace_Clear");

            AppDomain.CurrentDomain.ProcessExit += static (_, _) => SafeShutdown();
            AppDomain.CurrentDomain.DomainUnload += static (_, _) => SafeShutdown();
        }

        /// <summary>
        /// 只 Load、不提交（重载用：先在候选句柄上做布局判定）。
        /// 打印实际绑定的路径/大小/sha —— 加载器按基名匹配，且 NativeDll 与 NativeTranspiled 必须成对，
        /// 所以"绑到哪一份"要可观测。
        /// </summary>
        private static TranspiledModule LoadNativeTranspiledModule(string path)
        {
            IntPtr handle = LoadNativeLibrary(path);
            if (!NativeLibrary.TryGetExport(handle, "NativeTranspiled_GetAbiVersion", out var abi)
                || ((delegate* unmanaged[Cdecl]<uint>)abi)() != ExpectedNativeTranspiledAbiVersion
                || !NativeLibrary.TryGetExport(handle, "NativeTranspiled_GetBindingsFingerprint", out var bindings))
            {
                NativeLibrary.Free(handle);
                throw new InvalidOperationException("NativeTranspiled ABI mismatch; rebuild the generated native kernels.");
            }
            string size = "n/a", sha = "n/a";
            try { if (File.Exists(path)) { size = new FileInfo(path).Length.ToString(); sha = ShortHash(FileSha256(path)); } } catch { }
            return new TranspiledModule(handle, 0, path, size, sha, ((delegate* unmanaged[Cdecl]<ulong>)bindings)(), new())
            {
                HasIspc = NativeLibrary.TryGetExport(handle, "NativeTranspiled_HasIspc", out _)
            };
        }

        private static void ReleaseTranspiledModule(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            try { NativeLibrary.Free(handle); }
            catch (Exception ex) { Console.Error.WriteLine($"[HOTRELOAD] module release failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void TryLoadNativeTranspiled(string nativeDllPath)
        {
            const string generatedDllName = "NativeTranspiled.dll";
            string path = null;
            string coreDirectory = Path.GetDirectoryName(nativeDllPath);
            if (!string.IsNullOrEmpty(coreDirectory))
            {
                string besideCore = Path.Combine(coreDirectory, generatedDllName);
                if (File.Exists(besideCore)) path = besideCore;
            }
            path ??= Path.Combine(AppContext.BaseDirectory, generatedDllName);
            if (!File.Exists(path)) return;

            try
            {
                lock (ModuleGate)
                {
                    if (_module.Handle != IntPtr.Zero) return;
                    var module = LoadNativeTranspiledModule(path);
                    Volatile.Write(ref _module, module with { Generation = ++_nextModuleGeneration, FieldWriters = _module.FieldWriters });
                    ClearTranspiledFailure();
                }
            }
            catch (Exception ex)
            {
                RecordTranspiledFailure($"{ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine($"[NativeJobScheduler] Warning: could not load '{path}': {ex.Message}");
            }
        }
    }
}
