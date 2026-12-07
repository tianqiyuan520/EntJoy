using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
        internal struct DependencyBlock
        {
            public DependencyBlock* Next;
            public int Count;
            public int Capacity;
        }
        private const int SlotsPerPage = 256;
        private const int PageHeaderSize = sizeof(long); // align generations on both 32-bit and 64-bit
        private const int CompletedFlagOffset = 4;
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
        internal static NativeJobHandle Create(IntPtr handle, DependencyBlock* dependencies = null)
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
                    if (_accepting) { created = CreateLocked(handle, dependencies); accepted = true; }
                }
                finally { Exit(); }
            }
            catch
            {
                NativeJobCore.JobSystem_ReleaseHandle(handle);
                if (dependencies != null) ReturnDependencies(dependencies);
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
            if (dependencies != null) ReturnDependencies(dependencies);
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
        /// 取本句柄的子句柄（Combine 出来的依赖块），仅复制原生句柄值，不改变所有权。
        /// 用于 Complete 时把子批的异常一并取走 —— 只按本句柄的 batchId 取，会漏掉子批记录。
        /// </summary>
        internal static int GetChildHandles(NativeJobHandle token, Span<IntPtr> buffer)
        {
            if (token.Slot == IntPtr.Zero || buffer.IsEmpty) return 0;
            Enter();
            try
            {
                var slot = (Slot*)token.Slot;
                if (slot->Generation != token.Generation || slot->Dependencies == null) return 0;
                DependencyBlock* block = slot->Dependencies;
                IntPtr* handles = Handles(block);
                int count = Math.Min(block->Count, buffer.Length);
                for (int i = 0; i < count; i++) buffer[i] = handles[i];
                return count;
            }
            finally { Exit(); }
        }

        internal static bool IsCompleted(NativeJobHandle token)
        {
            IntPtr handle = Retain(token);
            if (handle == IntPtr.Zero) return false;
            try { return Volatile.Read(ref *((byte*)handle + CompletedFlagOffset)) != 0; }
            finally { NativeJobCore.JobSystem_ReleaseHandle(handle); }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static DependencyBlock* RentDependencies(int capacity)
        {
            int bytes = checked(sizeof(DependencyBlock) + capacity * (sizeof(NativeJobHandle) + sizeof(IntPtr)));
            var block = (DependencyBlock*)NativeJobCore.ContextPool.Rent(bytes);
            block->Next = null;
            block->Count = 0;
            block->Capacity = capacity;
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
                    if ((jobs.IsEmpty ? native[i] : jobs[i]._nativeHandle).IsValid) capacity++;
            }
            if (capacity == 0) return default;
            DependencyBlock* block = RentDependencies(capacity);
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
                        if (handle == IntPtr.Zero) continue;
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
                    if (combined == IntPtr.Zero) return default;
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
        internal static NativeJobHandle CreateDependent(IntPtr handle, NativeJobHandle? dependency)
        {
            if (handle == IntPtr.Zero) return default;
            DependencyBlock* block = null;
            if (dependency.HasValue && dependency.Value.IsValid)
            {
                try { block = RentDependencies(1); }
                catch { NativeJobCore.JobSystem_ReleaseHandle(handle); throw; }
                Tokens(block)[0] = dependency.Value;
                block->Count = 1;
            }
            return Create(handle, block);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static DependencyBlock* TakeLocked(NativeJobHandle token, out IntPtr handle,
            bool requireCompleted, out bool tokenValid)
        {
            handle = IntPtr.Zero;
            tokenValid = false;
            if (token.Slot == IntPtr.Zero) return null;
            DependencyBlock* block;
            bool completed;
            handle = GetHandle(token);
            if (handle == IntPtr.Zero) return null;
            tokenValid = true;
            var slot = (Slot*)token.Slot;
            completed = Volatile.Read(ref *((byte*)handle + CompletedFlagOffset)) != 0;
            if (requireCompleted && !completed) { handle = IntPtr.Zero; return null; }
            block = slot->Dependencies;
            slot->Dependencies = null;
            Volatile.Write(ref slot->Handle, IntPtr.Zero);
            if (slot->Generation != long.MaxValue)
            {
                slot->Next = _free;
                _free = slot;
            }
            // 依赖块的回收与"是否有待抛异常"无关：异常只决定是否重抛，不能决定子句柄的引用是否归还。
            // 一旦把两者耦合，任意一个没人 Complete 的异常就会让全进程的依赖句柄永久泄漏。
            if (block != null && !completed)
            {
                ReturnDependencies(block);
                block = null;
            }
            return block;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Release(NativeJobHandle token)
        {
            if (token.Slot == IntPtr.Zero) return;
            DependencyBlock* pending;
            IntPtr root;
            Enter();
            try { pending = TakeLocked(token, out root, requireCompleted: false, out _); }
            finally { Exit(); }
            if (root != IntPtr.Zero)
            {
                // 释放前先把本批记录的异常打印出来：Release 不抛，但失败不能无声消失。
                NativeJobCore.ReportOrphanedJobExceptions(root);
                NativeJobCore.JobSystem_ReleaseHandle(root);
            }
            while (pending != null)
            {
                DependencyBlock* current = pending;
                pending = current->Next;
                int count = 0;
                Enter();
                try
                {
                    for (int i = 0; i < current->Count; i++)
                    {
                        DependencyBlock* child = TakeLocked(Tokens(current)[i],
                            out IntPtr handle, requireCompleted: true, out bool childValid);
                        if (handle != IntPtr.Zero) Handles(current)[count++] = handle;
                        else if (childValid) _deferredChildren.Add(Tokens(current)[i]);   // 未完成：留到下次补释放
                        if (child == null) continue;
                        child->Next = pending;
                        pending = child;
                    }
                }
                finally { Exit(); }
                if (count != 0) NativeJobCore.JobSystem_ReleaseHandles(Handles(current), count);
                ReturnDependencies(current);
            }

            DrainDeferredChildren();
        }

        // 补释放此前未完成的子句柄：只在 completed 标志已置位时释放；句柄已失效（被 owner 释放/代次不符）的直接丢弃。
        // 缓冲区长度必须在 gate 内取：_deferredChildren 只在 gate 内增删，gate 外取长度会按旧值分配、按新值遍历。
        private static void DrainDeferredChildren()
        {
            int readyCount = 0;
            IntPtr* readyPtr = null;
            Enter();
            try
            {
                int pending = _deferredChildren.Count;
                if (pending != 0)
                {
                    IntPtr* ready = stackalloc IntPtr[pending];
                    readyPtr = ready;
                    int write = 0;
                    for (int i = 0; i < _deferredChildren.Count; i++)
                    {
                        var token = _deferredChildren[i];
                        var child = TakeLocked(token, out IntPtr handle, requireCompleted: true, out bool valid);
                        if (handle == IntPtr.Zero)
                        {
                            if (valid) _deferredChildren[write++] = token;   // 仍未完成：留到下次
                            continue;                                        // 句柄已失效：丢弃，不再无限累积
                        }
                        ready[readyCount++] = handle;
                        if (child != null) ReturnDependencies(child);
                    }
                    _deferredChildren.RemoveRange(write, _deferredChildren.Count - write);
                }
            }
            finally { Exit(); }
            if (readyCount > 0) NativeJobCore.JobSystem_ReleaseHandles(readyPtr, readyCount);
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
