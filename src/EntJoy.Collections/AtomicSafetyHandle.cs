using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 原子安全句柄。带 generation（代际）防 ABA：句柄释放后 index 复用，旧句柄的 version 不再匹配，
    /// 布局保持 8 字节（int index + int version），与 C++ NativeContainers.h 的 intptr_t 一致。
    /// isReadOnly 编码进 version 符号位（负 = 只读）。
    /// </summary>
    public struct AtomicSafetyHandle : IEquatable<AtomicSafetyHandle>
    {
        private readonly int _index;
        private readonly int _version;   // >0 可写；<0 只读（|version| 为代际）；0 = 无效句柄

        public bool IsReadOnly => _version < 0;
        public int Index => _index;
        public int Version => _version < 0 ? -_version : _version;

        internal AtomicSafetyHandle(int index, int version, bool isReadOnly)
        {
            _index = index;
            _version = isReadOnly ? -version : version;
        }

        public bool Equals(AtomicSafetyHandle other) => _index == other._index && _version == other._version;
        public override bool Equals(object obj) => obj is AtomicSafetyHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_index, _version);
        public static bool operator ==(AtomicSafetyHandle left, AtomicSafetyHandle right) => left.Equals(right);
        public static bool operator !=(AtomicSafetyHandle left, AtomicSafetyHandle right) => !left.Equals(right);
    }

    internal static class SafetyHandleManager
    {
        private const int MaxHandles = 1024 * 1024;
        private const int StateActive = 1;
        private const int StateReleased = 2;

        // 每个槽位的状态（空闲/活跃/已释放）与最后发放的 version（单调递增，不复用，防 ABA）
        private static int[] _state = new int[MaxHandles];
        private static int[] _version = new int[MaxHandles];
        private static ConcurrentQueue<int> _freeIndices = new ConcurrentQueue<int>();
        private static int _nextIndex = 0;

        // 并行读写冲突检测：槽位当前持写的 job 执行上下文（ctx，JobIdentity.CurrentContext）。
        // 0 = 无 job 写者。仅对「每容器独立句柄」的容器生效；共享句柄（如 ECS chunk view）单独豁免。
        private static nint[] _writerCtx = new nint[MaxHandles];
        // 并行读持有检测：槽位被多少「不同 job」同时读（0 = 无 job 读者）。
        // 多 job 可并行读同一容器（读-读不冲突），主线程访问时只要有一个 job 在读即拦截。
        private static int[] _readerCount = new int[MaxHandles];
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
        private static int[] _writeTxExempt = new int[MaxHandles];   // 1 = 豁免并行读写持有跟踪（共享/框架内部句柄）

        /// <summary>
        /// 读登记标记：high 32 = epoch，low 32 = ctx。
        ///
        /// 作用：job 内同一容器只走一次慢路径（读集合登记），之后每次访问只多"一次 long 读 + 比较"；
        /// 没有它，每次索引访问都要进登记路径（查表 + 加锁）。
        ///
        /// 正确性：epoch 在 <see cref="ReleaseReadsForContext"/> 递增 ⇒ 任何 job 结束都会让全部标记失效
        /// （ctx 值来自上下文池会被复用，若不失效，新 job 会误判"已登记"而不计数 → 主线程保护失效）。
        /// 失效只会让另一线程正在跑的 job 多做一次幂等登记，不影响语义。
        /// </summary>
        private static long[] _readMark = new long[MaxHandles];
        private static int _readMarkEpoch;

        // job 上下文的声明表：ctx → 写过的容器 index + 读过的容器 index（多个 job 可并发读同一容器，
        // 单槽位的「归属 ctx」无法表达多读者）。槽位在 job 完整结束处回收复用，登记用「定长缓冲 + 计数」：
        // 全部存储在这里一次性分配，job 执行线程上的登记路径不分配。
        private const int NoSlot = -1;      // 空桶 / 空闲链尾
        private const int MaxCtxSlots = 256;    // 同时存活的 job 上下文上限
        private const int MaxCtxDecls = 64;     // 单个 job 上下文登记过的容器上限

        private static readonly object _ctxGate = new();
        private static readonly nint[] _ctxSlotCtx = new nint[MaxCtxSlots];    // 0 = 空槽（ctx 永不为 0）
        private static readonly int[] _ctxSlotNext = new int[MaxCtxSlots];     // 同桶链的下一个槽号
        private static readonly int[] _ctxWriteCount = new int[MaxCtxSlots];
        private static readonly int[] _ctxReadCount = new int[MaxCtxSlots];
        private static readonly int[] _ctxWrites = new int[MaxCtxSlots * MaxCtxDecls];
        private static readonly int[] _ctxReads = new int[MaxCtxSlots * MaxCtxDecls];
        private static readonly int[] _ctxBuckets = CreateEmptyBuckets(MaxCtxSlots);
        private static int _ctxSlotWatermark;                  // 已分配过的槽数（含回收在空闲链上的）
        private static int _ctxFreeHead = NoSlot;
        private static int _ctxLiveCount;

        // 桶数固定为槽数：桶数 ≥ 活跃槽数时链长有界，不需要再扩容重建。
        private static int[] CreateEmptyBuckets(int size)
        {
            int[] buckets = new int[size];
            for (int i = 0; i < size; i++) buckets[i] = NoSlot;
            return buckets;
        }

        // Knuth 乘法散列。ctx 由上下文池按 16 字节对齐发出，低 4 位恒为 0，先右移再乘。
        private static uint CtxHash(nint ctx) => (uint)((ulong)ctx >> 4) * 2654435761u;

        // 查找 ctx 的声明槽；NoSlot = 未登记。调用方必须持有 _ctxGate。
        private static int FindCtxSlot(nint ctx)
        {
            uint bucket = CtxHash(ctx) & (uint)(_ctxBuckets.Length - 1);
            for (int slot = _ctxBuckets[bucket]; slot != NoSlot; slot = _ctxSlotNext[slot])
                if (_ctxSlotCtx[slot] == ctx)
                    return slot;
            return NoSlot;
        }

        // 取 ctx 的声明槽，没有就占用一个回收槽（否则启用新槽）。调用方必须持有 _ctxGate。
        private static int AcquireCtxSlot(nint ctx)
        {
            int slot = FindCtxSlot(ctx);
            if (slot != NoSlot) return slot;

            if (_ctxFreeHead != NoSlot)
            {
                slot = _ctxFreeHead;
                _ctxFreeHead = _ctxSlotNext[slot];
            }
            else
            {
                // 存储是定长的：用尽即显式失败，不在 job 执行线程上扩容分配。
                if (_ctxSlotWatermark == MaxCtxSlots)
                    throw new InvalidOperationException("Out of parallel job declaration slots.");
                slot = _ctxSlotWatermark++;
            }
            _ctxSlotCtx[slot] = ctx;
            _ctxWriteCount[slot] = 0;
            _ctxReadCount[slot] = 0;
            uint bucket = CtxHash(ctx) & (uint)(_ctxBuckets.Length - 1);
            _ctxSlotNext[slot] = _ctxBuckets[bucket];
            _ctxBuckets[bucket] = slot;
            _ctxLiveCount++;
            return slot;
        }

        // 登记槽 slot 写过容器 index（幂等）。调用方必须持有 _ctxGate。
        private static void DeclareWrite(int slot, int index)
        {
            int count = _ctxWriteCount[slot];
            int baseIndex = slot * MaxCtxDecls;
            for (int i = 0; i < count; i++)
                if (_ctxWrites[baseIndex + i] == index) return;
            if (count == MaxCtxDecls)
                throw new InvalidOperationException("A parallel job touched too many NativeContainers.");
            _ctxWrites[baseIndex + count] = index;
            _ctxWriteCount[slot] = count + 1;
        }

        // 登记槽 slot 读过容器 index；返回是否首次登记。调用方必须持有 _ctxGate。
        private static bool DeclareRead(int slot, int index)
        {
            int count = _ctxReadCount[slot];
            int baseIndex = slot * MaxCtxDecls;
            for (int i = 0; i < count; i++)
                if (_ctxReads[baseIndex + i] == index) return false;
            if (count == MaxCtxDecls)
                throw new InvalidOperationException("A parallel job touched too many NativeContainers.");
            _ctxReads[baseIndex + count] = index;
            _ctxReadCount[slot] = count + 1;
            return true;
        }

        // 归还槽位：内容清空、链上摘除、挂回空闲链。调用方必须持有 _ctxGate。
        private static void RecycleCtxSlot(int slot)
        {
            uint bucket = CtxHash(_ctxSlotCtx[slot]) & (uint)(_ctxBuckets.Length - 1);
            int prev = NoSlot;
            for (int cur = _ctxBuckets[bucket]; cur != NoSlot; prev = cur, cur = _ctxSlotNext[cur])
            {
                if (cur != slot) continue;
                if (prev == NoSlot) _ctxBuckets[bucket] = _ctxSlotNext[cur];
                else _ctxSlotNext[prev] = _ctxSlotNext[cur];
                break;
            }
            _ctxWriteCount[slot] = 0;
            _ctxReadCount[slot] = 0;
            _ctxSlotCtx[slot] = 0;
            _ctxSlotNext[slot] = _ctxFreeHead;
            _ctxFreeHead = slot;
            _ctxLiveCount--;
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static AtomicSafetyHandle Allocate()
        {
            int index;
            int version;
            if (_freeIndices.TryDequeue(out index))
            {
                // 复用 index：version 递增（旧句柄 version 失效，防 ABA）
                version = Interlocked.Increment(ref _version[index]);
                Interlocked.Exchange(ref _state[index], StateActive);
                // 槽位复用时清空上一任的持有登记：残留的读写计数会让新容器的第一次
                // Dispose 被误判为"仍被活动 job 持有"（间歇复现，取决于复用了哪个槽位）。
                Volatile.Write(ref _writerCtx[index], 0);
                Volatile.Write(ref _readerCount[index], 0);
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                Volatile.Write(ref _writeTxExempt[index], 0);
#endif
            }
            else
            {
                index = Interlocked.Increment(ref _nextIndex) - 1;
                if (index >= MaxHandles)
                    throw new InvalidOperationException("Out of safety handles");
                version = Interlocked.Increment(ref _version[index]); // 0 → 1
                Interlocked.Exchange(ref _state[index], StateActive);
            }
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            // 索引复用必须把"豁免并行写跟踪"标志清掉：该标志只属于上一个持有者（如 ECS chunk view）。
            // 不清的话，回收后的索引被新容器拿到时会静默继承豁免，安全网无声失效。
            Volatile.Write(ref _writeTxExempt[index], 0);
#endif
            return new AtomicSafetyHandle(index, version, isReadOnly: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void Release(ref AtomicSafetyHandle handle)
        {
            int index = handle.Index;
            if (index < 0 || index >= MaxHandles)
                throw new InvalidOperationException("Invalid handle index.");

            // 陈旧句柄（容器已被释放、index 又被新容器复用）：版本不匹配就什么都不做，
            // 否则会清掉新容器正在使用的写/读声明，并把它活着的块判为已释放。
            if (Volatile.Read(ref _version[index]) != handle.Version)
                return;

            int old = Interlocked.Exchange(ref _state[index], StateReleased);
            if (old == StateReleased)
                return;

            Volatile.Write(ref _writerCtx[index], 0);   // 句柄释放：清写者声明，防 index 复用残留
            Volatile.Write(ref _readerCount[index], 0); // 清读者计数
            _freeIndices.Enqueue(index);
            // 设置为无效索引(-1)，避免 default 被回收后 use-after-free
            handle = new AtomicSafetyHandle(-1, 1, isReadOnly: false);
        }

        /// <summary>
        /// 强制标记指定索引的句柄为已释放（TempAllocator 紧急清理用），保留 Index（不置 -1），使旧句柄访问时
        /// 报"已释放"而不是误用新容器。索引必须归还空闲队列，否则每帧 Temp 分配都永久消耗一个 index
        /// （上限 1,048,576，耗尽后所有容器创建抛 "Out of safety handles"）；复用时 Allocate 必递增 version，
        /// 旧句柄因 version 不匹配仍抛 ObjectDisposedException。幂等：只有 Active→Released 这一次转换入队。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void MarkReleased(int index)
        {
            if (index < 0 || index >= MaxHandles)
                return;
            int old = Interlocked.Exchange(ref _state[index], StateReleased);
            if (old == StateReleased) return;   // 已释放：不重复入队
            Volatile.Write(ref _writerCtx[index], 0);
            Volatile.Write(ref _readerCount[index], 0);
            _freeIndices.Enqueue(index);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void CheckReadAndThrow(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            int index = handle.Index;
            if (index < 0 || index >= MaxHandles)
                throw new InvalidOperationException("Invalid handle index.");
            // 双条件：状态须活跃 且 version 须匹配（防 index 复用后的 ABA）
            if (Volatile.Read(ref _state[index]) != StateActive ||
                Volatile.Read(ref _version[index]) != handle.Version)
            {
                // 区分"从未创建/binding 前访问"与"已释放"：默认句柄是 (Index=0, Version=0)
                // （Allocate 会把 version 置为 ≥1），报错信息不同能省一次排查
                // —— 对未绑定的 default NativeArray 写索引会落到 "has been disposed"，
                //    而真实原因是"还没创建/还没绑定"。
                if (index == 0 && handle.Version == 0)
                    throw new InvalidOperationException(
                        "NativeArray 未创建（default 句柄）：请先分配或用 CreateView 绑定后再访问。");
                throw new ObjectDisposedException("NativeContainer has been disposed.");
            }

            nint ctx = JobIdentity.CurrentContext;
            if (_writeTxExempt[index] != 0)
                return;   // 共享/框架内部句柄：豁免并行读写持有跟踪（job 与主线程访问均放行）
            if (ctx != 0)
            {
                // job 内读：先查"本 epoch 内本 ctx 是否已登记过该容器"（一次 long 读 + 比较）
                long mark = ((long)Volatile.Read(ref _readMarkEpoch) << 32) | (uint)(int)ctx;
                if (Volatile.Read(ref _readMark[index]) == mark) return;
                // 登记本 job 为读者（幂等，job 结束 ReleaseReadsForContext 释放）
                RegisterRead(index, handle.Version);
                Volatile.Write(ref _readMark[index], mark);
                return;
            }
            // 主线程读：任何 job 在写或读该容器 → 拦截
            if (Volatile.Read(ref _writerCtx[index]) != 0)
                throw new InvalidOperationException(
                    "NativeContainer is being written by an active job; Complete() before accessing it from the main thread.");
            if (Volatile.Read(ref _readerCount[index]) != 0)
                throw new InvalidOperationException(
                    "NativeContainer is being read by an active job; Complete() before accessing it from the main thread.");
#endif
        }

        /// <summary>
        /// 释放前把关：容器仍被某个活动 Job 持有时拒绝释放。`Release` 会把句柄索引放回空闲队列，而
        /// `PersistentAllocator` 会把刚释放的块交给下一个同尺寸请求 ⇒ Job 未完成时 `Dispose()`，Job 的后续写入
        /// 落到新容器内存上（裸指针路径不受索引器检查保护）。契约要求先 `Complete()` 再释放。豁免句柄
        /// （`_writeTxExempt`，如 chunk view / CreateView）永不登记持有者，故不受影响。
        /// </summary>
        /// <summary>
        /// 该句柄是否仍指向当前活着的那个容器（状态 Active 且 version 与句柄一致）。`TempAllocator.Reset()`
        /// 会把帧末未手动释放的 Temp 容器 `MarkReleased`，调用方此后对陈旧容器 `Dispose()` 时 `IsLive`
        /// 为 false，据此把释放降级为幂等空操作。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool IsLive(AtomicSafetyHandle handle)
        {
            int index = handle.Index;
            if (index < 0 || index >= MaxHandles) return false;
            return Volatile.Read(ref _state[index]) == StateActive
                && Volatile.Read(ref _version[index]) == handle.Version;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void CheckDeallocateAndThrow(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            int index = handle.Index;
            if (index < 0 || index >= MaxHandles) return;   // 已释放/未绑定：无需把关（Release 会处理）
            // 陈旧句柄（已释放的副本）：index 上的写/读声明属于复用该槽位的新容器，
            // 拿它们判"被活动 job 持有"会误报，也会挡住真正该跳过的释放。
            if (Volatile.Read(ref _state[index]) != StateActive ||
                Volatile.Read(ref _version[index]) != handle.Version)
                return;
            if (Volatile.Read(ref _writerCtx[index]) != 0)
                throw new InvalidOperationException(
                    "NativeContainer is being written by an active job; Complete() before disposing it.");
            int readers = Volatile.Read(ref _readerCount[index]);
            if (readers != 0)
            {
                // 诊断：区分"真有 job 在读"与"计数残留"。残留 = 没有任何 ctx 的读集合还持有该 index，
                // 却仍有非零计数（注册/释放不配对）。残留必须清掉，否则容器永久无法释放。
                bool heldByLiveCtx = false;
                int liveSlots;
                lock (_ctxGate)
                {
                    liveSlots = _ctxLiveCount;
                    for (int slot = 0; slot < _ctxSlotWatermark && !heldByLiveCtx; slot++)
                    {
                        if (_ctxSlotCtx[slot] == 0) continue;
                        int count = _ctxReadCount[slot];
                        int baseIndex = slot * MaxCtxDecls;
                        for (int i = 0; i < count; i++)
                            if (_ctxReads[baseIndex + i] == index) { heldByLiveCtx = true; break; }
                    }
                }
                if (!heldByLiveCtx)
                {
                    Interlocked.Exchange(ref _readerCount[index], 0);
                    return;
                }
                throw new InvalidOperationException(
                    $"NativeContainer is being read by an active job; Complete() before disposing it. (readers={readers}, liveCtxSets={liveSlots})");
            }
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void CheckReadAndAllowInvalid(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            int index = handle.Index;
            if (index < 0) return; // 已释放的容器，允许不抛异常
            if (index >= MaxHandles)
                throw new InvalidOperationException("Invalid handle index.");
            if (Volatile.Read(ref _state[index]) != StateActive ||
                Volatile.Read(ref _version[index]) != handle.Version)
                throw new ObjectDisposedException("NativeContainer has been disposed.");
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void CheckWriteAndThrow(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (handle.IsReadOnly)
                throw new InvalidOperationException("Cannot write to a read-only NativeContainer.");
            CheckReadAndThrow(handle);
            TryAcquireWriteContext(handle.Index);
#endif
        }

        /// <summary>
        /// 并行写冲突检测：登记当前 job（JobIdentity.CurrentContext）为容器写者。
        /// 同一 job 的并行 tile（同 ctx）多次写放行；不同 job 交叉写同一容器冲突。
        /// 主线程（ctx=0）/共享句柄走旁路。若当前线程不在任何 job 内（ctx=0）且容器已被他处 job 持写 → 冲突。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void TryAcquireWriteContext(int index)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (_writeTxExempt[index] != 0) return;
            nint ctx = JobIdentity.CurrentContext;
            if (ctx == 0)
            {
                // 主线程（非 job）写：若容器正被某 job 持写则冲突（保护 job 写区不被主线程破坏）
                if (Volatile.Read(ref _writerCtx[index]) != 0)
                    throw new InvalidOperationException(
                        "NativeContainer is being written by an active job; Complete() before writing from the main thread.");
                if (Volatile.Read(ref _readerCount[index]) != 0)
                    throw new InvalidOperationException(
                        "NativeContainer is being read by an active job; Complete() before writing from the main thread.");
                return;
            }
            // 抢占式声明：CAS 保证"读到空闲"与"写入自己"是同一个原子步，
            // 否则两个并行 job 都能读到 0 并各自认为自己拿到了写权（检测失效）。
            nint existing = Interlocked.CompareExchange(ref _writerCtx[index], ctx, 0);
            if (existing == 0)
            {
                // 登记本 job 写过的容器，job 结束时一次性释放。槽位在 job 完整结束时才回收，
                // 期间只有本 ctx 的 tile 会往同一槽的定长缓冲里追加，故摘除/复用不会丢声明。
                // 发布先于登记：登记失败必须撤销发布，否则释放侧只扫登记表 ⇒ 声明永久残留。
                try
                {
                    lock (_ctxGate)
                    {
                        DeclareWrite(AcquireCtxSlot(ctx), index);
                    }
                }
                catch
                {
                    Interlocked.CompareExchange(ref _writerCtx[index], 0, ctx);
                    throw;
                }
            }
            else if (existing != ctx)
            {
                throw new InvalidOperationException(
                    $"NativeContainer already being written by another parallel job (ctx={ctx} vs {existing}); schedule it after that job with a dependency, or use separate containers.");
            }
#endif
        }

        /// <summary>
        /// 释放某 job 执行上下文声明的全部写者。Native 侧在 job 完成回调（所有 tile 之后）调用一次；
        /// Managed 侧目前在 tile 结束时调用（同一 ctx 会被多次调用）。
        /// 只清内容不回收槽位：槽位由随后的 <see cref="ReleaseReadsForContext"/> 回收（两者是同一个 job 的完整结束点）。
        /// </summary>
        public static void ReleaseWritesForContext(nint ctx)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (ctx == 0) return;
            lock (_ctxGate)
            {
                int slot = FindCtxSlot(ctx);
                if (slot == NoSlot) return;
                int count = _ctxWriteCount[slot];
                int baseIndex = slot * MaxCtxDecls;
                for (int i = 0; i < count; i++) Volatile.Write(ref _writerCtx[_ctxWrites[baseIndex + i]], 0);
                _ctxWriteCount[slot] = 0;
            }
#endif
        }

        /// <summary>
        /// 并行读持有标记：登记当前 job（JobIdentity.CurrentContext）为容器读者。
        /// 仅当该 (ctx, 容器) 首次读时才把读者计数 +1（幂等，同一 job 对同一容器至多 +1，
        /// 否则 +1 会落在已丢弃的声明槽上而永不配对（读者计数泄漏 → 容器被永久误锁、主线程被永久误拦）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void RegisterRead(int index, int version)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            nint ctx = JobIdentity.CurrentContext;
            if (_writeTxExempt[index] != 0) return;
            if (ctx == 0) return;
            lock (_ctxGate)
            {
                // 幂等：epoch 失效后同一 job 会再次走到这里，只有本槽首次登记才计数，保证与释放侧配平。
                if (DeclareRead(AcquireCtxSlot(ctx), index))
                {
                    Interlocked.Increment(ref _readerCount[index]);
                }
            }
#endif
        }

        /// <summary>
        /// 释放某 job 执行上下文声明的全部读者（job 完整结束回调调用）。
        /// 幂等：仅第一次调用对该 ctx 生效。读者计数递减做下限钳制（>=0），
        /// 防止并发释放对已归零计数误减成负而污染后续判定。
        /// </summary>
        public static void ReleaseReadsForContext(nint ctx)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (ctx == 0) return;
            // 令全部 _readMark 失效（ctx 会被复用；不失效会让后续 job 误判"已登记"而不计数，削弱主线程保护）。
            // 必须用原子自增：读-改-写会让并发结束的 job 写回过时 epoch，使旧标记重新有效。
            Interlocked.Increment(ref _readMarkEpoch);
            lock (_ctxGate)
            {
                int slot = FindCtxSlot(ctx);
                if (slot == NoSlot) return;
                int count = _ctxReadCount[slot];
                int baseIndex = slot * MaxCtxDecls;
                for (int i = 0; i < count; i++)
                {
                    int index = _ctxReads[baseIndex + i];
                    int c;
                    while ((c = Volatile.Read(ref _readerCount[index])) > 0)
                    {
                        if (Interlocked.CompareExchange(ref _readerCount[index], c - 1, c) == c)
                            break;
                    }
                }
                RecycleCtxSlot(slot);   // 槽位回收复用：ctx 地址会变，不回收就是每 job 分配
            }
#endif
        }

        /// <summary>
        /// 标记某句柄豁免并行写冲突检测（框架内部/多容器共享句柄，如 ECS chunk view）。
        /// </summary>
        public static void ExemptWriteTracking(int index)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            if (index >= 0 && index < MaxHandles)
                Volatile.Write(ref _writeTxExempt[index], 1);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static void CheckExistsAndThrow(AtomicSafetyHandle handle)
        {
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
            CheckReadAndThrow(handle);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public static AtomicSafetyHandle ToReadOnly(AtomicSafetyHandle handle)
        {
            CheckExistsAndThrow(handle);
            return new AtomicSafetyHandle(handle.Index, handle.Version, isReadOnly: true);
        }
    }
}
