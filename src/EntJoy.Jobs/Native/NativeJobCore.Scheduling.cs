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
