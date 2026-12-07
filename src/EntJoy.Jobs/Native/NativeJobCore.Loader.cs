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

        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static unsafe void LoadNativeDll()
        {
            try
            {
                LoadNativeDllCore();
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
            {
                // 导出表不全（旧版/残缺 NativeDll）不能让程序集装载失败：释放后交给托管回退。
                // 已解析的函数指针保持原值，但 _nativeDll 归零后不会被调用。
                if (_nativeDll != IntPtr.Zero)
                {
                    try { NativeLibrary.Free(_nativeDll); } catch { }
                    _nativeDll = IntPtr.Zero;
                }
                Console.Error.WriteLine(
                    $"[NativeJobScheduler] NativeDll 导出表不完整（{ex.GetType().Name}: {ex.Message}）；使用 Managed 回退。");
            }
        }

        internal static unsafe void LoadNativeDllCore()
        {
            const string dllName = "NativeDll.dll";
            string cwd = Environment.CurrentDirectory;
            string baseDir = AppContext.BaseDirectory;
            string assemblyDir = Path.GetDirectoryName(typeof(NativeJobCore).Assembly.Location);
            string entryDir = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location);

            var paths = new List<string>();

            // 先按最可能的两处判"文件是否存在"，供 Initialize 区分「没构建」与「构建了但装不上」。
            // 必须在探测中途可能抛异常之前定下来：否则标志留在 false，回退就又被当成合法路径。
            NativeDllFileFound =
                (!string.IsNullOrEmpty(baseDir) && File.Exists(Path.Combine(baseDir, dllName))) ||
                (!string.IsNullOrEmpty(assemblyDir) && File.Exists(Path.Combine(assemblyDir, dllName)));

            // 1. 首先从运行基目录查找（最接近当前进程实际加载目录）
            if (!string.IsNullOrEmpty(baseDir))
            {
                paths.Add(Path.Combine(baseDir, dllName));
                paths.Add(Path.Combine(baseDir, "Debug", dllName));
                paths.Add(Path.Combine(baseDir, "Release", dllName));
            }

            // 2. 从入口程序集（exe）所在目录查找
            if (!string.IsNullOrEmpty(entryDir))
            {
                paths.Add(Path.Combine(entryDir, dllName));
                var parentOfEntry = Path.GetDirectoryName(entryDir);
                if (!string.IsNullOrEmpty(parentOfEntry))
                    paths.Add(Path.Combine(parentOfEntry, "bin", dllName));
            }

            // 3. 从程序集所在目录查找
            if (!string.IsNullOrEmpty(assemblyDir))
            {
                paths.Add(Path.Combine(assemblyDir, dllName));
                paths.Add(Path.Combine(assemblyDir, "Debug", dllName));
                paths.Add(Path.Combine(assemblyDir, "Release", dllName));
                var up2Bin = Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "bin"));
                paths.Add(Path.Combine(up2Bin, dllName));
            }

            // 4. 从项目源路径推导
            {
                string probe = string.IsNullOrEmpty(assemblyDir) ? cwd : assemblyDir;
                while (probe != null && probe.Length >= 3)
                {
                    var vcxproj = Path.Combine(probe, "src", "NativeDll", "NativeDll.vcxproj");
                    if (File.Exists(vcxproj))
                    {
                        var vcxprojDir = Path.GetDirectoryName(vcxproj);
                        if (!string.IsNullOrEmpty(vcxprojDir))
                        {
                            var nativeDllDir = Path.GetFullPath(Path.Combine(vcxprojDir, "..", "..", "bin"));
                            paths.Add(Path.Combine(nativeDllDir, dllName));
                        }
                        break;
                    }
                    var parent = Path.GetDirectoryName(probe);
                    if (parent == probe) break;
                    probe = parent;
                }
            }

            // 5. 从 CWD 查找
            {
                paths.Add(Path.Combine(cwd, ".godot", "mono", "temp", "bin", "Debug", dllName));
                paths.Add(Path.Combine(cwd, ".godot", "mono", "temp", "bin", "Release", dllName));
                paths.Add(Path.Combine(cwd, ".godot", "mono", "temp", "bin", "ExportDebug", "win-x64", dllName));
                paths.Add(Path.Combine(cwd, ".godot", "mono", "temp", "bin", "ExportRelease", "win-x64", dllName));
                paths.Add(Path.Combine(cwd, dllName));
                paths.Add(Path.Combine(cwd, "..", "bin", dllName));
                paths.Add(Path.Combine(cwd, "..", "..", "bin", dllName));
            }

            var primaryCandidates = paths
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(File.Exists)
                .ToArray();
            // 构建过程会短暂移走/重写 NativeDll.dll；这一刻空结果不代表"本机没有原生库"，短暂重扫。
            for (int rescan = 1; rescan <= 3 && primaryCandidates.Length == 0; rescan++)
            {
                Thread.Sleep(40 * rescan);
                primaryCandidates = paths
                    .Select(Path.GetFullPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(File.Exists)
                    .ToArray();
            }
            if (primaryCandidates.Length > 0) NativeDllFileFound = true;

            // 让本方法可被 TryReloadNative 重入。
            if (_nativeDll != IntPtr.Zero) return;

            var existingCandidates = paths
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(File.Exists)
                .Select(p => new { Path = p, LastWriteUtc = File.GetLastWriteTimeUtc(p) })
                .OrderByDescending(x => x.LastWriteUtc)
                .ToArray();

            var fullPaths = paths
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // 加载语义：首选路径 = 意图路径，
            //   ① 同一路径失败重试同一路径（实测 `LoadLibraryExW` 会以 `ERROR_DLL_INIT_FAILED`
            //      (0x8007045A) 瞬态失败一次，紧接着用同一份字节再载就成功 ——），
            //   ② 只有在首选路径彻底失败后才考虑别的目录，且必须字节等价（长度+SHA256）；
            //   ③ 字节不等价时默认拒绝（"静默用另一份 DLL"会把一次测量变成两台不同机器：
            //      Debug 22:18 / Release 21:23 一对不匹配的二进制 ⇒ `applied=0` + 假的 ~10 ms 双峰）。
            //   要允许该回退需显式 `ENTJOY_NATIVE_ALLOW_MISMATCHED_FALLBACK=1`。
            IntPtr dllHandle = IntPtr.Zero;
            string loadedPath = string.Empty;
            string intendedPath = primaryCandidates.Length > 0 ? primaryCandidates[0] : string.Empty;
            int attemptsUsed = 0;
            string fallbackNote = string.Empty;

            if (intendedPath.Length > 0)
            {
                for (int attempt = 1; attempt <= kNativeLoadAttempts; attempt++)
                {
                    attemptsUsed = attempt;
                    if (DiagStartup)
                        Console.Error.WriteLine($"[NativeJobScheduler] Trying NativeDll: {intendedPath} (attempt {attempt}/{kNativeLoadAttempts})");
                    if (TryLoadNative(intendedPath, out dllHandle, out string loadError))
                    {
                        loadedPath = intendedPath;
                        break;
                    }
                    Console.Error.WriteLine($"[NativeJobScheduler] load attempt {attempt}/{kNativeLoadAttempts} FAILED: {loadError}");
                    if (attempt < kNativeLoadAttempts)
                        Thread.Sleep(60 * attempt);
                }
            }

            if (dllHandle == IntPtr.Zero)
            {
                var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (intendedPath.Length > 0) tried.Add(intendedPath);
                var fallbacks = primaryCandidates.Skip(1)
                    .Concat(existingCandidates.Select(x => x.Path))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                string intendedLen = intendedPath.Length > 0 ? new FileInfo(intendedPath).Length.ToString() : "?";
                string intendedHash = string.Empty;
                bool allowMismatch = Environment.GetEnvironmentVariable("ENTJOY_NATIVE_ALLOW_MISMATCHED_FALLBACK") == "1";
                foreach (var candidate in fallbacks)
                {
                    if (dllHandle != IntPtr.Zero) break;
                    if (!tried.Add(candidate) || !File.Exists(candidate)) continue;
                    long len = new FileInfo(candidate).Length;
                    bool identical;
                    if (intendedPath.Length == 0)
                    {
                        identical = true;
                    }
                    else
                    {
                        if (intendedHash.Length == 0) intendedHash = FileSha256(intendedPath);
                        identical = len.ToString() == intendedLen
                            && string.Equals(FileSha256(candidate), intendedHash, StringComparison.Ordinal);
                    }
                    if (!identical && !allowMismatch)
                    {
                        Console.Error.WriteLine(
                            $"[NativeJobScheduler] REFUSED fallback (bytes differ from intended): {candidate} " +
                            $"(size {len} vs {intendedLen}, sha256 {ShortHash(FileSha256(candidate))} vs {ShortHash(intendedHash)}) " +
                            "-- set ENTJOY_NATIVE_ALLOW_MISMATCHED_FALLBACK=1 to restore the old silent behaviour");
                        continue;
                    }
                    Console.Error.WriteLine($"[NativeJobScheduler] Trying NativeDll fallback: {candidate} (byte-identical={identical})");
                    if (TryLoadNative(candidate, out dllHandle, out string fbError))
                    {
                        loadedPath = candidate;
                        fallbackNote = identical ? "byte-identical" : "MISMATCHED(override)";
                        break;
                    }
                    Console.Error.WriteLine($"[NativeJobScheduler] fallback FAILED: {candidate}: {fbError}");
                }
            }

            if (dllHandle == IntPtr.Zero)
            {
                try
                {
                    dllHandle = NativeLibrary.Load(dllName);
                    if (dllHandle != IntPtr.Zero)
                    {
                        loadedPath = dllName;
                        fallbackNote = "byname";
                    }
                }
                catch { }
            }

            if (dllHandle == IntPtr.Zero)
            {
                Console.Error.WriteLine($"[NativeJobScheduler] ERROR: Cannot find {dllName}. Searched:");
                foreach (string path in fullPaths)
                {
                    string fullPath = Path.GetFullPath(path);
                    Console.Error.WriteLine($"  - {fullPath}: {(File.Exists(fullPath) ? "EXISTS" : "NOT FOUND")}");
                }
                Console.Error.WriteLine($"  - CWD: {cwd}");
                return;
            }

            _nativeDll = dllHandle;
            if (!string.IsNullOrEmpty(loadedPath))
            {
                // 自证行：把"实际加载了哪一份 / 是不是回退 / 重试了几次"写进日志，任何回退都不再是静默的。
                string proofHash = File.Exists(loadedPath) ? ShortHash(FileSha256(loadedPath)) : "n/a";
                string proofSize = File.Exists(loadedPath) ? new FileInfo(loadedPath).Length.ToString() : "n/a";
                Console.Error.WriteLine(
                    $"[NativeJobScheduler] dll self-proof: intended={intendedPath} attempts={attemptsUsed} " +
                    $"fallback={(fallbackNote.Length == 0 ? "none" : fallbackNote)} size={proofSize} sha256={proofHash}");
                if (fallbackNote.Length != 0 && fallbackNote != "byte-identical")
                {
                    Console.Error.WriteLine(
                        "[NativeJobScheduler] **********************************************\n" +
                        "[NativeJobScheduler] WARNING: running a DIFFERENT native binary than intended.\n" +
                        "[NativeJobScheduler]          measurements from this process are NOT comparable.\n" +
                        "[NativeJobScheduler] **********************************************");
                }
                else if (fallbackNote == "byte-identical")
                {
                    Console.Error.WriteLine("[NativeJobScheduler] NOTE: fell back to a byte-identical copy in another directory (same content, different path).");
                }
            }

            // Validate the stable ABI before resolving the rest of the table:
            // incompatible DLLs must not fail the process; release and fall back to Managed.
            if (!NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetAbiVersion", out IntPtr abiPtr))
            {
                NativeLibrary.Free(dllHandle);
                _nativeDll = IntPtr.Zero;
                Console.Error.WriteLine("[NativeJobScheduler] NativeDll ABI export missing; using Managed fallback.");
                return;
            }
            _jobSystem_GetAbiVersion = (delegate* unmanaged[Cdecl]<uint>)abiPtr;
            if (_jobSystem_GetAbiVersion() != ExpectedJobSystemAbiVersion)
            {
                NativeLibrary.Free(dllHandle);
                _nativeDll = IntPtr.Zero;
                _jobSystem_GetAbiVersion = null;
                Console.Error.WriteLine("[NativeJobScheduler] NativeDll ABI mismatch; using Managed fallback.");
                return;
            }
            if (!NativeLibrary.TryGetExport(dllHandle, "JobSystem_RegisterAllocator", out IntPtr registerAllocatorPtr))
            {
                NativeLibrary.Free(dllHandle);
                _nativeDll = IntPtr.Zero;
                _jobSystem_GetAbiVersion = null;
                Console.Error.WriteLine("[NativeJobScheduler] NativeDll allocator export missing; using Managed fallback.");
                return;
            }

            TryLoadNativeTranspiled(loadedPath);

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
            _jobSystem_RegisterAllocator = (delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<int, void*>, delegate* unmanaged[Cdecl]<void*, void>, void>)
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
                if (DiagStartup)
                    Console.Error.WriteLine("[NativeJobScheduler] ClaimPolicy API: JobSystem_ScheduleParallelForBatchEx present (per-call-site claim geometry)");
            }
            else
                Console.Error.WriteLine("[NativeJobScheduler] ClaimPolicy API: NOT present in this NativeDll (claim parameters ignored)");
            _jobSystem_ScheduleFor = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ScheduleFor");
            _jobSystem_Complete = (delegate* unmanaged[Cdecl]<IntPtr, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_Complete");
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
            _jobSystem_GetStats = (delegate* unmanaged[Cdecl]<NativeJobSystemStats*, void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetStats");
            _jobSystem_GetStatsSize = (delegate* unmanaged[Cdecl]<uint>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_GetStatsSize");
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetStatsLayoutFingerprint", out IntPtr statsFingerprintPtr))
                _jobSystem_GetStatsLayoutFingerprint = (delegate* unmanaged[Cdecl]<ulong>)statsFingerprintPtr;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetLiveHandleCount", out IntPtr fnLiveHandleCount))
                _jobSystem_GetLiveHandleCount = (delegate* unmanaged[Cdecl]<long>)fnLiveHandleCount;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetWakePollCounters", out IntPtr fnWakePollCounters))
                _jobSystem_GetWakePollCounters = (delegate* unmanaged[Cdecl]<ulong*, ulong*, void>)fnWakePollCounters;
            if (NativeLibrary.TryGetExport(dllHandle, "JobSystem_GetClaimGeomCounters", out IntPtr fnClaimGeomCounters))
                _jobSystem_GetClaimGeomCounters = (delegate* unmanaged[Cdecl]<ulong*, ulong*, ulong*, void>)fnClaimGeomCounters;
            _jobSystem_ResetStats = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(dllHandle, "JobSystem_ResetStats");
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
        private static IntPtr LoadNativeTranspiledModule(string path)
        {
            IntPtr handle = NativeLibrary.Load(path);
            if (!NativeLibrary.TryGetExport(handle, "NativeTranspiled_GetAbiVersion", out var abi)
                || ((delegate* unmanaged[Cdecl]<uint>)abi)() != ExpectedNativeTranspiledAbiVersion)
            {
                NativeLibrary.Free(handle);
                throw new InvalidOperationException("NativeTranspiled ABI mismatch; rebuild the generated native kernels.");
            }
            string size = "n/a", sha = "n/a";
            try { if (File.Exists(path)) { size = new FileInfo(path).Length.ToString(); sha = ShortHash(FileSha256(path)); } } catch { }
            Console.Error.WriteLine($"[NativeJobScheduler] NativeTranspiled self-proof: path={path} size={size} sha256={sha}");
            return handle;
        }

        private static void BindNativeTranspiled(string path)
            => _nativeTranspiledDll = LoadNativeTranspiledModule(path);

        private static void TryLoadNativeTranspiled(string nativeDllPath)
        {
            const string generatedDllName = "NativeTranspiled.dll";
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeJobCore).Assembly, (libName, assembly, searchPath) =>
                {
                    if (!string.Equals(libName, "NativeTranspiled", StringComparison.OrdinalIgnoreCase))
                        return IntPtr.Zero;
                    string[] searchDirs =
                    {
                        !string.IsNullOrEmpty(nativeDllPath) ? Path.GetDirectoryName(nativeDllPath) : null,
                        AppContext.BaseDirectory,
                    };
                    foreach (var dir in searchDirs)
                    {
                        if (string.IsNullOrEmpty(dir)) continue;
                        string candidate = Path.Combine(dir, generatedDllName);
                        if (File.Exists(candidate))
                        {
                            BindNativeTranspiled(candidate);
                            return _nativeTranspiledDll;
                        }
                    }
                    return IntPtr.Zero;
                });

                if (!string.IsNullOrEmpty(nativeDllPath))
                {
                    string dir = Path.GetDirectoryName(nativeDllPath);
                    string candidate = Path.Combine(dir ?? string.Empty, generatedDllName);
                    if (File.Exists(candidate))
                    {
                        BindNativeTranspiled(candidate);
                        return;
                    }
                }
                try { BindNativeTranspiled(generatedDllName); }
                catch { }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[NativeJobScheduler] Warning: could not load {generatedDllName}: {ex.Message}");
            }
        }
    }
}
