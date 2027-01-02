using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        // 包装函数
        private static bool IsNativeLoaded => _nativeDll != IntPtr.Zero && _jobSystem_Initialize != null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsureNativeLoaded()
        {
            if (!IsNativeLoaded)
                ThrowNativeNotLoaded();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNativeNotLoaded()
        {
            throw new InvalidOperationException("NativeDll.dll is not loaded. Ensure NativeDll.dll is copied next to the executable or Godot output directory.");
        }

        internal static int JobSystem_Initialize(int numThreads)
        {
            EnsureNativeLoaded();
            return _jobSystem_Initialize(numThreads);
        }

        internal static bool SupportsScheduleBatchSingle => _jobSystem_ScheduleBatchSingle != null;

    internal static unsafe bool TryScheduleBatchSingle(NativeJobBatchDesc* descs, int count, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        if (_jobSystem_ScheduleBatchSingle == null) return false;
        IntPtr raw;
        if (_jobSystem_ScheduleBatchSingle(descs, count, &raw) == 0) return false;
        handle = raw;
        return true;
    }

        internal static void JobSystem_Shutdown()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_Shutdown == null) return;
            _jobSystem_Shutdown();
        }

        internal static void JobSystem_PrewakeWorkers()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_PrewakeWorkers == null) return;
            _jobSystem_PrewakeWorkers();
        }

        internal static void JobSystem_ConfigureTilesPerWorker(int tilesPerWorker)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ConfigureTilesPerWorker == null) return;
            _jobSystem_ConfigureTilesPerWorker(tilesPerWorker);
        }

        internal static void JobSystem_ConfigureGuided(int enabled, int k, int floor)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ConfigureGuided == null) return;
            _jobSystem_ConfigureGuided(enabled, k, floor);
        }

        internal static void JobSystem_SetJobCostCacheEnabled(int enabled)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_SetJobCostCacheEnabled == null) return;
            _jobSystem_SetJobCostCacheEnabled(enabled);
        }

        /// <summary>
        /// 把 `ENTJOY_JOB_BATCH_BY_NAME` 里按 job 名登记的批表槽位绑定到该 job 实际派发
        /// 用的函数指针（名字 = 托管类型名 ⇒ 与 C++ 符号命名规则/命名空间无关）。
        /// </summary>
        /// <returns>1 = 名字在表里（已绑定）；0 = 表里没有该名字，或该导出不存在。</returns>
        internal static unsafe int JobSystem_BindBatchName(string jobName, IntPtr funcPtr)
        {
            if (string.IsNullOrEmpty(jobName) || funcPtr == IntPtr.Zero) return 0;
            EnsureNativeLoaded();
            if (_nativeDll == IntPtr.Zero || _jobSystem_BindBatchName == null) return 0;
            // UTF-8 编码到栈上（无堆分配）。C# 标识符可以是任意 Unicode ⇒ 必须按 UTF-8 编码成字节，
            // 与 env 里的字节做比较；只搬 ASCII 会在非 ASCII 名上悄悄搬错名字。
            // 上界：一个 UTF-16 码元最多编成 3 字节 ⇒ `Length <= 42` 保证放得下 127 字节 + NUL。
            const int kMaxName = 128;
            if (jobName.Length > (kMaxName - 1) / 3) return 0;
            byte* buf = stackalloc byte[kMaxName];
            int n;
            fixed (char* pName = jobName)
            {
                n = System.Text.Encoding.UTF8.GetBytes(pName, jobName.Length, buf, kMaxName - 1);
            }
            buf[n] = 0;
            return _jobSystem_BindBatchName(buf, funcPtr);
        }

        internal static int JobSystem_GetWorkerCount()
        {
            EnsureNativeLoaded();
            return _jobSystem_GetWorkerCount();
        }

        internal static void JobSystem_RegisterAllocator(int label, delegate* unmanaged[Cdecl]<int, int, ulong*, void*> alloc, delegate* unmanaged[Cdecl]<void*, ulong, void> free)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_RegisterAllocator == null) return;
            _jobSystem_RegisterAllocator(label, alloc, free);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr JobSystem_Schedule(IntPtr funcPtr, IntPtr context, IntPtr cleanupPtr, IntPtr dependency)
        {
            EnsureNativeLoaded();
            return _jobSystem_Schedule(funcPtr, context, cleanupPtr, dependency);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr JobSystem_ScheduleParallelForBatch(IntPtr funcPtr, IntPtr context, IntPtr cleanupPtr, int length, int batchSize, IntPtr dependency)
        {
            EnsureNativeLoaded();
            return _jobSystem_ScheduleParallelForBatch(funcPtr, context, cleanupPtr, length, batchSize, dependency);
        }

        // 带调用点声明的认领几何的调度。
        // 老 NativeDll 没有 `...BatchEx` 导出 ⇒ 退回旧导出（claim 被忽略 = 逐位不变），不打 WARN（能力探测）。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr JobSystem_ScheduleParallelForBatchEx(IntPtr funcPtr, IntPtr context, IntPtr cleanupPtr,
            int length, int batchSize, int claimGeom, IntPtr dependency)
        {
            EnsureNativeLoaded();
            if (_jobSystem_ScheduleParallelForBatchEx == null)
                return _jobSystem_ScheduleParallelForBatch(funcPtr, context, cleanupPtr, length, batchSize, dependency);
            return _jobSystem_ScheduleParallelForBatchEx(funcPtr, context, cleanupPtr, length, batchSize, claimGeom, dependency);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr JobSystem_ScheduleFor(IntPtr funcPtr, IntPtr context, IntPtr cleanupPtr, int length, IntPtr dependency)
        {
            EnsureNativeLoaded();
            return _jobSystem_ScheduleFor(funcPtr, context, cleanupPtr, length, dependency);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr JobSystem_ScheduleForBatch(IntPtr funcPtr, IntPtr context, IntPtr cleanupPtr, int length, IntPtr dependency)
        {
            EnsureNativeLoaded();
            return _jobSystem_ScheduleForBatch(funcPtr, context, cleanupPtr, length, dependency);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Exception JobSystem_Complete(IntPtr handle, out bool pendingErrors)
        {
            EnsureNativeLoaded();
            if (_jobSystem_CompleteWithPendingErrors != null && _jobSystem_TakeCompletedError != null)
            {
                int pending;
                byte* error = _jobSystem_CompleteWithPendingErrors(handle, &pending);
                pendingErrors = pending != 0;
                return ReadExecutionError(error);
            }
            pendingErrors = _jobSystem_CompleteChecked != null;
            if (_jobSystem_CompleteChecked != null)
                return ReadExecutionError(_jobSystem_CompleteChecked(handle));
            _jobSystem_Complete(handle);
            return null;
        }

        internal static Exception TakeCompletedError(IntPtr handle)
            => _jobSystem_TakeCompletedError != null
                ? ReadExecutionError(_jobSystem_TakeCompletedError(handle))
                : _jobSystem_CompleteChecked != null ? ReadExecutionError(_jobSystem_CompleteChecked(handle)) : null;

        // Older checked libraries can report errors only by taking them. Preserve ownership if a peek is unavailable.
        internal static bool MayHaveCompletedError(IntPtr handle)
            => _jobSystem_HasCompletedError != null
                ? _jobSystem_HasCompletedError(handle) != 0
                : _jobSystem_CompleteChecked != null;

        internal static void RunNativeBatch(IntPtr function, void* context, int start, int count)
        {
            if (_jobSystem_RunBatchChecked == null)
            {
                ((delegate* unmanaged[Cdecl]<void*, int, int, void>)function)(context, start, count);
                return;
            }
            Exception error = ReadExecutionError(_jobSystem_RunBatchChecked(function, context, start, count));
            if (error != null) throw error;
        }

        internal static void RunNativeSingleChecked(IntPtr function, void* context)
        {
            if (_jobSystem_RunSingleChecked == null)
            {
                ((delegate* unmanaged[Cdecl]<void*, void>)function)(context);
                return;
            }
            Exception error = ReadExecutionError(_jobSystem_RunSingleChecked(function, context));
            if (error != null) throw error;
        }

        private enum ExecutionErrorKind : byte { Argument = 1, Digits, RoundingMode, Overflow, Arithmetic, DivideByZero }

        internal static Exception ReadExecutionError(byte* error)
        {
            if (error == null) return null;
            const byte executionErrorTag = 0x1f;
            if (*error != executionErrorTag)
                return new InvalidOperationException(Marshal.PtrToStringUTF8((IntPtr)error));

            var kind = (ExecutionErrorKind)error[1];
            if (kind < ExecutionErrorKind.Argument || kind > ExecutionErrorKind.DivideByZero)
                return new InvalidOperationException(Marshal.PtrToStringUTF8((IntPtr)(error[1] == executionErrorTag ? error + 1 : error)));

            string message = Marshal.PtrToStringUTF8((IntPtr)(error + 2));
            return kind switch
            {
                ExecutionErrorKind.Argument => new ArgumentException(message),
                ExecutionErrorKind.Digits => new ArgumentOutOfRangeException("digits", message),
                ExecutionErrorKind.RoundingMode => new ArgumentException(message, "mode"),
                ExecutionErrorKind.Arithmetic => new ArithmeticException(message),
                ExecutionErrorKind.DivideByZero => new DivideByZeroException(message),
                _ => new OverflowException(message)
            };
        }

        /// <summary>显式批：一次 P/Invoke 提交 count 个 job 描述符，句柄写回 outHandles（内部 defer+统一唤醒）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe int JobSystem_ScheduleBatch(NativeJobBatchDesc* descs, int count, IntPtr* outHandles)
        {
            EnsureNativeLoaded();
            if (_jobSystem_ScheduleBatch == null)
                throw new NotSupportedException("NativeDll does not export JobSystem_ScheduleBatch.");
            return _jobSystem_ScheduleBatch(descs, count, outHandles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong JobSystem_GetDiagnosticBatchId(IntPtr handle)
        {
            EnsureNativeLoaded();
            return _jobSystem_GetDiagnosticBatchId(handle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void JobSystem_RetainHandle(IntPtr handle)
        {
            EnsureNativeLoaded();
            _jobSystem_RetainHandle(handle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int JobSystem_IsCompleted(IntPtr handle)
        {
            EnsureNativeLoaded();
            return _jobSystem_IsCompleted(handle);
        }

        internal static void JobSystem_ReleaseHandle(IntPtr handle)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ReleaseHandle == null) return;
            _jobSystem_ReleaseHandle(handle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void JobSystem_ReleaseHandles(IntPtr* handles, int count)
        {
            if (_jobSystem_ReleaseHandles != null) _jobSystem_ReleaseHandles(handles, count);
            else for (int i = 0; i < count; i++) JobSystem_ReleaseHandle(handles[i]);
        }

        internal static IntPtr JobSystem_CombineDependencies(IntPtr* handles, int count)
        {
            EnsureNativeLoaded();
            return _jobSystem_CombineDependencies(handles, count);
        }

        /// <summary>
        /// 查询并取得一个原生组合句柄的传递依赖句柄（每个带一个新原生引用）。
        /// 旧 NativeDll 无该导出时返回 false（调用方按旧行为不收集）。
        /// </summary>
        internal static bool TryCollectDependencyHandles(IntPtr handle, out IntPtr[] handles)
        {
            handles = Array.Empty<IntPtr>();
            if (handle == IntPtr.Zero || _jobSystem_CollectDependencyHandles == null) return false;
            int count = _jobSystem_CollectDependencyHandles(handle, null, 0);
            if (count <= 0) return true;
            var buffer = new IntPtr[count];
            int written;
            fixed (IntPtr* ptr = buffer)
                written = _jobSystem_CollectDependencyHandles(handle, ptr, count);
            if (written <= 0) return true;
            if (written > count) written = count;
            handles = new IntPtr[written];
            Array.Copy(buffer, handles, written);
            return true;
        }

        internal static NativeJobSystemStats JobSystem_GetStats()
        {
            EnsureNativeLoaded();
            NativeJobSystemStats stats = default;
            _jobSystem_GetStats(&stats);
            return stats;
        }

        /// <summary>存活句柄 state 数（诊断/测试）。老 NativeDll.dll 缺该导出时返回 false。</summary>
        internal static bool TryGetLiveHandleStateCount(out long count)
        {
            count = 0;
            if (_nativeDll == IntPtr.Zero || _jobSystem_GetLiveHandleCount == null) return false;
            count = _jobSystem_GetLiveHandleCount();
            return true;
        }

        /// <summary>N12 `ENTJOY_WAKE_POLL` 生效证据：提交侧 [跳过写唤醒字, 真的广播] 次数。
        /// skips 必须远大于 wakes，否则"开关打开但无效"会被误读成"改动无效"。
        /// 老 NativeDll.dll 缺该导出时返回 false。</summary>
        internal static bool TryGetWakePollCounters(out ulong skips, out ulong wakes)
        {
            skips = 0; wakes = 0;
            if (_nativeDll == IntPtr.Zero || _jobSystem_GetWakePollCounters == null) return false;
            ulong s = 0, w = 0;
            _jobSystem_GetWakePollCounters(&s, &w);
            skips = s; wakes = w;
            return true;
        }

        /// <summary>认领几何（`ClaimPolicy`）的生效证据：按声明值分桶的批数 [spread, adjacent, auto]。
        /// 传了 <c>ClaimPolicy.Spread</c> 就必须看到 spread&gt;0 —— 否则说明调用点静默降级到了托管回调
        /// （09）。老 NativeDll.dll 缺该导出时返回 false。</summary>
        internal static bool TryGetClaimGeomCounters(out ulong spread, out ulong adjacent, out ulong autoDecl)
        {
            spread = 0; adjacent = 0; autoDecl = 0;
            if (_nativeDll == IntPtr.Zero || _jobSystem_GetClaimGeomCounters == null) return false;
            ulong sp = 0, ad = 0, au = 0;
            _jobSystem_GetClaimGeomCounters(&sp, &ad, &au);
            spread = sp; adjacent = ad; autoDecl = au;
            return true;
        }

        /// <summary>布局防御：校验 C#/C++ 统计结构体字节数一致（防 GetStats 越界写）。
        /// 新增统计字段时必须两处同步。</summary>
        internal static void ValidateStatsLayout()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_GetStatsSize == null) return;
            uint nativeSize = _jobSystem_GetStatsSize();
            int managedSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeJobSystemStats>();
            if (nativeSize != managedSize)
            {
                throw new InvalidOperationException(
                    $"NativeJobSystemStats 布局不匹配：C++={nativeSize}B C#={managedSize}B。请同步 Exports.h 与 NativeJobScheduler.cs 字段。");
            }
            if (_jobSystem_GetStatsLayoutFingerprint != null)
            {
                ulong nativeFingerprint = _jobSystem_GetStatsLayoutFingerprint();
                ulong managedFingerprint = ComputeStatsLayoutFingerprint();
                if (nativeFingerprint != managedFingerprint)
                    throw new InvalidOperationException(
                        $"NativeJobSystemStats 布局指纹不匹配：C++=0x{nativeFingerprint:X16} C#=0x{managedFingerprint:X16}。字段名/顺序/大小必须与 Exports.h 的 JOB_STATS_FIELDS 一致。");
            }
        }

        // 布局指纹用的 FNV-1a 常量：与 C++ Exports.h 的 kLayoutFnvBasis / kLayoutFnvPrime / kLayoutSalt 同值。
        private const ulong LayoutFnvBasis = 1469598103934665603UL;
        private const ulong LayoutFnvPrime = 1099511628211UL;
        private const ulong LayoutSalt = 0x9e3779b97f4a7c15UL;

        /// <summary>单个字段的指纹：名字（忽略大小写）+ 偏移 + 大小，与 C++ JobStatsFieldHash 同算法。</summary>
        private static ulong JobStatsFieldHash(string name, ulong offset, ulong size)
        {
            ulong hash = LayoutFnvBasis;
            foreach (char c in name)
            {
                hash ^= (byte)char.ToLowerInvariant(c);
                hash *= LayoutFnvPrime;
            }
            hash = (hash ^ offset) * LayoutFnvPrime;
            hash = (hash ^ size) * LayoutFnvPrime;
            return hash;
        }

        /// <summary>整个结构体的指纹：字段指纹按加法合成，与反射枚举顺序无关。</summary>
        private static ulong ComputeStatsLayoutFingerprint()
        {
            ulong sum = 0;
            var type = typeof(NativeJobSystemStats);
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                sum += JobStatsFieldHash(
                    field.Name,
                    (ulong)Marshal.OffsetOf(type, field.Name),
                    (ulong)Marshal.SizeOf(field.FieldType));
            }
            return sum + (LayoutSalt ^ (ulong)Marshal.SizeOf(type));
        }
        internal static void JobSystem_ConfigureClaim(int spanElems, int batchCap, int adaptiveEnabled)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ConfigureClaim == null) return;
            _jobSystem_ConfigureClaim(spanElems, batchCap, adaptiveEnabled);
        }

        internal static void JobSystem_ReportStartup()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ReportStartup == null) return;
            _jobSystem_ReportStartup();
        }

        internal static void JobSystem_ReportSummary()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ReportSummary == null) return;
            _jobSystem_ReportSummary();
        }
        internal static void JobSystem_ResetStats()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_ResetStats == null) return;
            _jobSystem_ResetStats();
        }
        internal static void JobSystem_SetTimingDiagnostics(bool enabled)
        {
            EnsureNativeLoaded();
            _jobSystem_SetTimingDiagnostics(enabled ? 1 : 0);
        }
        internal static void JobSystem_SetMainThreadAssist(bool enabled)
        {
            EnsureNativeLoaded();
            _jobSystem_SetMainThreadAssist(enabled ? 1 : 0);
        }
        internal static void JobSystem_SetWorkerAffinity(bool enabled)
        {
            EnsureNativeLoaded();
            _jobSystem_SetWorkerAffinity(enabled ? 1 : 0);
        }

        internal static void JobSystem_LaunchGUI()
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_LaunchGUI == null) return;
            _jobSystem_LaunchGUI();
        }

        internal static void JobSystem_RecordDirectCall(byte* name, uint tiles)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_RecordDirectCall == null) return;
            _jobSystem_RecordDirectCall(name, tiles);
        }

        internal static ulong JobSystem_BeginDirectCall(byte* name, uint tiles)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_BeginDirectCall == null) return 0;
            return _jobSystem_BeginDirectCall(name, tiles);
        }

        internal static void JobSystem_EndDirectCall(ulong id)
        {
            if (_nativeDll == IntPtr.Zero || _jobSystem_EndDirectCall == null) return;
            _jobSystem_EndDirectCall(id);
        }

        internal static void Profiler_SetEnabled(int enabled)
        {
            if (_nativeDll == IntPtr.Zero || _profiler_SetEnabled == null) return;
            _profiler_SetEnabled(enabled);
        }
        internal static int Profiler_IsEnabled() =>
            _nativeDll == IntPtr.Zero || _profiler_IsEnabled == null ? 0 : _profiler_IsEnabled();
        internal static unsafe int Profiler_ReadAll(ProfilerEntry[] buffer, int maxCount)
        {
            if (buffer == null || buffer.Length == 0 || _nativeDll == IntPtr.Zero || _profiler_ReadAll == null) return 0;
            int count = Math.Min(maxCount, buffer.Length);
            fixed (ProfilerEntry* ptr = buffer) return _profiler_ReadAll(ptr, count);
        }
        internal static void Profiler_Clear()
        {
            if (_nativeDll == IntPtr.Zero || _profiler_Clear == null) return;
            _profiler_Clear();
        }

        internal static void Trace_SetEnabled(bool enabled) => _trace_SetEnabled(enabled ? 1 : 0);
        internal static bool Trace_IsEnabled() => _trace_IsEnabled() != 0;
        internal static ulong Trace_DroppedEvents() => _trace_DroppedEvents();
        internal static void Trace_Clear() => _trace_Clear();
        internal static unsafe int Trace_ReadAll(NativeTraceEvent[] buffer, int maxCount)
        {
            if (buffer == null || buffer.Length == 0 || maxCount <= 0) return 0;
            int count = Math.Min(maxCount, buffer.Length);
            fixed (NativeTraceEvent* ptr = buffer) return _trace_ReadAll(ptr, count);
        }

    }
}
