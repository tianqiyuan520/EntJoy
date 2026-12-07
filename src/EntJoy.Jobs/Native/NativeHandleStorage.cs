using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.JobSystem
{
    // 槽位页保持地址稳定；代次校验防止旧副本访问复用后的所有权。
    // Gate 保护所有权转换，不包住任务执行或等待。原生合并只登记依赖，不执行用户作业。
    internal static unsafe class NativeHandleStorage
    {
        private struct Slot
        {
            public long Generation;
            public IntPtr Handle;
            public Slot* Next;
            public DependencyBlock* Dependencies;
        }
        private struct Page { public Page* Next; }
        // 副本各自持有原生引用。依赖信息保留到最后一个副本释放。
        internal struct DependencyBlock
        {
            public DependencyBlock* Next;
            public int Count;
            public int Capacity;
            public int Owners;
            public bool Combined;
        }
        private const int SlotsPerPage = 256;
        private const int PageHeaderSize = sizeof(long); // align generations on both 32-bit and 64-bit
        private static int _gate;
        private static bool _accepting = true;
        private static Slot* _free;
        private static Page* _pages;
        // 尚未完成、不能立即释放的子句柄：直接丢弃会抬高 refCount 造成永久泄漏，
        // 这里留存到它们完成后在后续 Release 里补释放（只释放已完成的句柄）。
        private static readonly List<NativeJobHandle> _deferredChildren = new();

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Enter()
        {
            var spin = new SpinWait();
            while (Interlocked.CompareExchange(ref _gate, 1, 0) != 0) spin.SpinOnce();
        }
        private static void Exit() => Volatile.Write(ref _gate, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NativeJobHandle CreateLocked(IntPtr handle, DependencyBlock* dependencies)
        {
            if (_free == null)
            {
                var page = (Page*)Marshal.AllocHGlobal(PageHeaderSize + SlotsPerPage * sizeof(Slot));
                page->Next = _pages;
                _pages = page;
                var slots = (Slot*)((byte*)page + PageHeaderSize);
                for (int i = 0; i < SlotsPerPage; i++)
                {
                    slots[i] = default;
                    slots[i].Next = _free;
                    _free = slots + i;
                }
            }
            Slot* slot = _free;
            _free = slot->Next;
            Volatile.Write(ref slot->Generation, slot->Generation + 1);
            slot->Dependencies = dependencies;
            Volatile.Write(ref slot->Handle, handle);
            return new NativeJobHandle((IntPtr)slot, slot->Generation);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static NativeJobHandle Create(IntPtr handle)
        {
            NativeJobHandle created = default;
            bool accepted = false;
            bool drainDeferred = false;
            try
            {
                Enter();
                try
                {
                    // 槽位复用点顺带排空一次补释放表：它只在 Release 与这里排空，
                    // 最后一个 owner 之后若再无 Release，未完成子句柄的引用就永远不会归还。
                    drainDeferred = _deferredChildren.Count != 0;
                    if (_accepting) { created = CreateLocked(handle, null); accepted = true; }
                }
                finally { Exit(); }
            }
            catch
            {
                NativeJobCore.JobSystem_ReleaseHandle(handle);
                throw;
            }
            if (accepted)
            {
                if (drainDeferred) DrainDeferredChildren();
                return created;
            }
            // 调度器已关停：原生侧受理过的句柄在这里释放，作业不会执行。
            // 返回 default 会让调用方拿到 IsCompleted==true 的假句柄，必须显式失败。
            NativeJobCore.JobSystem_ReleaseHandle(handle);
            throw new ObjectDisposedException(
                nameof(JobScheduler),
                "The job scheduler has been shut down; the job was not submitted.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr GetHandle(NativeJobHandle token)
        {
            var slot = (Slot*)token.Slot;
            if (slot == null || Volatile.Read(ref slot->Generation) != token.Generation) return IntPtr.Zero;
            IntPtr handle = Volatile.Read(ref slot->Handle);
            return Volatile.Read(ref slot->Generation) == token.Generation ? handle : IntPtr.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static IntPtr Retain(NativeJobHandle token)
        {
            if (token.Slot == IntPtr.Zero) return IntPtr.Zero;
            Enter();
            try
            {
                IntPtr handle = GetHandle(token);
                if (handle != IntPtr.Zero) NativeJobCore.JobSystem_RetainHandle(handle);
                return handle;
            }
            finally { Exit(); }
        }

        /// <summary>
        /// 为独立账本创建一个原生句柄所有者。用户 Complete/Release 消费原句柄时，
        /// 该副本仍保留自己的槽位和 native 引用，World 屏障不会被绕过。
        /// </summary>
        internal static NativeJobHandle Duplicate(NativeJobHandle token)
        {
            Enter();
            try
            {
                IntPtr handle = GetHandle(token);
                if (handle == IntPtr.Zero) return default;
                if (!_accepting) throw new ObjectDisposedException(nameof(JobScheduler));

                var source = (Slot*)token.Slot;
                var block = source->Dependencies;
                if (block == null)
                    source->Dependencies = block = RentDependencies(0, combined: false);
                var duplicate = CreateLocked(handle, block);
                block->Owners++;
                NativeJobCore.JobSystem_RetainHandle(handle);
                return duplicate;
            }
            finally { Exit(); }
        }

        internal static void CollectCombinedFailures(NativeJobHandle root, bool nativeErrors, bool managedErrors,
            List<ulong> batchIds, List<ExceptionDispatchInfo> failures)
        {
            Enter();
            try
            {
                if (GetHandle(root) == IntPtr.Zero || ((Slot*)root.Slot)->Dependencies == null
                    || !((Slot*)root.Slot)->Dependencies->Combined) return;

                var pending = new Stack<NativeJobHandle>();
                var visited = new HashSet<NativeJobHandle> { root };
                pending.Push(root);
                while (pending.TryPop(out var token))
                {
                    DependencyBlock* block = ((Slot*)token.Slot)->Dependencies;
                    if (block == null || !block->Combined) continue;
                    for (int i = 0; i < block->Count; i++)
                    {
                        NativeJobHandle child = Tokens(block)[i];
                        IntPtr handle = GetHandle(child);
                        if (handle == IntPtr.Zero || !visited.Add(child)
                            || NativeJobCore.JobSystem_IsCompleted(handle) == 0) continue;
                        if (nativeErrors && NativeJobCore.TakeCompletedError(handle) is Exception failure)
                            failures.Add(ExceptionDispatchInfo.Capture(failure));
                        if (managedErrors) batchIds.Add(NativeJobCore.JobSystem_GetDiagnosticBatchId(handle));
                        pending.Push(child);
                    }
                }
            }
            finally { Exit(); }
        }

        private static bool HasUnobservedFailureLocked(NativeJobHandle token, IntPtr handle, bool checkNativeErrors)
        {
            bool checkManagedErrors = NativeJobCore.HasPendingJobExceptions;
            if (!checkManagedErrors && !checkNativeErrors) return false;
            if (HasFailure(handle)) return true;

            DependencyBlock* block = ((Slot*)token.Slot)->Dependencies;
            if (block == null || !block->Combined) return false;
            var pending = new Stack<NativeJobHandle>();
            var visited = new HashSet<NativeJobHandle> { token };
            pending.Push(token);
            while (pending.TryPop(out var current))
            {
                block = ((Slot*)current.Slot)->Dependencies;
                if (block == null || !block->Combined) continue;
                for (int i = 0; i < block->Count; i++)
                {
                    var child = Tokens(block)[i];
                    IntPtr childHandle = GetHandle(child);
                    if (childHandle == IntPtr.Zero || !visited.Add(child)) continue;
                    if (HasFailure(childHandle)) return true;
                    pending.Push(child);
                }
            }
            return false;

            bool HasFailure(IntPtr candidate) =>
                (checkManagedErrors && NativeJobCore.HasRecordedJobException(candidate)) ||
                (checkNativeErrors && NativeJobCore.MayHaveCompletedError(candidate));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static DependencyBlock* RentDependencies(int capacity, bool combined)
        {
            int bytes = checked(sizeof(DependencyBlock) + capacity * (sizeof(NativeJobHandle) + sizeof(IntPtr)));
            var block = (DependencyBlock*)NativeJobCore.ContextPool.Rent(bytes);
            block->Next = null;
            block->Count = 0;
            block->Capacity = capacity;
            block->Owners = 1;
            block->Combined = combined;
            return block;
        }
        private static NativeJobHandle* Tokens(DependencyBlock* block) => (NativeJobHandle*)(block + 1);
        private static IntPtr* Handles(DependencyBlock* block) => (IntPtr*)(Tokens(block) + block->Capacity);
        private static void ReturnDependencies(DependencyBlock* block)
        {
            int bytes = sizeof(DependencyBlock) + block->Capacity * (sizeof(NativeJobHandle) + sizeof(IntPtr));
            NativeJobCore.ContextPool.Return((IntPtr)block, bytes);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static NativeJobHandle Combine(ReadOnlySpan<JobHandle> jobs, ReadOnlySpan<NativeJobHandle> native, int capacity = -1)
        {
            int length = jobs.IsEmpty ? native.Length : jobs.Length;
            if (capacity < 0)
            {
                capacity = 0;
                for (int i = 0; i < length; i++)
                    if ((jobs.IsEmpty ? native[i] : jobs[i]._nativeHandle).Slot != IntPtr.Zero) capacity++;
            }
            if (capacity == 0) return default;
            DependencyBlock* block = RentDependencies(capacity, combined: true);
            IntPtr combined = IntPtr.Zero;
            try
            {
                Enter();
                try
                {
                    // 关停期必须显式失败：返回 default 会让调用方拿到"无依赖"的假句柄，
                    // 依赖被静默丢弃、下游作业越过依赖提前执行（与 Create 的关停语义一致）。
                    if (!_accepting)
                        throw new ObjectDisposedException(
                            nameof(JobScheduler),
                            "The job scheduler has been shut down; the dependencies were not combined.");
                    for (int i = 0; i < length; i++)
                    {
                        NativeJobHandle token = jobs.IsEmpty ? native[i] : jobs[i]._nativeHandle;
                        if (token.Slot == IntPtr.Zero) continue;
                        IntPtr handle = GetHandle(token);
                        if (handle == IntPtr.Zero)
                            throw new InvalidOperationException(
                                "A dependency handle is no longer valid; the dependencies were not combined.");
                        if (block->Count == capacity) throw new InvalidOperationException("Dependency input changed during combination.");
                        Tokens(block)[block->Count] = token;
                        Handles(block)[block->Count++] = handle;
                    }
                    if (block->Count == 1)
                    {
                        combined = Handles(block)[0];
                        NativeJobCore.JobSystem_RetainHandle(combined);
                    }
                    else if (block->Count > 1)
                        combined = NativeJobCore.JobSystem_CombineDependencies(Handles(block), block->Count);
                    // 原生侧拒绝合并（某个子句柄已失效）时必须显式失败：返回 default 会让调用方
                    // 以为"没有依赖"，从而越过依赖提前执行。
                    if (combined == IntPtr.Zero)
                        throw new InvalidOperationException(
                            "A dependency handle is no longer valid; the dependencies were not combined.");
                    NativeJobHandle result = CreateLocked(combined, block);
                    combined = IntPtr.Zero;
                    block = null;
                    return result;
                }
                finally { Exit(); }
            }
            finally
            {
                if (combined != IntPtr.Zero) NativeJobCore.JobSystem_ReleaseHandle(combined);
                if (block != null) ReturnDependencies(block);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static DependencyBlock* TakeLocked(NativeJobHandle token, out IntPtr handle,
            bool dependency, bool checkNativeErrors, bool releaseCompletedFailure,
            out bool defer, out bool lastOwner, out bool unobservedFailure)
        {
            handle = IntPtr.Zero;
            defer = false;
            lastOwner = false;
            unobservedFailure = false;
            if (token.Slot == IntPtr.Zero) return null;
            DependencyBlock* block;
            bool completed;
            handle = GetHandle(token);
            if (handle == IntPtr.Zero) return null;
            var slot = (Slot*)token.Slot;
            completed = NativeJobCore.JobSystem_IsCompleted(handle) != 0;
            bool failure = dependency && completed && HasUnobservedFailureLocked(token, handle, checkNativeErrors);
            if (dependency && (!completed || (failure && !releaseCompletedFailure)))
            {
                defer = !completed;
                handle = IntPtr.Zero;
                return null;
            }
            unobservedFailure = failure;
            block = slot->Dependencies;
            slot->Dependencies = null;
            Volatile.Write(ref slot->Handle, IntPtr.Zero);
            if (slot->Generation != long.MaxValue)
            {
                slot->Next = _free;
                _free = slot;
            }
            lastOwner = block == null || --block->Owners == 0;
            if (!lastOwner) return null;
            if (block != null && !completed)
            {
                ReturnDependencies(block);
                return null;
            }
            return block;
        }

        internal static bool TryReleaseCompleted(NativeJobHandle token)
        {
            DependencyBlock* pending;
            IntPtr handle;
            Enter();
            try
            {
                pending = TakeLocked(token, out handle, dependency: true,
                    checkNativeErrors: true, releaseCompletedFailure: false, out _, out _, out _);
                if (handle == IntPtr.Zero) return GetHandle(token) == IntPtr.Zero;
            }
            finally { Exit(); }
            NativeJobCore.JobSystem_ReleaseHandle(handle);
            ReleaseDependencies(pending, checkNativeErrors: true);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Release(NativeJobHandle token, bool checkNativeErrors = true)
        {
            if (token.Slot == IntPtr.Zero) return;
            DependencyBlock* pending;
            IntPtr root;
            bool lastOwner;
            Enter();
            try { pending = TakeLocked(token, out root, dependency: false, checkNativeErrors,
                releaseCompletedFailure: false, out _, out lastOwner, out _); }
            finally { Exit(); }
            if (root != IntPtr.Zero)
            {
                // 释放前先把本批记录的异常打印出来：Release 不抛，但失败不能无声消失。
                if (lastOwner) NativeJobCore.ReportOrphanedJobExceptions(root);
                NativeJobCore.JobSystem_ReleaseHandle(root);
            }
            ReleaseDependencies(pending, checkNativeErrors);
            DrainDeferredChildren();
        }

        private static void ReleaseDependencies(DependencyBlock* pending, bool checkNativeErrors)
        {
            while (pending != null)
            {
                DependencyBlock* current = pending;
                pending = current->Next;
                int count = 0;
                List<IntPtr> orphans = null;
                Enter();
                try
                {
                    for (int i = 0; i < current->Count; i++)
                    {
                        DependencyBlock* child = TakeLocked(Tokens(current)[i],
                            out IntPtr handle, dependency: true, checkNativeErrors, releaseCompletedFailure: true,
                            out bool defer, out _, out bool unobservedFailure);
                        if (handle != IntPtr.Zero)
                        {
                            Handles(current)[count++] = handle;
                            if (unobservedFailure) (orphans ??= new List<IntPtr>()).Add(handle);
                        }
                        else if (defer) _deferredChildren.Add(Tokens(current)[i]);
                        if (child == null) continue;
                        child->Next = pending;
                        pending = child;
                    }
                }
                finally { Exit(); }
                if (orphans != null)
                    foreach (var orphan in orphans) NativeJobCore.ReportOrphanedJobExceptions(orphan);
                if (count != 0) NativeJobCore.JobSystem_ReleaseHandles(Handles(current), count);
                ReturnDependencies(current);
            }
        }

        // Deferred handles may belong to a different dependency graph from the one just completed.
        private static void DrainDeferredChildren()
        {
            List<IntPtr> ready = null;
            DependencyBlock* dependencies = null;
            List<IntPtr> orphans = null;
            Enter();
            try
            {
                int write = 0;
                for (int i = 0; i < _deferredChildren.Count; i++)
                {
                    var token = _deferredChildren[i];
                    var child = TakeLocked(token, out IntPtr handle, dependency: true, checkNativeErrors: true,
                        releaseCompletedFailure: true, out bool defer, out _, out bool unobservedFailure);
                    if (defer) _deferredChildren[write++] = token;
                    if (handle != IntPtr.Zero)
                    {
                        (ready ??= new List<IntPtr>()).Add(handle);
                        if (unobservedFailure) (orphans ??= new List<IntPtr>()).Add(handle);
                    }
                    if (child != null)
                    {
                        child->Next = dependencies;
                        dependencies = child;
                    }
                }
                _deferredChildren.RemoveRange(write, _deferredChildren.Count - write);
            }
            finally { Exit(); }
            if (orphans != null)
                foreach (var orphan in orphans) NativeJobCore.ReportOrphanedJobExceptions(orphan);
            if (ready != null)
                fixed (IntPtr* handles = CollectionsMarshal.AsSpan(ready))
                    NativeJobCore.JobSystem_ReleaseHandles(handles, ready.Count);
            ReleaseDependencies(dependencies, checkNativeErrors: true);
        }

        internal static void SetAccepting(bool accepting)
        {
            Enter();
            try { _accepting = accepting; }
            finally { Exit(); }
        }

        // 槽位页为进程内高水位缓存，关闭并排空后仍保留地址，以便旧副本安全失效。
        internal static void ReleaseAll()
        {
            for (Page* page = _pages; page != null; page = page->Next)
            {
                var slots = (Slot*)((byte*)page + PageHeaderSize);
                for (int i = 0; i < SlotsPerPage; i++)
                    if (slots[i].Handle != IntPtr.Zero)
                        Release(new NativeJobHandle((IntPtr)(slots + i), slots[i].Generation));
            }
        }
    }
}
