using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 临时内存分配器：帧内 Temp 内存。大块（≥kPoolThreshold）走 free-list 分桶池，帧末 Reset 归还池而非直通 OS
    /// （避免每帧 new + 首次触摸缺页）；小块直通，碎块池化无收益。分配/释放快路径走 per-thread pending 列表
    /// （每线程一把锁，帧末逐表回收），全局 `_resetLock` 只由 Reset 与跨线程 Free 慢路径获取。
    /// </summary>
    public static unsafe class TempAllocator
    {
        // 池化阈值：≥64KB 才进池（覆盖 NativeArray 大缓冲）；MaxPerClass 防无限增长。与 PersistentAllocator 的池
        // 刻意分开：这里只池化 ≥64KB、靠块头记录 size class（释放时读回）、存活登记按线程维护并在 Reset 整批回收；
        // 对方全局复用、用 s_live 判归属、不写块头。合并要把「池化阈值 / 归属判定 / 块头 / 每类上限」四项都参数化。
        private const int kPoolThreshold = 64 * 1024;
        private struct AllocationHeader
        {
            public int Class;
            public int Offset;
        }
        private const int MaxClassIndex = 19;      // 2^19 = 512KB 上限；更大直通 OS
        private const int MaxPerClass = 32;

        private const int kOsMarker = MaxClassIndex + 1; // 无符号池块标记（直通 OS）

        private static readonly ConcurrentStack<IntPtr>[] _classes = new ConcurrentStack<IntPtr>[MaxClassIndex + 2];
        private static int s_allocs, s_hits, s_misses, s_toOS;

        // 每线程存活登记。
        // 每个托管线程（主线程 / 原生 worker 的托管入口）一条登记表：
        // 分配和同线程释放只持有这张表的锁。
        private sealed class ThreadEntry
        {
            public readonly Thread Owner = Thread.CurrentThread;
            public readonly object gate = new();
            public readonly List<(IntPtr Payload, AtomicSafetyHandle Safety)> items = new();
        }

        [ThreadStatic]
        private static ThreadEntry? tls;
        private static readonly List<ThreadEntry> s_entries = new();

        // 保护登记表列表，并串行执行 Reset 与跨线程 Free。
        private static readonly object _resetLock = new();
        private static readonly object s_frameGate = new();
        // 计数与回收状态共享一次原子切换，最后一帧退出时不会放入新帧。
        private const int Resetting = -1;
        private static int s_frameCount;
        [ThreadStatic] private static bool s_insideReset;

        /// <summary>
        /// Temp 回收前的用户回调。回调须先等完自己管理的作业，再报告作业异常。
        /// </summary>
        public static Action? OnBeforeReset;

        // 返回等待完成后观察到的作业异常。抛出表示屏障未完成，Reset 保留内存。
        internal static Func<ExceptionDispatchInfo?>? DrainJobsBeforeReset;

        /// <summary>
        /// 由 ECS 层在 World 初始化时注册：在 Temp 内存释放完成后刷新调度器异常记录。
        /// </summary>
        public static Action? OnAfterReset;

        private static ThreadEntry GetOrCreateThreadEntry()
        {
            var e = tls;
            if (e != null) return e;
            e = new ThreadEntry();
            lock (_resetLock)
                s_entries.Add(e);
            tls = e;
            return e;
        }

        /// <summary>分配临时内存，并关联安全句柄索引。</summary>
        public static IntPtr Alloc(int size, int safetyHandleIndex) => Alloc(size, safetyHandleIndex, IntPtr.Size);

        internal static IntPtr Alloc(int size, int safetyHandleIndex, int alignment)
        {
            // 0 字节（空容器）仍给 1 字节以便返回非空指针；负数是调用方的尺寸计算溢出，必须立刻失败。
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Allocation size must not be negative.");
            if (size == 0) size = 1;
            var safety = SafetyHandleManager.GetActiveHandle(safetyHandleIndex);
            var entry = GetOrCreateThreadEntry();
            const int prefixSize = UnsafeUtility.MinimumBufferAlignment;
            alignment = Math.Max(alignment, prefixSize);
            long bytes = (long)size + alignment - prefixSize;
            int idx;
            IntPtr basePtr;
            if (size >= kPoolThreshold && bytes <= (1 << MaxClassIndex))
            {
                idx = SizeClassPool.Index((int)bytes);
                var cls = _classes[idx];
                if (cls != null && cls.TryPop(out basePtr))
                {
                    Interlocked.Increment(ref s_allocs);
                    Interlocked.Increment(ref s_hits);
                }
                else
                {
                    Interlocked.Increment(ref s_allocs);
                    Interlocked.Increment(ref s_misses);
                    // 按 class 上界对齐分配（1 << idx），保证池复用返回的块容量恒 ≥ 该 class 内
                    // 任意请求，避免同 class 更大请求 pop 出更小块后越界写。
                    basePtr = UnsafeUtility.AllocateBufferBacking((1 << idx) + prefixSize);
                }
            }
            else
            {
                // 小块直通：仍带 header（kOsMarker = 直接 OS 释放）
                Interlocked.Increment(ref s_allocs);
                Interlocked.Increment(ref s_toOS);
                idx = kOsMarker;
                basePtr = UnsafeUtility.AllocateBufferBacking(bytes + prefixSize);
            }

            var payload = (IntPtr)UnsafeUtility.AlignAddress((nuint)basePtr + prefixSize, alignment);
            *((AllocationHeader*)payload - 1) = new AllocationHeader
            {
                Class = idx,
                Offset = (int)((byte*)payload - (byte*)basePtr)
            };
            try
            {
                lock (entry.gate) entry.items.Add((payload, safety));
            }
            catch
            {
                FreeImpl(payload);
                throw;
            }
            return payload;
        }

        /// <summary>释放临时内存（用户手动调用 Dispose 时调用），同时移除映射。</summary>
        public static void Free(IntPtr ptr) => Free(ptr, safety: null);

        internal static void Free(IntPtr ptr, AtomicSafetyHandle? safety)
        {
            if (ptr == IntPtr.Zero) return;

            // 快路径：本线程登记表（通常即分配线程；表很小，从尾扫热区）。
            var entry = tls;
            if (entry != null && TryReleaseIn(entry, ptr, safety)) return;

            // 慢路径：跨线程释放（罕见）或本线程表为空——持 Reset 锁遍历全部登记表，
            // 与 Reset 互斥保证"恰一次"释放（未在任一表找到 → 已释放过/未知，幂等忽略）。
            lock (_resetLock)
            {
                foreach (var e in s_entries)
                    if (TryReleaseIn(e, ptr, safety)) return;
            }
        }

        private static bool TryReleaseIn(ThreadEntry e, IntPtr ptr, AtomicSafetyHandle? safety)
        {
            lock (e.gate)
            {
                var items = e.items;
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if (items[i].Payload != ptr || (safety.HasValue && items[i].Safety != safety.Value)) continue;
                    int last = items.Count - 1;
                    items[i] = items[last];
                    items.RemoveAt(last);
                    FreeImpl(ptr);
                    return true;
                }
            }
            return false;
        }

        private static void FreeImpl(IntPtr ptr)
        {
            var header = *((AllocationHeader*)ptr - 1);
            IntPtr basePtr = ptr - header.Offset;
            if (header.Class == kOsMarker)
            {
                UnsafeUtility.FreeBufferBacking(basePtr);
                return;
            }
            var cls = SizeClassPool.GetOrCreate(_classes, header.Class);
            if (cls.Count < MaxPerClass)
                cls.Push(basePtr);
            else
            {
                UnsafeUtility.FreeBufferBacking(basePtr);
                Interlocked.Increment(ref s_toOS);
            }
        }

        internal static void EnterFrame()
        {
            if (JobExecutionContext.Depth != 0)
                throw new InvalidOperationException("A scheduled job cannot update a World.");
            while (true)
            {
                int count = Volatile.Read(ref s_frameCount);
                if (count != Resetting)
                {
                    if (Interlocked.CompareExchange(ref s_frameCount, count + 1, count) == count) return;
                    continue;
                }

                if (s_insideReset)
                    throw new InvalidOperationException("A World cannot update inside a Temp reset callback.");
                lock (s_frameGate)
                    while (Volatile.Read(ref s_frameCount) == Resetting)
                        Monitor.Wait(s_frameGate);
            }
        }

        internal static void ExitFrame()
        {
            while (true)
            {
                int count = Volatile.Read(ref s_frameCount);
                if (count <= 0)
                    throw new InvalidOperationException("TempAllocator.ExitFrame called without a matching EnterFrame.");
                if (Interlocked.CompareExchange(ref s_frameCount, count == 1 ? Resetting : count - 1, count) != count)
                    continue;
                if (count == 1) ResetAndOpenFrameGate();
                return;
            }
        }

        /// <summary>在所有帧和 Temp 使用者退出后手动回收。最后一帧退出时自动等候已登记的作业并回收。</summary>
        public static void Reset()
        {
            if (JobExecutionContext.Depth != 0)
                throw new InvalidOperationException("A scheduled job cannot reset Temp memory.");
            if (Interlocked.CompareExchange(ref s_frameCount, Resetting, 0) != 0)
                throw new InvalidOperationException("Temp memory can only be reset between World frames and outside reset callbacks.");
            ResetAndOpenFrameGate();
        }

        private static void ResetAndOpenFrameGate()
        {
            s_insideReset = true;
            try { ResetCore(); }
            finally
            {
                lock (s_frameGate)
                {
                    s_insideReset = false;
                    Volatile.Write(ref s_frameCount, 0);
                    Monitor.PulseAll(s_frameGate);
                }
            }
        }

        private static void ResetCore()
        {
            // 等待在锁外执行，允许作业通过跨线程 Free 的慢路径。
            ExceptionDispatchInfo? beforeReset = null;
            try
            {
                OnBeforeReset?.Invoke();
            }
            catch (Exception ex)
            {
                beforeReset = ExceptionDispatchInfo.Capture(ex);
            }
            var jobFailure = DrainJobsBeforeReset?.Invoke();

            lock (_resetLock)
            {
                foreach (var e in s_entries)
                {
                    lock (e.gate)
                    {
                        foreach (var p in e.items)
                        {
                            SafetyHandleManager.ReleaseTemp(p.Safety);
                            FreeImpl(p.Payload);
                        }
                        e.items.Clear();
                    }
                }
                s_entries.RemoveAll(static entry => !entry.Owner.IsAlive);
            }

            ExceptionDispatchInfo? afterReset = null;
            try { OnAfterReset?.Invoke(); }
            catch (Exception ex) { afterReset = ExceptionDispatchInfo.Capture(ex); }

            var first = beforeReset ?? jobFailure ?? afterReset;
            if (first == null) return;
            var second = beforeReset != null ? jobFailure ?? afterReset : jobFailure != null ? afterReset : null;
            if (second == null) first.Throw();
            if (beforeReset != null && jobFailure != null && afterReset != null)
                throw new AggregateException("Temp reset reported multiple failures.",
                    beforeReset.SourceException, jobFailure.SourceException, afterReset.SourceException);
            throw new AggregateException("Temp reset reported multiple failures.", first.SourceException, second!.SourceException);
        }

        public static (int allocs, int hits, int misses, int toOS) GetStats()
        {
            return (Volatile.Read(ref s_allocs), Volatile.Read(ref s_hits),
                    Volatile.Read(ref s_misses), Volatile.Read(ref s_toOS));
        }
    }
}
