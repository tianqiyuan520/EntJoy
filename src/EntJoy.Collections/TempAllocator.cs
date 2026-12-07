using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 临时内存分配器：帧内 Temp 内存。大块（≥kPoolThreshold）走 free-list 分桶池，帧末 Reset 归还池而非直通 OS
    /// （避免每帧 new + 首次触摸缺页）；小块直通，碎块池化无收益。分配/释放快路径走 per-thread pending 列表
    /// （每线程一把私有无争用 gate，帧末 Reset 依次收集），全局 `_resetLock` 只由 Reset 与跨线程 Free 慢路径获取。
    /// </summary>
    public static class TempAllocator
    {
        // 池化阈值：≥64KB 才进池（覆盖 NativeArray 大缓冲）；MaxPerClass 防无限增长。与 PersistentAllocator 的池
        // 刻意分开：这里只池化 ≥64KB、靠块头记录 size class（释放时读回）、存活登记按线程维护并在 Reset 整批回收；
        // 对方全局复用、用 s_live 判归属、不写块头。合并要把「池化阈值 / 归属判定 / 块头 / 每类上限」四项都参数化。
        private const int kPoolThreshold = 64 * 1024;
        private const int HeaderSize = 16;
        private const int MaxClassIndex = 19;      // 2^19 = 512KB 上限；更大直通 OS
        private const int MaxPerClass = 32;

        private const int kOsMarker = MaxClassIndex + 1; // 无符号池块标记（直通 OS）

        private static readonly ConcurrentStack<IntPtr>[] _classes = new ConcurrentStack<IntPtr>[MaxClassIndex + 2];
        private static int s_allocs, s_frees, s_hits, s_misses, s_toOS;

        // 每线程存活登记。
        // 每个托管线程（主线程 / 原生 worker 的托管入口）一条登记表：
        // owner 单线程访问 → gate 无争用，分配/释放快路径不触碰任何跨线程共享锁。
        private sealed class ThreadEntry
        {
            public readonly object gate = new();
            public readonly List<Pending> items = new();
        }

        private readonly struct Pending
        {
            public readonly IntPtr Payload;   // 返回给调用者的指针
            public readonly int SafetyHandleIndex;
            public readonly byte Released;    // 1 = 已被用户手动 Free（Reset 跳过）

            public Pending(IntPtr payload, int safetyHandleIndex, byte released)
            {
                Payload = payload;
                SafetyHandleIndex = safetyHandleIndex;
                Released = released;
            }
        }

        [ThreadStatic]
        private static ThreadEntry? tls;
        private static readonly ConcurrentBag<ThreadEntry> s_entries = new();

        // Reset 期间的协调锁：只被 Reset 与跨线程 Free 慢路径获取（分配/释放快路径无锁）。
        private static readonly object _resetLock = new();

        /// <summary>
        /// 由 ECS 层在 World 初始化时注册：在释放 Temp 内存前完成所有活跃 Job。
        /// 签名：无参数、可抛异常（异常会被 Reset 捕获并在内存释放后重新抛出）。
        /// </summary>
        public static Action? OnBeforeReset;

        /// <summary>
        /// 由 ECS 层在 World 初始化时注册：在 Temp 内存释放完成后刷新调度器异常记录。
        /// </summary>
        public static Action? OnAfterReset;

        private static ThreadEntry GetOrCreateThreadEntry()
        {
            var e = tls;
            if (e != null) return e;
            e = new ThreadEntry();
            s_entries.Add(e); // 注册供 Reset 收集；线程退出残留的实例为空表（可忽略）
            tls = e;
            return e;
        }

        /// <summary>分配临时内存，并关联安全句柄索引。</summary>
        public static IntPtr Alloc(int size, int safetyHandleIndex)
        {
            // 0 字节（空容器）仍给 1 字节以便返回非空指针；负数是调用方的尺寸计算溢出，必须立刻失败。
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Allocation size must not be negative.");
            if (size == 0) size = 1;
            IntPtr payload;
            int idx;
            IntPtr basePtr;
            if (size >= kPoolThreshold && size <= (1 << MaxClassIndex))
            {
                idx = SizeClassPool.Index(size);
                var cls = _classes[idx];
                if (cls != null && cls.TryPop(out IntPtr ptr))
                {
                    WriteHeader(ptr, idx);
                    Interlocked.Increment(ref s_allocs);
                    Interlocked.Increment(ref s_hits);
                    payload = ptr + HeaderSize;
                }
                else
                {
                    Interlocked.Increment(ref s_allocs);
                    Interlocked.Increment(ref s_misses);
                    // 按 class 上界对齐分配（1 << idx），保证池复用返回的块容量恒 ≥ 该 class 内
                    // 任意请求，避免同 class 更大请求 pop 出更小块后越界写。
                    basePtr = Marshal.AllocHGlobal((1 << idx) + HeaderSize);
                    WriteHeader(basePtr, idx);
                    payload = basePtr + HeaderSize;
                }
            }
            else
            {
                // 小块直通：仍带 header（kOsMarker = 直接 OS 释放）
                Interlocked.Increment(ref s_allocs);
                Interlocked.Increment(ref s_toOS);
                idx = kOsMarker;
                basePtr = Marshal.AllocHGlobal((nint)size + HeaderSize);
                WriteHeader(basePtr, idx);
                payload = basePtr + HeaderSize;
            }

            // 存活登记：本线程私有列表（owner 无锁追加；Reset 持 gate 收集）。
            var entry = GetOrCreateThreadEntry();
            lock (entry.gate)
                entry.items.Add(new Pending(payload, safetyHandleIndex, 0));
            return payload;
        }

        /// <summary>释放临时内存（用户手动调用 Dispose 时调用），同时移除映射。</summary>
        public static void Free(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;

            // 快路径：本线程登记表（通常即分配线程；表很小，从尾扫热区）。
            var entry = tls;
            if (entry != null)
            {
                if (TryReleaseIn(entry, ptr, out bool found))
                {
                    if (found) return;
                }
            }

            // 慢路径：跨线程释放（罕见）或本线程表为空——持 Reset 锁遍历全部登记表，
            // 与 Reset 互斥保证"恰一次"释放（未在任一表找到 → 已释放过/未知，幂等忽略）。
            lock (_resetLock)
            {
                foreach (var e in s_entries)
                {
                    if (TryReleaseIn(e, ptr, out bool found2))
                    {
                        if (found2) return;
                    }
                }
            }
        }

        /// <summary>在单张登记表中查找并释放；返回是否命中（found）。</summary>
        private static bool TryReleaseIn(ThreadEntry e, IntPtr ptr, out bool found)
        {
            found = false;
            lock (e.gate)
            {
                var items = e.items;
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    var p = items[i];
                    if (p.Payload == ptr)
                    {
                        found = true;
                        if (p.Released == 0)
                        {
                            items[i] = new Pending(p.Payload, p.SafetyHandleIndex, 1);
                            FreeImpl(ptr);
                        }
                        return true;
                    }
                }
            }
            return false;
        }

        private static void FreeImpl(IntPtr ptr)
        {
            Interlocked.Increment(ref s_frees);
            if (ptr == IntPtr.Zero) return;
            // 所有块都带 header（class idx 或 kOsMarker=直通 OS）
            IntPtr basePtr = ptr - HeaderSize;
            int idx = ReadHeader(basePtr);
            if (idx < 0 || idx > MaxClassIndex)
            {
                // OS 直通块（含旧的无 header 块：idx 读成超界垃圾 → 按 OS 释放）
                Marshal.FreeHGlobal(basePtr);
                return;
            }
            var cls = SizeClassPool.GetOrCreate(_classes, idx);
            if (cls.Count < MaxPerClass)
                cls.Push(basePtr);
            else
            {
                Marshal.FreeHGlobal(basePtr);
                Interlocked.Increment(ref s_toOS);
            }
        }

        private static unsafe void WriteHeader(IntPtr basePtr, int idx)
        {
            *(int*)basePtr = idx;
        }

        private static unsafe int ReadHeader(IntPtr basePtr)
        {
            return *(int*)basePtr;
        }

        /// <summary>在帧末调用，释放所有未被手动释放的 Temp 内存，并标记对应的安全句柄为已释放。</summary>
        public static void Reset()
        {
            // ① 先完成所有活跃异步 Job，确保没有 C++ Worker 线程还在读写 Temp 内存。
            //    若 job 抛异常也须继续——下面的内存释放不能跳过。
            //    这一步必须在拿 `_resetLock` 之前做：跨线程 Free 的慢路径会拿同一把锁，若持锁等 job，
            //    而某个 job 恰好正在做跨线程 Temp 释放，就形成「Reset 等 job、job 等锁」的死锁。
            Exception? pending = null;
            try
            {
                OnBeforeReset?.Invoke();
            }
            catch (Exception ex)
            {
                pending = ex;
            }

            lock (_resetLock)
            {
                // ② 逐线程释放（锁内执行，无并发干扰）。
                //    即使 job 异常也必须执行，否则 Temp 内存 + 安全句柄泄漏，
                //    且活跃 job 跨帧运行会让主线程读未完成输出（数据竞态）。
                foreach (var e in s_entries)
                {
                    List<Pending> taken;
                    lock (e.gate)
                    {
                        // List 是引用类型：直接 taken = e.items 会让 Clear 清空同一实例，遍历空转。
                        // 必须快照拷贝，否则帧末回收永不执行 → 每帧泄漏 Temp 内存 + 安全句柄。
                        taken = new List<Pending>(e.items);
                        e.items.Clear();
                    }
                    foreach (var p in taken)
                    {
                        if (p.Released != 0) continue; // 用户已手动 Free
                        SafetyHandleManager.MarkReleased(p.SafetyHandleIndex);
#if DEBUG
                        // 帧末回收也是"容器已释放"的一种：不注销会让 LeakedCount 把正常回收计入泄漏。
                        DisposeSentinel.Unregister(p.SafetyHandleIndex);
#endif
                        FreeImpl(p.Payload);
                    }
                }

                // ③ 最后抛异常（job 异常 + 帧内未归属异常）。
                //    FlushRecordedExceptions 由 ECS 层通过 OnAfterReset 注册。
                //    回调自己抛异常时不能吞掉已捕获的作业异常：两个都要报出来，
                //    否则该帧的作业失败会随回调异常一起消失。
                Exception? afterReset = null;
                try { OnAfterReset?.Invoke(); }
                catch (Exception ex) { afterReset = ex; }

                if (pending != null && afterReset != null)
                    throw new AggregateException("Frame reset failed and job exceptions were pending.", pending, afterReset);
                if (pending != null) throw pending;
                if (afterReset != null) throw afterReset;
            }
        }

        public static (int allocs, int hits, int misses, int toOS) GetStats()
        {
            return (Volatile.Read(ref s_allocs), Volatile.Read(ref s_hits),
                    Volatile.Read(ref s_misses), Volatile.Read(ref s_toOS));
        }
    }
}
