using System;
using System.Collections.Concurrent;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// Allocator.Persistent 的 free-list 分配器（参考 Unity AllocatorManager / ContextPool 范式）。
    /// 线程安全（ConcurrentStack），可被 worker 线程 job 内分配/释放。
    /// <para>
    /// 存活表按 payload 指针登记“基址 + size class + 代次 + owner token”。裸 <see cref="Free"/> 只有指针、无法核对代次：
    /// 同一地址在释放后被同 class 重新分配时，旧指针的二次释放无法与当前拥有者区分。需要 ABA 防护的调用方
    /// 使用 <see cref="AllocTracked"/> / <see cref="FreeTracked"/>（按分配代次）或 <see cref="AllocOwned"/> / <see cref="FreeOwned"/>
    /// （按调用方 token）；不匹配时返回 false 且不释放当前拥有者。
    /// 未知指针不会被释放，只计入 <see cref="Stats.Foreign"/>。
    /// </para>
    /// <para>
    /// 池化同时受每类块数（<see cref="MaxPerClass"/>）与总字节预算（<see cref="PoolBudgetBytes"/>）约束；
    /// 每类块数由原子计数预留槽位，保证是硬上限。超出预算、超限或超大的块直接归还 OS。
    /// 可用 <see cref="TrimPooledMemory"/> 在场景卸载时回收池内常驻块。
    /// </para>
    /// </summary>
    public static unsafe class PersistentAllocator
    {
        // 与 TempAllocator 的池刻意分开：这里全局复用、用 s_live 判归属、不写块头，超过 MaxClassIndex 直通 OS；
        // TempAllocator 只池化 ≥64KB、靠块头记录 size class、存活登记按线程维护并在 Reset 时整批回收。
        // 合并要把「池化阈值 / 归属判定 / 块头 / 每类上限」四项都参数化，抽象成本高于这两份实现。
        private const int MaxClassIndex = 30;      // 2^30 = 1GB；超过直通 OS
        private const int MaxPerClass = 64;        // 每类保留块数上限
        public const long DefaultPoolBudgetBytes = 64L * 1024 * 1024; // 池内常驻字节预算（默认 64 MiB）

        private readonly struct LiveEntry
        {
            public readonly IntPtr Base;
            public readonly int Class;
            public readonly long Generation;
            public readonly ulong OwnerToken;
            public LiveEntry(IntPtr basePtr, int cls, long generation, ulong ownerToken = 0)
            { Base = basePtr; Class = cls; Generation = generation; OwnerToken = ownerToken; }
        }

        /// <summary>带代次的分配凭据。仅 <see cref="FreeTracked"/> 使用；代次在每次分配时递增。</summary>
        public readonly unsafe struct AllocationHandle
        {
            public readonly void* Pointer;
            public readonly long Generation;
            internal AllocationHandle(void* pointer, long generation) { Pointer = pointer; Generation = generation; }
            public bool IsCreated => Pointer != null;
        }

        private static readonly ConcurrentStack<IntPtr>[] _classes = new ConcurrentStack<IntPtr>[MaxClassIndex + 1];
        // 每类已预留的池槽位（池内块 + 正待 Push 的块）；先 Increment 预留、失败回退，使 MaxPerClass 成为硬上限。
        private static readonly int[] s_classCounts = new int[MaxClassIndex + 1];
        private static readonly ConcurrentDictionary<IntPtr, LiveEntry> s_live = new();
        private static long s_nextGeneration;
        private static long s_pooledBytes;
        private static long s_poolBudgetBytes = DefaultPoolBudgetBytes;

        // 统计（Interlocked）
        private static int s_allocs;
        private static int s_frees;
        private static int s_hits;
        private static int s_misses;
        private static int s_toOS;
        private static int s_foreign;
        private static int s_stale;

        public static long PooledBytes => Volatile.Read(ref s_pooledBytes);

        /// <summary>池内常驻字节预算。超出时 <see cref="Free"/> 直接把块归还 OS；调低预算不会立即驱逐已缓存块，需再调 <see cref="TrimPooledMemory"/>。</summary>
        public static long PoolBudgetBytes
        {
            get => Volatile.Read(ref s_poolBudgetBytes);
            set => Volatile.Write(ref s_poolBudgetBytes, Math.Max(0, value));
        }

        /// <summary>分配未追踪代次的裸指针（公开低层 API）。需要二次释放防护请用 <see cref="AllocTracked"/> 或 <see cref="AllocOwned"/>。</summary>
        public static void* Alloc(int size) => AllocCore(size, IntPtr.Size, out _, 0);

        internal static void* Alloc(int size, int alignment) => AllocCore(size, alignment, out _, 0);

        /// <summary>分配并返回带代次的凭据；释放时必须交回同一个凭据（<see cref="FreeTracked"/>）。</summary>
        public static AllocationHandle AllocTracked(int size)
        {
            void* payload = AllocCore(size, IntPtr.Size, out long generation, 0);
            return new AllocationHandle(payload, generation);
        }

        internal static AllocationHandle AllocTracked(int size, int alignment)
        {
            void* payload = AllocCore(size, alignment, out long generation, 0);
            return new AllocationHandle(payload, generation);
        }

        /// <summary>按调用方 owner token 分配；释放必须通过 <see cref="FreeOwned"/> 交回同一 token。</summary>
        public static void* AllocOwned(int size, ulong ownerToken)
            => AllocCore(size, IntPtr.Size, out _, ownerToken);

        internal static void* AllocOwned(int size, int alignment, ulong ownerToken)
            => AllocCore(size, alignment, out _, ownerToken);

        private static void* AllocCore(int size, int alignment, out long generation, ulong ownerToken)
        {
            // 0 字节（空容器）仍给 1 字节以便返回非空指针；负数是调用方的尺寸计算溢出，必须立刻失败。
            if (size < 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Allocation size must not be negative.");
            if (size == 0) size = 1;

            alignment = Math.Max(alignment, UnsafeUtility.MinimumBufferAlignment);
            long bytes = (long)size + alignment - UnsafeUtility.MinimumBufferAlignment;
            int idx = bytes <= (1 << MaxClassIndex) ? SizeClassPool.Index((int)bytes) : -1;
            IntPtr basePtr;
            if (idx < 0)
            {
                // 超大块直通 OS
                basePtr = UnsafeUtility.AllocateBufferBacking(bytes);
                Interlocked.Increment(ref s_misses);
            }
            else if (_classes[idx] is { } pool && pool.TryPop(out basePtr))
            {
                Interlocked.Decrement(ref s_classCounts[idx]);
                Interlocked.Add(ref s_pooledBytes, -(1L << idx));
                Interlocked.Increment(ref s_hits);
            }
            else
            {
                basePtr = UnsafeUtility.AllocateBufferBacking(1 << idx);
                Interlocked.Increment(ref s_misses);
            }
            var payload = (IntPtr)UnsafeUtility.AlignAddress((nuint)basePtr, alignment);
            generation = Interlocked.Increment(ref s_nextGeneration);
            bool added;
            try
            {
                // 同一 payload 已在存活表中说明地址冲突：绝不能让它覆盖既有登记（否则形成共享/未登记块）。
                added = s_live.TryAdd(payload, new LiveEntry(basePtr, idx, generation, ownerToken));
            }
            catch
            {
                UnsafeUtility.FreeBufferBacking(basePtr);
                throw;
            }
            if (!added)
            {
                ReleaseUnusedBase(basePtr);
                throw new InvalidOperationException(
                    "PersistentAllocator: payload address is already live; refusing to alias an existing allocation.");
            }
            Interlocked.Increment(ref s_allocs);
            return (void*)payload;
        }

        /// <summary>释放裸指针。未知/已释放指针不释放只计数；同地址被重新分配后，陈旧指针无法识别（用 <see cref="FreeTracked"/>）。</summary>
        public static void Free(void* payload)
        {
            if (payload == null) return;
            Interlocked.Increment(ref s_frees);

            // 存活表：区分本分配器块与外来块，杜绝内部指针释放
            if (!s_live.TryRemove((IntPtr)payload, out var allocation))
            {
                // 未登记指针不属于本分配器，不能猜测其 allocator 并释放。
                Interlocked.Increment(ref s_foreign);
                return;
            }

            FreeAllocation(allocation);
        }

        /// <summary>
        /// 按凭据释放。payload 缺失/已释放计 Foreign 并返回 false；payload 仍存活但代次不匹配（陈旧凭据）
        /// 计 Stale 并返回 false，绝不释放当前拥有者。
        /// </summary>
        public static bool FreeTracked(in AllocationHandle handle)
        {
            if (handle.Pointer == null) return true;
            Interlocked.Increment(ref s_frees);

            var key = (IntPtr)handle.Pointer;
            if (!s_live.TryGetValue(key, out var allocation))
            {
                Interlocked.Increment(ref s_foreign);
                return false;
            }
            if (allocation.Generation != handle.Generation)
            {
                Interlocked.Increment(ref s_stale);
                return false;
            }
            if (!s_live.TryRemove(key, out var removed))
            {
                Interlocked.Increment(ref s_foreign);
                return false;
            }
            if (removed.Generation != handle.Generation)
            {
                // 取走前被另一持有者释放并重新分配：恢复新登记，陈旧凭据不得释放它。
                s_live.TryAdd(key, removed);
                Interlocked.Increment(ref s_stale);
                return false;
            }
            FreeAllocation(removed);
            return true;
        }

        /// <summary>
        /// 按 owner token 释放：地址存活但 owner 不匹配（陈旧容器/复用后的旧 owner）计 Stale 并返回 false，
        /// 不释放当前拥有者；未知地址计 Foreign。token 由上层稳定身份派生（如安全句柄或分配序号）。
        /// </summary>
        public static bool FreeOwned(void* payload, ulong ownerToken)
        {
            if (payload == null) return true;
            Interlocked.Increment(ref s_frees);
            var key = (IntPtr)payload;
            if (!s_live.TryGetValue(key, out var allocation))
            {
                Interlocked.Increment(ref s_foreign);
                return false;
            }
            if (allocation.OwnerToken != ownerToken)
            {
                Interlocked.Increment(ref s_stale);
                return false;
            }
            if (!s_live.TryRemove(key, out var removed))
            {
                Interlocked.Increment(ref s_foreign);
                return false;
            }
            if (removed.OwnerToken != ownerToken)
            {
                s_live.TryAdd(key, removed);
                Interlocked.Increment(ref s_stale);
                return false;
            }
            FreeAllocation(removed);
            return true;
        }

        private static void FreeAllocation(in LiveEntry allocation)
        {
            if (allocation.Class < 0)
            {
                UnsafeUtility.FreeBufferBacking(allocation.Base);
                Interlocked.Increment(ref s_toOS);
                return;
            }

            var cls = SizeClassPool.GetOrCreate(_classes, allocation.Class);
            long blockBytes = 1L << allocation.Class;
            int reserved = Interlocked.Increment(ref s_classCounts[allocation.Class]);
            if (reserved > MaxPerClass)
            {
                Interlocked.Decrement(ref s_classCounts[allocation.Class]);
                UnsafeUtility.FreeBufferBacking(allocation.Base);
                Interlocked.Increment(ref s_toOS);
                return;
            }
            long budget = Volatile.Read(ref s_poolBudgetBytes);
            long projected = Interlocked.Add(ref s_pooledBytes, blockBytes);
            if (projected <= budget)
            {
                cls.Push(allocation.Base);
            }
            else
            {
                Interlocked.Add(ref s_pooledBytes, -blockBytes);
                Interlocked.Decrement(ref s_classCounts[allocation.Class]);
                UnsafeUtility.FreeBufferBacking(allocation.Base);
                Interlocked.Increment(ref s_toOS);
            }
        }

        private static void ReleaseUnusedBase(IntPtr basePtr)
        {
            // 冲突/失败路径：直接归还 OS，避免与池预算记账产生未配对增减。
            UnsafeUtility.FreeBufferBacking(basePtr);
            Interlocked.Increment(ref s_toOS);
        }

        /// <summary>释放所有 class 池中缓存的块并归还 OS，返回释放的字节数。并发 Alloc 不会拿到被回收的块。</summary>
        public static long TrimPooledMemory()
        {
            long freed = 0;
            for (int idx = 0; idx <= MaxClassIndex; idx++)
            {
                var pool = _classes[idx];
                if (pool == null) continue;
                long blockBytes = 1L << idx;
                while (pool.TryPop(out var basePtr))
                {
                    Interlocked.Decrement(ref s_classCounts[idx]);
                    Interlocked.Add(ref s_pooledBytes, -blockBytes);
                    UnsafeUtility.FreeBufferBacking(basePtr);
                    Interlocked.Increment(ref s_toOS);
                    freed += blockBytes;
                }
            }
            return freed;
        }

        public struct Stats
        {
            public int Allocs;
            public int Frees;
            public int Hits;
            public int Misses;
            public int ToOS;
            public int Foreign;
            public int Stale;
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
                Stale = Volatile.Read(ref s_stale),
            };
        }
    }
}
