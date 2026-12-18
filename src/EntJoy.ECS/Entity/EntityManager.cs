using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using EntJoy.Collections;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager : IDisposable
    {
        private StringTable _strings = new();
        public StringTable Strings
        {
            get
            {
                CheckDisposed();
                return _strings;
            }
        }

        private Dictionary<int, Archetype> archetypeMap; // 原型映射表（集合哈希 -> 原型；哈希碰撞时线性兜底）
        private Archetype[] allArchetypes;  // 所有原型数组

        private int archetypeCount;
        private int archetypeSetVersion;
        public int ArchetypeCount
        {
            get { return archetypeCount; }
            set
            {
                if (archetypeCount != value) archetypeSetVersion++;
                archetypeCount = value;
            }
        }

        /// <summary>
        /// Archetype 集合身份版本：新建、清空、恢复时递增。查询的增量刷新必须用它判「匹配集合能否复用」，
        /// 不能只比数量：数量相同而身份不同（Restore 后重建、或一增一删抵消）时会复用已释放的原型。
        /// </summary>
        internal int ArchetypeSetVersion => archetypeSetVersion;
        public ref readonly Archetype[] Archetypes => ref allArchetypes;

        /// <summary>实体回收队列（对象池）</summary>
        /// <summary>
        /// 实体 Id 回收栈（非托管 LIFO，最近销毁的 Id 优先复用），创建与销毁路径零托管分配。
        /// </summary>
        private unsafe Entity* _recycleStack;
        private int _recycleCount;
        private int _recycleCapacity;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void PushRecycled(Entity entity)
        {
            // 满容才走扩容：把分配/搬运隔离到不进内联的慢路径，热路径只剩比较加一次写。
            if (_recycleCount == _recycleCapacity) GrowRecycleStack(checked(_recycleCount + 1));
            _recycleStack[_recycleCount++] = entity;
        }

        private void ClearRecycled() => _recycleCount = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private unsafe void GrowRecycleStack(int needed)
        {
            // 容量够就直接返回：预留路径（关系删除前一次性预留）不改动已分配块。
            if (needed <= _recycleCapacity) return;
            long maxCapacity = Math.Min(int.MaxValue, nint.MaxValue / sizeof(Entity));
            if (needed > maxCapacity) throw new OverflowException("Entity recycle stack exceeds addressable capacity.");
            int newCapacity = (int)Math.Min(maxCapacity, Math.Max(needed, (long)_recycleCapacity * 2));
            long byteCapacity = (long)newCapacity * sizeof(Entity);
            var next = (Entity*)Marshal.AllocHGlobal((nint)byteCapacity);
            if (_recycleStack != null)
            {
                Buffer.MemoryCopy(_recycleStack, next, byteCapacity, (long)_recycleCount * sizeof(Entity));
                Marshal.FreeHGlobal((nint)_recycleStack);
            }
            _recycleStack = next;
            _recycleCapacity = newCapacity;
        }

        private EntityLocationTable _entityLocations = new();

        /// <summary>下一个 Archetype 编号（<see cref="Archetype.ArchetypeId"/> 的分配源）。</summary>
        private int _nextArchetypeId;

        /// <summary>
        /// 已发放实体 Id 的上界（不含上界本身）。存活数请看 <see cref="LiveEntityCount"/>。
        /// </summary>
        public int EntityCount => _idCursor.Limit;

        /// <summary>当前存活实体数：按各 Archetype 的实际计数求和（Destroy 后会下降）。</summary>
        internal int LiveEntityCount
        {
            get
            {
                int total = 0;
                for (int i = 0; i < archetypeCount; i++)
                {
                    var a = allArchetypes[i];
                    if (a != null) total += a.EntityCount;
                }
                return total;
            }
        }
        private int structuralVersion;
        public int StructuralVersion => structuralVersion;
        internal ChunkJobScheduler.WorldScheduleCaches? ScheduleCaches;
        private readonly QueryBorrowVersion _structuralQueryVersion = new();
        private readonly QueryBorrowVersion _relationshipQueryVersion = new();

        internal QueryBorrowVersion GetQueryBorrowVersion(bool relationships)
        {
            CheckDisposed();
            return relationships ? _relationshipQueryVersion : _structuralQueryVersion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InvalidateStructuralQueries()
        {
            structuralVersion++;
            _structuralQueryVersion.Invalidate();
            // 没有任何关系数据时关系查询结果不受影响，省掉一次令牌失效。
            if (!_relationIndex.IsEmpty) _relationshipQueryVersion.Invalidate();
        }

        private void InvalidateRelationshipQueries(int changes = 1)
        {
            if (changes == 0) return;
            _relationshipVersion += changes;
            _relationshipQueryVersion.Invalidate();
        }

        private bool _disposed;
        private readonly object _activeJobLock = new();
        private sealed class TrackedJob
        {
            internal readonly JobHandle Source;
            internal readonly JobHandle Handle;

            internal TrackedJob(JobHandle source, JobHandle handle)
            {
                Source = source;
                Handle = handle;
            }
        }

        private readonly List<TrackedJob> _activeJobs = new();
        // archetype 归属未知的 Job（无法证明它不触碰目标 archetype）， 结构性变更必须保守等待。
        // 现实来源：native entity-batch（IJobEntity/IJobChunk 的 raw 路径）注册时不带 archetypes。
        private readonly List<TrackedJob> _unscopedJobs = new();
        private readonly Dictionary<int, List<TrackedJob>> _archetypeJobs = new(); // Per-Archetype Job Tracking
        private readonly Dictionary<TrackedJob, ComponentType[]> _jobWrittenComponents = new(); // Job → written components
        private readonly Dictionary<JobHandle, TrackedJob> _trackedJobsBySource = new();
        private readonly object _structuralLock = new();  // 结构变更互斥（Monitor 可重入，回调内嵌套也安全）
        private readonly object _structuralOperationLock = new();
        // 单线程 World 跳过结构锁：调用方声明不跨线程使用，Observer 重入由调用栈保证。
        private readonly bool _threadSafe;
        private int _activeQueryIterations;
        private int _structuralMutationPending;
        private int _structuralMutationOwnerThreadId;
        private QueryIterationSlot[] _queryIterationSlots = Array.Empty<QueryIterationSlot>();

        // 显式延迟作用域：非 null 时结构变更写入该队列，由作用域结束统一回放。
        private volatile DeferredCommandBuffer _deferring;
        private volatile int _deferringOwnerThreadId;
        private int _deferDepth;

        internal void EnterDeferred(DeferredCommandBuffer buffer)
        {
            lock (_structuralOperationLock)
            {
                int owner = Environment.CurrentManagedThreadId;
                if (_deferDepth > 0)
                {
                    if (_deferringOwnerThreadId != owner)
                        throw new InvalidOperationException("Deferred scopes must be entered and exited on the same thread.");
                    if (!ReferenceEquals(_deferring, buffer))
                        throw new InvalidOperationException("A deferred scope is already active with a different command buffer.");
                }
                else
                {
                    _deferringOwnerThreadId = owner;
                    _deferring = buffer;
                }
                _deferDepth++;
            }
        }

        internal bool ExitDeferred()
        {
            lock (_structuralOperationLock)
            {
                if (_deferDepth == 0) return false;
                if (_deferringOwnerThreadId != Environment.CurrentManagedThreadId)
                    throw new InvalidOperationException("Deferred scopes must be entered and exited on the same thread.");
                if (--_deferDepth != 0) return false;
                _deferring = null;
                _deferringOwnerThreadId = 0;
                return true;
            }
        }

        private DeferredCommandBuffer? CurrentDeferredBuffer()
            => !NativeJobScheduler.IsExecutingJob
                && _deferringOwnerThreadId == Environment.CurrentManagedThreadId
                ? _deferring
                : null;

        [EditorBrowsable(EditorBrowsableState.Never)]
        public QueryIterationLease EnterQueryIteration()
            => EnterQueryIteration(scheduledJob: false);

        internal QueryIterationLease EnterScheduledQueryIteration()
            => EnterQueryIteration(scheduledJob: true);

        private QueryIterationLease EnterQueryIteration(bool scheduledJob)
        {
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            try
            {
                CheckDisposed();
                if (_structuralMutationPending > 0 &&
                    (scheduledJob || _structuralMutationOwnerThreadId != Environment.CurrentManagedThreadId))
                    throw new InvalidOperationException("Queries cannot begin while a structural mutation is being prepared.");
                var lease = RentQueryIterationLease();
                _activeQueryIterations++;
                return lease;
            }
            finally
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
            }
        }

        internal StructuralMutationScope BeginStructuralMutation() => BeginStructuralMutation(allowDeferred: false);

        private StructuralMutationScope BeginStructuralMutation(bool allowDeferred)
        {
            // 作业执行体内不得做结构变更。这一步必须先于结构锁：主线程可能正持锁等待该作业，
            // 作业再去抢同一把锁就会互等；在锁外判定才能把死锁变成可诊断的异常。
            EnsureNoJobExecuting();
            // 延迟作用域只排队有对应命令的操作；其余操作必须显式拒绝，
            // 否则"部分排队、部分立即执行"会让回放顺序与书写顺序相反。
            if (!allowDeferred && CurrentDeferredBuffer() != null)
                throw new InvalidOperationException(
                    "This structural change has no deferred command. Inside BeginDeferred only entity destroy and " +
                    "component add/remove are recorded; run this call outside the scope.");
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralOperationLock);
            try
            {
                if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
                try
                {
                    CheckDisposed();
                    if (_activeQueryIterations > 0)
                        throw new InvalidOperationException(
                            "Structural changes are not allowed while a query is being enumerated. Use BeginDeferred() to apply changes after iteration.");
                    if (_structuralMutationPending++ == 0)
                        _structuralMutationOwnerThreadId = Environment.CurrentManagedThreadId;
                }
                finally
                {
                    if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
                }
                return new StructuralMutationScope(this);
            }
            catch
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralOperationLock);
                throw;
            }
        }

        private void ExitStructuralMutation()
        {
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            try
            {
                if (--_structuralMutationPending == 0) _structuralMutationOwnerThreadId = 0;
            }
            finally
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralOperationLock);
            }
        }

        internal readonly struct StructuralMutationScope : IDisposable
        {
            private readonly EntityManager _owner;
            internal StructuralMutationScope(EntityManager owner) => _owner = owner;
            public void Dispose() => _owner?.ExitStructuralMutation();
        }

        private QueryIterationLease RentQueryIterationLease()
        {
            for (int i = 0; i < _queryIterationSlots.Length; i++)
            {
                var slot = _queryIterationSlots[i];
                long state = System.Threading.Volatile.Read(ref slot.State);
                if ((state & 1) != 0) continue;
                long activeState = state + 1;
                System.Threading.Volatile.Write(ref slot.State, activeState);
                return new QueryIterationLease(this, slot, activeState);
            }

            int firstAddedSlot = _queryIterationSlots.Length;
            int nextCapacity = firstAddedSlot == 0 ? 8 : firstAddedSlot * 2;
            var next = new QueryIterationSlot[nextCapacity];
            Array.Copy(_queryIterationSlots, next, firstAddedSlot);
            for (int i = firstAddedSlot; i < next.Length; i++) next[i] = new QueryIterationSlot();
            _queryIterationSlots = next;
            var added = next[firstAddedSlot];
            System.Threading.Volatile.Write(ref added.State, 1);
            return new QueryIterationLease(this, added, 1);
        }

        private void ExitQueryIteration(QueryIterationSlot slot, long activeState)
        {
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            try
            {
                if (System.Threading.Volatile.Read(ref slot.State) != activeState) return;
                System.Threading.Volatile.Write(ref slot.State, activeState + 1);
                _activeQueryIterations--;
            }
            finally
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
            }
        }

        internal void EnsureNoActiveQueryIterations()
        {
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            try
            {
                CheckDisposed();
                if (_activeQueryIterations > 0)
                    throw new InvalidOperationException("Deferred commands cannot be played back while a query is being enumerated.");
            }
            finally
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
            }
        }

        internal sealed class QueryIterationSlot
        {
            internal long State;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct QueryIterationLease : IDisposable
        {
            private readonly EntityManager _owner;
            private readonly QueryIterationSlot _slot;
            private readonly long _activeState;

            internal QueryIterationLease(EntityManager owner, QueryIterationSlot slot, long activeState)
            {
                _owner = owner;
                _slot = slot;
                _activeState = activeState;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Validate()
            {
                if (_slot != null && System.Threading.Volatile.Read(ref _slot.State) == _activeState) return;
                _owner?.CheckDisposed();
                throw new InvalidOperationException("The query iteration has ended.");
            }

            public void Dispose() => _owner?.ExitQueryIteration(_slot, _activeState);
        }


        private readonly struct StructuralScope : System.IDisposable
        {
            private readonly EntityManager _owner;
            public StructuralScope(EntityManager owner) { _owner = owner; }
            public void Dispose() { if (_owner != null) _owner.ExitStructural(); }
        }

        private StructuralScope EnterStructural()
        {
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            if (_activeQueryIterations > 0)
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
                throw new InvalidOperationException(
                    "Structural changes are not allowed while a query is being enumerated. Use BeginDeferred() to apply changes after iteration.");
            }
            return new StructuralScope(this);
        }

        private void ExitStructural()
        {
            if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
        }

        // 系统间依赖跟踪：组件类型 Id → 最后写入它的 Job（帧内跨系统传播，DOTS EntityDependencyManager 语义）。
        // 由 SystemRunner 在每个系统结束后按 [Write] 声明维护；CompleteActiveJobs（全量）后清空。
        private readonly Dictionary<int, TrackedJob> _lastWritePerComponent = new();
        // 每种组件的读作业在写系统入站时统一合并。读系统可以并行。
        private readonly Dictionary<int, List<TrackedJob>> _lastReadPerComponent = new();

        // 关系反向索引（target.Id → sources），Add/Remove/级联删除同步维护
        private RelationIndex _relationIndex = new();
        // 多实例关系（[RelationshipComponent(Multiple = true)]）正向存储（source → targets 列表）；反向复用 _relationIndex
        private RelationListStore _relationListStore = new();


        public EntityManager(bool threadSafe = true)
        {
            _threadSafe = threadSafe;
            _queryIterationSlots = new QueryIterationSlot[8];
            for (int i = 0; i < _queryIterationSlots.Length; i++) _queryIterationSlots[i] = new QueryIterationSlot();
            archetypeMap = new Dictionary<int, Archetype>(); // 初始化原型映射（哈希 -> 原型）
            allArchetypes = new Archetype[8];  // 初始原型数组
            _recycleStack = (Entity*)Marshal.AllocHGlobal(1024 * sizeof(Entity));
            _recycleCapacity = 1024;

        }

        /// <summary>
        /// 根据给定的 <see cref="ComponentType"/> 数组 <paramref name="types"/> 获取或创建对应的 <see cref="Archetype"/>
        /// </summary>
        private Archetype GetOrCreateArchetype(Span<ComponentType> types)  // 获取或创建原型方法
        {
            // 原型数量少时线性比对比"哈希 + 字典探测 + 集合比较"便宜，且不引入任何缓存状态。
            if (archetypeCount <= 8)
            {
                for (int i = 0; i < archetypeCount; i++)
                {
                    var existing = allArchetypes[i];
                    if (existing != null && Utils.SetEquals(existing.Types, types)) return existing;
                }
            }
            // 查找按集合语义：与顺序无关的哈希 + 无序比较；哈希命中且集合相同才算命中。
            var hash = Utils.CalculateUnorderedHash(types);
            if (archetypeMap.TryGetValue(hash, out var cached) && Utils.SetEquals(cached.Types, types))
                return cached;
            // 哈希未命中或碰撞：原型数量少，线性兜底比对完整集合。
            for (int i = 0; i < archetypeCount; i++)
            {
                var existing = allArchetypes[i];
                if (existing != null && Utils.SetEquals(existing.Types, types))
                {
                    archetypeMap.TryAdd(hash, existing);
                    return existing;
                }
            }
            // 不存在匹配的原型：此时才规范化顺序，建原型用。
            Span<ComponentType> canonical = types.Length <= 16
                ? stackalloc ComponentType[types.Length]
                : new ComponentType[types.Length];
            types.CopyTo(canonical);
            Utils.SortByInsert(canonical);
            for (int i = 1; i < canonical.Length; i++)
                if (canonical[i].Id == canonical[i - 1].Id)
                    throw new ArgumentException($"Duplicate component type Id {canonical[i].Id} in archetype key.", nameof(types));
            var archetype = new Archetype(canonical.ToArray()) { Owner = this };
            archetype.ArchetypeId = _nextArchetypeId++;
            if (!archetypeMap.ContainsKey(hash)) archetypeMap[hash] = archetype;
            //检查原型数组容量
            if (archetypeCount >= allArchetypes.Length)
            {
                Array.Resize(ref allArchetypes, allArchetypes.Length * 2);
            }
            // 不变量：只在下标 archetypeCount 追加，数组只在整体销毁时清空 ⇒ 不会出现空洞。
            allArchetypes[archetypeCount] = archetype;
            archetypeCount++;
            archetypeSetVersion++;   // 集合身份变化（见 ArchetypeSetVersion）
            return archetype;
        }
        /// <summary>
        /// 获取所有原型数组
        /// </summary>
        public Archetype[] GetAllArchetypes()
        {
            var result = new Archetype[archetypeCount];
            Array.Copy(allArchetypes, result, archetypeCount);
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            using var mutation = BeginStructuralMutation(allowDeferred: true);
            var jobFailure = DrainActiveJobs();
            if (_threadSafe) System.Threading.Monitor.Enter(_structuralLock);
            try
            {
                if (_activeQueryIterations > 0)
                    throw new InvalidOperationException("EntityManager cannot be disposed while a query is being enumerated.");
                DisposeCore();
            }
            catch (Exception error) when (jobFailure != null && _disposed)
            {
                throw new AggregateException(jobFailure.SourceException, error);
            }
            finally
            {
                if (_threadSafe) System.Threading.Monitor.Exit(_structuralLock);
            }
            jobFailure?.Throw();
        }

        private void DisposeCore()
        {
            if (_disposed) return;

            _disposed = true;
            _deferring = null;
            _deferringOwnerThreadId = 0;
            _deferDepth = 0;
            lock (QueryCacheLock) QueryCache.Clear();
            _structuralQueryVersion.Dispose();
            _relationshipQueryVersion.Dispose();

            var disposeErrors = DisposeArchetypes();
            archetypeMap.Clear();
            ClearRecycled();
            FreeRecycleStack();
            _lastChunkPerSharedValue.Clear();
            Array.Clear(_managedSharedValues, 0, _managedSharedValueCount);
            _managedSharedValueCount = 1;
            _managedLookup.Clear();
            _relationListStore.Clear();
            _relationIndex.Clear();
            ChunkJobScheduler.ClearRawChunkScheduleCaches(this);
            _observers?.Clear();
            _observerCount = 0;
            ClearJobTrackingNoLock();
            _entityLocations.Dispose();
            allArchetypes = Array.Empty<Archetype>();
            archetypeCount = 0;
            archetypeSetVersion++;
            _idCursor = default;
            _snapshotIdGaps = Array.Empty<EntityIdGap>();
            _priorEntityVersions = null;
            if (disposeErrors != null) throw new AggregateException("EntityManager disposal failed.", disposeErrors);
        }

        // 单个原型释放失败不中断整体清理：原生内存与定位表必须先全部归还，错误最后统一抛。
        private List<Exception> DisposeArchetypes()
        {
            List<Exception> errors = null;
            for (int i = 0; i < archetypeCount; i++)
            {
                try { allArchetypes[i]?.Dispose(); }
                catch (Exception ex) { (errors ??= new List<Exception>()).Add(ex); }
                allArchetypes[i] = null;
            }
            return errors;
        }

        private void FreeRecycleStack()
        {
            if (_recycleStack == null) return;
            System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)_recycleStack);
            _recycleStack = null;
            _recycleCapacity = 0;
            _recycleCount = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CheckDisposed()
        {
            if (_disposed)
                ThrowDisposed();
        }

        internal bool IsDisposed => _disposed;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(EntityManager));

        /// <summary>诊断/测试用：Job→写入组件 记账表条目数（守卫「不随调度次数无界增长」）。</summary>
        internal int JobWrittenComponentsCount
        {
            get { lock (_activeJobLock) return _jobWrittenComponents.Count; }
        }

        /// <summary>诊断/测试用：archetype 归属未知的在飞 Job 数（应随完成被清理）。</summary>
        internal int UnscopedJobCount
        {
            get { lock (_activeJobLock) return _unscopedJobs.Count; }
        }

        /// <summary>
        /// 创建新实体（基于组件类型）
        /// </summary>
        /// <summary>清除所有 archetype 所有 chunk 的变更标记（帧末调用）。</summary>
        public void ClearAllChangedBitMasks()
        {
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using (EnterStructural())
            {
                for (int i = 0; i < archetypeCount; i++)
                    allArchetypes[i]?.ClearAllChangedBitMasks();
            }
            // 位清零后进入新世代：之后的写入世代一定大于任何清位前的快照值。
            unchecked { _changeVersion++; }
        }

        /// <summary>当前变更世代；由 <see cref="ClearAllChangedBitMasks"/> 推进。</summary>
        public ulong ChangeVersion => _changeVersion;

        // 0 表示"从未变更"哨兵；从 1 起算，ClearAllChangedBitMasks 推进。
        private ulong _changeVersion = 1;

    }
}
