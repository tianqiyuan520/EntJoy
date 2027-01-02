using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.ECS
{
    internal sealed unsafe class QueryTraversalPlan
    {
        internal readonly EntityQuery Query;
        internal readonly EntityManager Manager;
        internal readonly QueryBuilder Filter;
        private readonly ComponentType[] _columns;
        private int _archetypeVersion = -1;
        private ArchetypeColumns[] _archetypes = Array.Empty<ArchetypeColumns>();
        private QueryReadState _storageState;
        // 快照数组按两代轮转复用：每次发布改写上一代，稳态下结构变更不再分配数组。
        // 借用失效后的数组可能被覆盖；读取前由实体枚举器或 Chunk 视图校验借用。
        private const int SnapshotGenerations = 2;
        // 一代快照：数组按 Capacity 分配、只增不减；ChunkCount 是本次有效块数，发布前由 FillSnapshot 写入。
        internal sealed class TraversalSnapshot
        {
            internal static readonly TraversalSnapshot Empty = new(
                Array.Empty<Chunk>(), Array.Empty<nint>(), Array.Empty<int[]>(), Array.Empty<nint>(), 0);

            internal readonly Chunk[] Chunks;
            internal readonly nint[] ComponentBases;
            internal readonly int[][] EnabledColumns;
            internal readonly nint[] RelationshipBases;
            // 本代数组按多少个块分配（只增不减，复用判据）
            internal readonly int Capacity;
            // 本次发布的有效块数；发布线程填完再发布
            internal int ChunkCount;

            internal TraversalSnapshot(Chunk[] chunks, nint[] componentBases, int[][] enabledColumns,
                nint[] relationshipBases, int capacity)
            {
                Chunks = chunks;
                ComponentBases = componentBases;
                EnabledColumns = enabledColumns;
                RelationshipBases = relationshipBases;
                Capacity = capacity;
                ChunkCount = 0;
            }
        }

        private readonly TraversalSnapshot[] _generations = new TraversalSnapshot[SnapshotGenerations];
        private int _generation;
        private TraversalSnapshot _snapshot = TraversalSnapshot.Empty;
        internal readonly bool HasListRelationshipFilter;
        internal TraversalSnapshot Snapshot => Volatile.Read(ref _snapshot);
        internal int ColumnCount => _columns.Length;

        internal readonly struct ArchetypeColumns
        {
            internal readonly Archetype Archetype;
            internal readonly int[] Offsets;
            internal readonly int[] EnabledColumns;
            internal readonly int RelationshipOffset;
            internal ArchetypeColumns(Archetype archetype, ComponentType[] columns, QueryBuilder filter, bool hasListRelationshipFilter)
            {
                Archetype = archetype;
                Offsets = new int[columns.Length];
                var enabled = filter.AllEnabled ?? Array.Empty<ComponentType>();
                var disabled = filter.Disabled ?? Array.Empty<ComponentType>();
                EnabledColumns = new int[enabled.Length + disabled.Length];
                for (int i = 0; i < enabled.Length; i++)
                    EnabledColumns[i] = archetype.TryGetComponentTypeIndex(enabled[i], out int enabledColumn) ? enabledColumn : -1;
                for (int i = 0; i < disabled.Length; i++)
                {
                    int column = archetype.TryGetComponentTypeIndex(disabled[i], out int disabledColumn) ? disabledColumn : -1;
                    EnabledColumns[enabled.Length + i] = column < 0 ? -1 : -(column + 2);
                }

                bool listRelation = hasListRelationshipFilter;
                for (int i = 0; i < columns.Length; i++)
                {
                    int column = listRelation && columns[i].Id == filter.RelationshipFilterType.Id
                        ? -1 : archetype.GetComponentTypeIndex(columns[i]);
                    Offsets[i] = column < 0 || columns[i].IsShared ? -1 : archetype.GetChunkOffsetsNative()[column];
                }
                RelationshipOffset = filter.HasRelationshipFilter && !listRelation
                    ? archetype.GetChunkOffsetsNative()[archetype.GetComponentTypeIndex(filter.RelationshipFilterType)]
                    : -1;
            }
        }

        internal QueryTraversalPlan(EntityQuery query, EntityManager manager, QueryBuilder filter, ComponentType[] columns)
        {
            Query = query;
            Manager = manager;
            Filter = filter;
            _columns = (ComponentType[])columns.Clone();
            HasListRelationshipFilter = filter.HasRelationshipFilter && filter.RelationshipFilterType.IsMultiRelation
                && filter.RelationshipFilterType.MultiRelationMaxSlots == 0;
        }

        internal void Refresh()
        {
            Manager.CheckDisposed();
            if (_storageState.IsCurrent) return;
            EnsureArchetypeColumns();
            PublishSnapshot();
        }

        /// <summary>本 plan 仍然对这套列有效：列数组一致且期间没有结构变更。命中即可免锁复用。</summary>
        internal bool Matches(ComponentType[] columns)
            => MatchesColumns(columns) && _storageState.IsCurrent;

        internal bool MatchesColumns(ComponentType[] columns)
        {
            if (ReferenceEquals(_columns, columns)) return true;
            if (columns == null || columns.Length != _columns.Length) return false;
            for (int i = 0; i < _columns.Length; i++)
                if (!_columns[i].Equals(columns[i])) return false;
            return true;
        }

        // 原型集合变了才重建列偏移表；单次结构变更不影响列布局。
        private void EnsureArchetypeColumns()
        {
            if (_archetypeVersion == Manager.ArchetypeSetVersion) return;
            var matches = Query.MatchingArchetypesSnapshot;
            var archetypes = new ArchetypeColumns[matches.Length];
            for (int i = 0; i < matches.Length; i++)
                archetypes[i] = new ArchetypeColumns(matches[i], _columns, Filter, HasListRelationshipFilter);
            _archetypes = archetypes;
            _archetypeVersion = Manager.ArchetypeSetVersion;
        }

        private void PublishSnapshot()
        {
            int capacity = 0;
            foreach (var archetype in _archetypes) capacity = checked(capacity + archetype.Archetype.ChunkCount);
            var snapshot = RentSnapshot(capacity);
            snapshot.ChunkCount = FillSnapshot(snapshot);
            Volatile.Write(ref _snapshot, snapshot);
            _generation = (_generation + 1) % SnapshotGenerations;
            _storageState = new QueryReadState(Manager, trackRelationships: false);
        }

        // 按当前原型集合重写这一代数组；返回有效块数（空块跳过，数组尾部保持旧值不读）。
        private int FillSnapshot(TraversalSnapshot snapshot)
        {
            int count = 0;
            foreach (var archetype in _archetypes)
                foreach (var chunk in archetype.Archetype.ChunkSpan)
                {
                    if (chunk.EntityCount == 0) continue;
                    snapshot.Chunks[count] = chunk;
                    int first = count * ColumnCount;
                    for (int column = 0; column < ColumnCount; column++)
                    {
                        int offset = archetype.Offsets[column];
                        snapshot.ComponentBases[first + column] = offset < 0 ? 0 : chunk.MemoryBlock + offset;
                    }
                    if (snapshot.RelationshipBases.Length != 0)
                    {
                        int relationOffset = archetype.RelationshipOffset;
                        snapshot.RelationshipBases[count] = relationOffset < 0 ? 0 : chunk.MemoryBlock + relationOffset;
                    }
                    snapshot.EnabledColumns[count] = archetype.EnabledColumns;
                    count++;
                }
            return count;
        }

        private TraversalSnapshot RentSnapshot(int capacity)
        {
            var cached = _generations[_generation];
            if (cached != null && cached.Capacity >= capacity) return cached;
            var fresh = new TraversalSnapshot(
                new Chunk[capacity],
                new nint[checked(capacity * ColumnCount)],
                new int[capacity][],
                Filter.HasRelationshipFilter && !HasListRelationshipFilter ? new nint[capacity] : Array.Empty<nint>(),
                capacity);
            _generations[_generation] = fresh;
            return fresh;
        }
    }

    /// <summary>运行时与生成枚举器共用的 Chunk 游标；调用方以查询租约保护遍历，并在结果访问时校验借用状态。</summary>
    public unsafe struct QueryTraversalCursor
    {
        // 测试用故障注入：游标构造入口消耗一次并抛出，验证调用方的租约清理。
        internal static int ConstructionFailureCount;

        private readonly QueryTraversalPlan _plan;
        private readonly QueryTraversalPlan.TraversalSnapshot _snapshot;
        private readonly object _sharedValue;
        private readonly RelationSlot _target;
        private readonly bool _requiresEntityFiltering;
        private readonly bool _relationshipTargetAlive;
        private readonly bool _hasChunkFilter;
        private readonly bool _hasSharedFilter;
        private readonly bool _hasChangedFilter;
        private readonly bool _requiresChanged;
        private readonly ComponentType[] _changedColumns;
        private readonly bool _hasChangedSince;
        private readonly ulong _changedSinceVersion;
        private readonly ComponentType[] _addedTypes;
        private readonly ComponentType[] _removedTypes;
        private readonly bool _hasStructuralEventFilter;
        private readonly int _disabledCount;
        private int _chunkIndex;
        private int _baseIndex;
        private int _slot;
        private int _count;
        private int _rangeEnd;
        private int _cachedRelationshipChunk;
        private int _cachedRelationshipWord;
        private ulong _cachedRelationshipMask;
        private int _cachedEventChunk;
        private int _cachedEventWord;
        private ulong _cachedEventMask;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public QueryTraversalCursor(EntityManager manager, QueryBuilder builder, ComponentType[] columns)
            : this(manager.GetArchetypeQuery(builder), builder, columns)
        {
        }

        /// <summary>已解析查询的版本：跳过每调用一次的查询解析（QueryKey + 缓存锁 + 字典）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public QueryTraversalCursor(EntityQuery query, QueryBuilder builder, ComponentType[] columns)
        {
            if (ConstructionFailureCount > 0)
            {
                ConstructionFailureCount--;
                throw new InvalidOperationException("Injected QueryTraversalCursor construction failure.");
            }
            var manager = query.EntityManager;
            _plan = query.GetTraversalPlan(columns);
            // 游标固定迭代构造时的快照：之后别的线程刷新 plan 不会改变本次遍历看到的数据。
            _snapshot = _plan.Snapshot;
            _sharedValue = builder.SharedFilterValue;
            _target = builder.RelationshipFilterTarget;
            _relationshipTargetAlive = !builder.HasRelationshipFilter || manager.IsRelationshipTargetAlive(_target);
            _addedTypes = builder.Added ?? Array.Empty<ComponentType>();
            _removedTypes = builder.Removed ?? Array.Empty<ComponentType>();
            _hasStructuralEventFilter = _addedTypes.Length > 0 || _removedTypes.Length > 0;
            _disabledCount = builder.Disabled?.Length ?? 0;
            _requiresEntityFiltering = builder.HasRelationshipFilter || builder.AllEnabled is { Length: > 0 }
                || _disabledCount > 0 || _hasStructuralEventFilter;
            _hasSharedFilter = builder.HasSharedFilter && builder.HasSharedFilterValue;
            _requiresChanged = builder.RequiresChanged;
            _changedColumns = builder.ChangedColumns;
            _hasChangedSince = builder.HasChangedSince;
            _changedSinceVersion = builder.ChangedSinceVersion;
            _hasChangedFilter = _requiresChanged || _hasChangedSince || _changedColumns is { Length: > 0 };
            _hasChunkFilter = _hasSharedFilter || _hasChangedFilter;
            _chunkIndex = -1;
            _baseIndex = 0;
            _slot = 0;
            _count = 0;
            _rangeEnd = 0;
            _cachedRelationshipChunk = -1;
            _cachedRelationshipWord = -1;
            _cachedRelationshipMask = 0;
            _cachedEventChunk = -1;
            _cachedEventWord = -1;
            _cachedEventMask = 0;
        }

        public readonly bool HasChunk
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _count != 0;
        }
        public readonly int Slot => _slot;
        // 当前块在快照中的下标；同一块内的多段命中据此复用块级信息。
        public readonly int ChunkIndex => _chunkIndex;
        public readonly int RangeEnd
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => HasChunk ? _rangeEnd : 0;
        }
        public readonly Chunk Chunk => HasChunk
            ? _snapshot.Chunks[_chunkIndex] : default;
        public ref readonly Chunk ChunkReference
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!HasChunk) throw new InvalidOperationException("游标没有当前 Chunk：需要先 MoveNext 成功。");
                return ref _snapshot.Chunks[_chunkIndex];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly nint ComponentBase(int column)
        {
            if (!HasChunk) return 0;
            return _snapshot.ComponentBases[_baseIndex + column];
        }

        // 变更过滤的唯一判定：有列级过滤时看列掩码，否则退回实体掩码。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MatchesChangedFilter(Chunk chunk)
        {
            return QueryRuleSet.MatchesChanged(chunk, _hasChangedSince, _changedSinceVersion,
                _changedColumns, _requiresChanged);
        }

        /// <summary>推进到游标保存的下一段可用范围。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Next(ref QueryTraversalCursor cursor)
        {
            cursor._slot = cursor._rangeEnd;
            cursor.Advance();
        }

        /// <summary>从指定 slot 推进到下一个可用段。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Next(ref QueryTraversalCursor cursor, int slot)
        {
            if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
            cursor._slot = slot;
            cursor.Advance();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNextChunk(out Chunk chunk)
        {
            while (MoveNextCandidate(out chunk))
            {
                if (_hasChunkFilter &&
                    ((_hasSharedFilter && !_plan.Query.MatchesSharedValue(chunk, _sharedValue)) ||
                     (_hasChangedFilter && !MatchesChangedFilter(chunk))))
                    continue;
                return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MoveNextCandidate(out Chunk chunk)
        {
            if (++_chunkIndex < _snapshot.ChunkCount)
            {
                chunk = _snapshot.Chunks[_chunkIndex];
                _count = chunk.EntityCount;
                _baseIndex = _chunkIndex * _plan.ColumnCount;
                _slot = 0;
                return true;
            }
            _chunkIndex = _snapshot.ChunkCount;
            _count = 0;
            _baseIndex = 0;
            _slot = 0;
            chunk = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Advance()
        {
            while (true)
            {
                Chunk chunk;
                if (_count == 0 || _slot >= _count)
                {
                    if (!MoveNextChunk(out chunk)) return;
                }
                else chunk = Chunk;

                if (!_requiresEntityFiltering)
                {
                    _slot = 0;
                    _rangeEnd = _count;
                    return;
                }

                while (_slot < _count)
                {
                    int wordIndex = _slot >> 6;
                    int wordStart = wordIndex << 6;
                    ulong mask = ReadMatchingWord(chunk, wordIndex) & (ulong.MaxValue << (_slot & 63));
                    if (mask == 0)
                    {
                        _slot = Math.Min((wordIndex + 1) << 6, _count);
                        continue;
                    }

                    int start = wordStart + BitOperations.TrailingZeroCount(mask);
                    int end = QueryEntityRange.End(mask, start, _count);
                    while (end < _count && (end & 63) == 0)
                    {
                        int nextEnd = QueryEntityRange.End(ReadMatchingWord(chunk, end >> 6), end, _count);
                        if (nextEnd == end) break;
                        end = nextEnd;
                    }

                    _slot = start;
                    _rangeEnd = end;
                    return;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong ReadMatchingWord(Chunk chunk, int wordIndex)
        {
            ulong mask = QueryEntityRange.EnabledWord(chunk, _snapshot.EnabledColumns[_chunkIndex], wordIndex);
            int wordStart = wordIndex << 6;
            int validBits = Math.Min(64, _count - wordStart);
            if (validBits < 64) mask &= (1UL << validBits) - 1;

            if (_plan.Filter.HasRelationshipFilter)
            {
                if (!_relationshipTargetAlive) return 0;

                if (_cachedRelationshipChunk == _chunkIndex && _cachedRelationshipWord == wordIndex)
                    mask &= _cachedRelationshipMask;
                else
                {
                    ulong relationshipMask = RelationshipMatchMask.Compute(_plan.Manager, chunk,
                        _plan.HasListRelationshipFilter ? 0 : _snapshot.RelationshipBases[_chunkIndex],
                        wordStart, validBits, validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1,
                        _plan.Filter.RelationshipFilterType, _target);

                    _cachedRelationshipChunk = _chunkIndex;
                    _cachedRelationshipWord = wordIndex;
                    _cachedRelationshipMask = relationshipMask;
                    mask &= relationshipMask;
                }
            }

            if (_hasStructuralEventFilter)
            {
                if (_cachedEventChunk != _chunkIndex || _cachedEventWord != wordIndex)
                {
                    _cachedEventChunk = _chunkIndex;
                    _cachedEventWord = wordIndex;
                    _cachedEventMask = _plan.Manager.ComponentEventWord(chunk, wordIndex, _addedTypes, _removedTypes);
                }
                mask &= _cachedEventMask;
            }

            return mask;
        }
    }
}
