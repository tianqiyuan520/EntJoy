using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// Allocator.Persistent 的 free-list 分配器（参考 Unity AllocatorManager / ContextPool 范式）。
    /// 线程安全（ConcurrentStack），可被 worker 线程 job 内分配/释放。
    /// 存活表按返回指针记录分桶索引；未知指针不会被释放。
    /// </summary>
    public static unsafe class PersistentAllocator
    {
        // payload 始终从块基址偏移 HeaderSize 开始：这段前缀保留给分配器内部使用，
        // 记账改由 s_live 承担，因此不得缩小偏移——缩小会让既有调用方的 payload 落点整体前移。
        private const int HeaderSize = 16;
        // 与 TempAllocator 的池刻意分开：这里全局复用、用 s_live 判归属、不写块头，超过 MaxClassIndex 直通 OS；
        // TempAllocator 只池化 ≥64KB、靠块头记录 size class、存活登记按线程维护并在 Reset 时整批回收。
        // 合并要把「池化阈值 / 归属判定 / 块头 / 每类上限」四项都参数化，抽象成本高于这两份实现。
        private const int MaxClassIndex = 30;      // 2^30 = 1GB；超过直通 OS
        private const int MaxPerClass = 64;        // 每类保留块数上限，防内存无限增长

        private static readonly ConcurrentStack<IntPtr>[] _classes = new ConcurrentStack<IntPtr>[MaxClassIndex + 1];
        private static readonly ConcurrentDictionary<IntPtr, int> s_live = new ConcurrentDictionary<IntPtr, int>();

        // 统计（Interlocked）
        private static int s_allocs;
        private static int s_frees;
        private static int s_hits;
        private static int s_misses;
        private static int s_toOS;
        private static int s_foreign;

        public static void* Alloc(int size)
        {
            // 0 字节（空容器）仍给 1 字节以便返回非空指针；负数是调用方的尺寸计算溢出，必须立刻失败。
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Allocation size must not be negative.");
            if (size == 0) size = 1;

            int idx = SizeClassPool.Index(size);
            if (idx < 0 || idx > MaxClassIndex)
            {
                // 超大块直通 OS
                IntPtr basePtr = Marshal.AllocHGlobal((nint)size + HeaderSize);
                s_live.TryAdd(basePtr + HeaderSize, -1);
                Interlocked.Increment(ref s_allocs);
                Interlocked.Increment(ref s_misses);
                return (void*)(basePtr + HeaderSize);
            }

            var cls = _classes[idx];
            if (cls != null && cls.TryPop(out IntPtr ptr))
            {
                s_live.TryAdd(ptr + HeaderSize, idx);
                Interlocked.Increment(ref s_allocs);
                Interlocked.Increment(ref s_hits);
                return (void*)(ptr + HeaderSize);
            }

            IntPtr newPtr = Marshal.AllocHGlobal((1 << idx) + HeaderSize);
            s_live.TryAdd(newPtr + HeaderSize, idx);
            Interlocked.Increment(ref s_allocs);
            Interlocked.Increment(ref s_misses);
            return (void*)(newPtr + HeaderSize);
        }

        public static void Free(void* payload)
        {
            if (payload == null) return;
            IntPtr basePtr = (IntPtr)((byte*)payload - HeaderSize);
            Interlocked.Increment(ref s_frees);

            // 存活表：区分本分配器块与外来块，杜绝内部指针释放
            if (!s_live.TryRemove((IntPtr)payload, out int idx))
            {
                // 未登记指针不属于本分配器，不能猜测其 allocator 并释放。
                Interlocked.Increment(ref s_foreign);
                return;
            }

            if (idx < 0 || idx > MaxClassIndex)
            {
                Marshal.FreeHGlobal(basePtr);
                Interlocked.Increment(ref s_toOS);
                return;
            }

            var cls = SizeClassPool.GetOrCreate(_classes, idx);
            if (cls.Count < MaxPerClass)
            {
                cls.Push(basePtr);
            }
            else
            {
                Marshal.FreeHGlobal(basePtr);
                Interlocked.Increment(ref s_toOS);
            }
        }

        public struct Stats
        {
            public int Allocs;
            public int Frees;
            public int Hits;
            public int Misses;
            public int ToOS;
            public int Foreign;
        }

        public static Stats GetStats()
        {
            return new Stats
            {
                Allocs = Volatile.Read(ref s_allocs),
                Frees = Volatile.Read(ref s_frees),
                Hits = Volatile.Read(ref s_hits),
                Misses = Volatile.Read(ref s_misses),
                ToOS = Volatile.Read(ref s_toOS),
                Foreign = Volatile.Read(ref s_foreign),
            };
        }
    }
}
