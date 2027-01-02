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
    internal static unsafe partial class NativeJobCore
    {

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
        /// 排空并发布新模块后释放旧模块；裸 GetNativeExportPtr 指针不跨重载保持有效。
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
                RecordTranspiledFailure($"{ex.GetType().Name}: {ex.Message}");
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
                    ClearTranspiledFailure();
                    published = true;
                    // 未缩放的原始导出指针不是长期租约：热重载在 DrainAll 后换模块，
                    // 调用方若缓存指针跨重载使用将悬垂（契约见 GetNativeExportPtr 文档）。
                    // 旧行为用 HasUnscopedExports 永久钉住旧模块，工具一次探测就泄漏一个 DLL。
                    releaseCurrent = true;
                }
                if (releaseCurrent) ReleaseTranspiledModule(current.Handle);
                return new NativeReloadResult(NativeReloadOutcome.Swapped, "", true, candidate.Generation);
            }
            finally
            {
                _candidateBatchNames = null;
                if (!published)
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

        /// <summary>按名解析 NativeTranspiled 导出地址；模块不存在或导出缺失时返回 false。</summary>
    internal static bool TryGetNativeTranspiledExport(string entryPointName, out IntPtr address)
    {
        address = IntPtr.Zero;
        if (string.IsNullOrEmpty(entryPointName)) return false;
        // 与热重载发布会话互斥：不能在模块已换/已释放后用它尝试取导出。
        lock (ModuleGate)
        {
            IntPtr handle = CurrentModule.Handle;
            return handle != IntPtr.Zero && NativeLibrary.TryGetExport(handle, entryPointName, out address);
        }
    }

        internal static bool HasNativeTranspiledModule
            => CurrentModule.Handle != IntPtr.Zero;

        internal static bool HasNativeIspcKernels => CurrentModule.HasIspc;
    }
}
