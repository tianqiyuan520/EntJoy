using EntJoy.Collections;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// 查询规则指纹：区分组件条件、共享/关系过滤、变更过滤和数量限制。
    /// 相同指纹的查询共享同一个 <see cref="EntityQuery"/> 实例（EntityManager 注册表复用）。
    /// 基于 ComponentType.Id 计算，与匹配语义一致（Id 全局唯一映射 Type）。
    /// </summary>
    public readonly struct QueryKey : IEquatable<QueryKey>
    {
        private readonly ComponentType[] _allIds;
        private readonly ComponentType[] _anyIds;
        private readonly ComponentType[] _noneIds;
        private readonly ComponentType[] _allEnabledIds;
        private readonly bool _requiresChanged;
        private readonly ComponentType[] _changedColumns;
        private readonly int _sharedTypeId;
        private readonly bool _hasSharedFilter;
        // SharedFilterValue 参与指纹——同类型不同值（Material(2) vs Material(3)）是不同查询
        private readonly object _sharedFilterValue;
        private readonly int _sharedFilterValueHash;
        // 关系过滤（TRel.Id + target.Id + target.Version）
        private readonly int _relTypeId;
        private readonly int _relTargetId;
        private readonly int _relTargetVersion;
        private readonly bool _hasRelationshipFilter;
        private readonly int _hash;

        public QueryKey(QueryBuilder builder) : this(builder, true) { }

        internal QueryKey(QueryBuilder builder, bool snapshot)
        {
            _allIds = snapshot ? Snapshot(builder.All) : builder.All;
            _anyIds = snapshot ? Snapshot(builder.Any) : builder.Any;
            _noneIds = snapshot ? Snapshot(builder.None) : builder.None;
            _allEnabledIds = snapshot ? Snapshot(builder.AllEnabled) : builder.AllEnabled;
            _requiresChanged = builder.RequiresChanged;
            _changedColumns = snapshot ? Snapshot(builder.ChangedColumns) : builder.ChangedColumns;
            _sharedTypeId = builder.SharedFilterType.Id;
            _hasSharedFilter = builder.HasSharedFilter;
            _sharedFilterValue = builder.SharedFilterValue;
            _sharedFilterValueHash = _hasSharedFilter ? builder.SharedFilterValue?.GetHashCode() ?? 0 : 0;
            _relTypeId = builder.RelationshipFilterType.Id;
            _relTargetId = builder.RelationshipFilterTarget.TargetId;
            _relTargetVersion = builder.RelationshipFilterTarget.TargetVersion;
            _hasRelationshipFilter = builder.HasRelationshipFilter;

            unchecked
            {
                int hash = 17;
                hash = hash * 31 + Utils.CalculateUnorderedHash(_allIds);
                hash = hash * 31 + Utils.CalculateUnorderedHash(_anyIds);
                hash = hash * 31 + Utils.CalculateUnorderedHash(_noneIds);
                hash = hash * 31 + Utils.CalculateUnorderedHash(_allEnabledIds);
                hash = hash * 31 + (_requiresChanged ? 1 : 0);
                hash = hash * 31 + Utils.CalculateUnorderedHash(_changedColumns);
                        hash = hash * 31 + _sharedTypeId;
                hash = hash * 31 + (_hasSharedFilter ? 1 : 0);
                hash = hash * 31 + _sharedFilterValueHash;
                hash = hash * 31 + _relTypeId;
                hash = hash * 31 + _relTargetId;
                hash = hash * 31 + _relTargetVersion;
                hash = hash * 31 + (_hasRelationshipFilter ? 1 : 0);
                _hash = hash;
            }
        }

        private static ComponentType[] Snapshot(ComponentType[] types)
            => types == null || types.Length == 0 ? Array.Empty<ComponentType>() : (ComponentType[])types.Clone();

        public bool Equals(QueryKey other)
        {
            return _hasSharedFilter == other._hasSharedFilter
                && _sharedTypeId == other._sharedTypeId
                && (_hasSharedFilter ? Equals(_sharedFilterValue, other._sharedFilterValue) : true)
                && Utils.SetEquals(_allIds, other._allIds)
                && Utils.SetEquals(_anyIds, other._anyIds)
                && Utils.SetEquals(_noneIds, other._noneIds)
                && Utils.SetEquals(_allEnabledIds, other._allEnabledIds)
                && _requiresChanged == other._requiresChanged
                && Utils.SetEquals(_changedColumns, other._changedColumns)
                && _hasRelationshipFilter == other._hasRelationshipFilter
                && _relTypeId == other._relTypeId
                && _relTargetId == other._relTargetId
                && _relTargetVersion == other._relTargetVersion;
        }

        public override bool Equals(object obj) => obj is QueryKey other && Equals(other);

        public override int GetHashCode() => _hash;
    }

    /// <summary>
    /// 实体查询：按规则匹配 Archetype 并收集非空 Chunk；EntityManager 按 <see cref="QueryKey"/> 复用实例。
    /// Archetype 匹配集合跨版本复用（仅新建原型时重扫），结构变更只重收 chunk。
    /// 查询访问时检查管理器版本，版本不符即重建。
    /// </summary>
    public sealed unsafe class EntityQuery
    {
        private readonly EntityManager _entityManager;
        private readonly QueryBuilder _builder;
        private readonly QueryKey _key;
        private readonly List<Archetype> _matchingArchetypes = new();
        private Archetype[] _matchingArchetypesSnapshot = Array.Empty<Archetype>();
        private readonly List<Chunk> _chunks = new();
        private readonly Dictionary<ComponentType[], QueryTraversalPlan> _traversalPlans = new();
        private int _cachedStructuralVersion = -1;
        private long _cachedRelationshipVersion = -1;
        // 已扫描过的 Archetype 总数（判定是否需要重扫签名匹配集合）
        private int _scannedArchetypeVersion = -1;
        // 最近一次取用的 plan；只在 _traversalPlans 锁内写入，命中判据是 plan.Columns 引用相等 + 状态仍有效。
        private QueryTraversalPlan _cachedPlan;

        /// <summary>当前查询的规则指纹（共享注册表键）。</summary>
        public QueryKey Key => _key;

        public EntityManager EntityManager => _entityManager;

        internal QueryTraversalPlan GetTraversalPlan(ComponentType[] columns)
        {
            // 上一次用过的 plan 仍匹配时免锁；plan 自己保存列数组，判据不会出现「新列 + 旧 plan」。
            var cached = _cachedPlan;
            if (cached != null && cached.Matches(columns)) return cached;
            lock (_traversalPlans)
            {
                if (!_traversalPlans.TryGetValue(columns, out var plan))
                {
                    plan = new QueryTraversalPlan(this, _entityManager, _builder, columns);
                    _traversalPlans.Add(columns, plan);
                }
                plan.Refresh();
                _cachedPlan = plan;
                return plan;
            }
        }

        /// <summary>用当前枚举器的共享值筛选候选 Chunk。</summary>
        public bool MatchesSharedValue(Chunk chunk, object value)
        {
            var builder = _builder;
            builder.SharedFilterValue = value;
            return _entityManager.MatchesSharedFilter(builder, chunk);
        }

        public EntityQuery(World world, QueryBuilder builder)
            : this((world ?? throw new ArgumentNullException(nameof(world))).EntityManager, builder) { }

        internal EntityQuery(EntityManager entityManager, QueryBuilder builder)
        {
            _entityManager = entityManager;
            _builder = builder;
            _key = new QueryKey(builder);
            Refresh();
        }

        public int StructuralVersion
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                EnsureUpToDate();
                return _cachedStructuralVersion;
            }
        }

        public IReadOnlyList<Archetype> MatchingArchetypes
        {
            get
            {
                _entityManager.CheckDisposed();
                if (_scannedArchetypeVersion != _entityManager.ArchetypeSetVersion)
                    Refresh();
                return _matchingArchetypes;
            }
        }

        /// <summary>命中原型的数组快照：只在重扫时重建，供调度路径按引用复用、避免逐次复制。</summary>
        internal Archetype[] MatchingArchetypesSnapshot
        {
            get
            {
                _entityManager.CheckDisposed();
                if (_scannedArchetypeVersion != _entityManager.ArchetypeSetVersion)
                    Refresh();
                return _matchingArchetypesSnapshot;
            }
        }

        public IReadOnlyList<Chunk> Chunks
        {
            get
            {
                EnsureUpToDate();
                return _chunks;
            }
        }

        /// <summary>
        /// 全量刷新：重扫所有 Archetype 重建签名匹配集合 + 收集非空 chunk。
        /// </summary>
        public void Refresh()
        {
            _matchingArchetypes.Clear();
            _chunks.Clear();

            var entityManager = _entityManager;
            for (int archetypeIndex = 0; archetypeIndex < entityManager.ArchetypeCount; archetypeIndex++)
            {
                var archetype = entityManager.Archetypes[archetypeIndex];
                if (archetype == null || !archetype.IsMatch(_builder))
                {
                    continue;
                }

                _matchingArchetypes.Add(archetype);
                CollectChunks(archetype);
            }

            _matchingArchetypesSnapshot = _matchingArchetypes.ToArray();
            _scannedArchetypeVersion = entityManager.ArchetypeSetVersion;
            _cachedStructuralVersion = entityManager.StructuralVersion;
            _cachedRelationshipVersion = entityManager.RelationshipVersion;
        }

        // 收集该原型中满足 shared 与变更过滤的非空块。
        private void CollectChunks(Archetype archetype)
        {
            var entityManager = _entityManager;
            foreach (var chunk in archetype.ChunkSpan)
            {
                if (entityManager.MatchesChunk(_builder, chunk))
                {
                    _chunks.Add(chunk);
                }
            }
        }

        /// <summary>
        /// 增量刷新（结构变更后调用）：若 Archetype 集合无变化（没有新建/删除 Archetype），
        /// 复用签名匹配集合，只重新收集各 Archetype 的 chunk；否则退回全量刷新。
        /// </summary>
        public void RefreshIncremental()
        {
            var entityManager = _entityManager;
            // 判据是 Archetype 集合身份：数量相同而身份不同（Restore 后重建、一增一删抵消）时会复用已释放的
            // 原型，查询静默返回 0 个实体；计数变化必然伴随版本递增，故只比版本。
            if (entityManager.ArchetypeSetVersion == _scannedArchetypeVersion)
            {
                _chunks.Clear();
                for (int i = 0; i < _matchingArchetypes.Count; i++)
                    CollectChunks(_matchingArchetypes[i]);
            }
            else
            {
                Refresh();
            }

            _cachedStructuralVersion = entityManager.StructuralVersion;
            _cachedRelationshipVersion = entityManager.RelationshipVersion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureUpToDate()
        {
            // 带变更过滤（WithChanged）的查询必须每次访问都重评 chunk 过滤：
            // 变更位是帧级数据态（Set 就地改值、ClearAllChangedBitMasks 都不 bump 结构版本），
            // 仅靠结构版本检查会导致结果陈旧。Shared 值的变化走就地改值或搬块，两条路都 bump
            // 结构版本，因此不需要每次重收 chunk 列表。
            _entityManager.CheckDisposed();
            if (_cachedStructuralVersion != _entityManager.StructuralVersion
                || (_builder.HasRelationshipFilter && _cachedRelationshipVersion != _entityManager.RelationshipVersion)
                || _builder.RequiresChanged
                || _builder.ChangedColumns is { Length: > 0 })
            {
                RefreshIncremental();
            }
        }

        private bool NeedsEntityFilter => _builder.HasRelationshipFilter || (_builder.AllEnabled != null && _builder.AllEnabled.Length > 0);

        public int CalculateEntityCount()
        {
            EnsureUpToDate();
            int total = 0;
            Span<ulong> stackScratch = stackalloc ulong[64];
            foreach (var chunk in _chunks)
            {
                if (!NeedsEntityFilter) { total = checked(total + chunk.EntityCount); continue; }
                int words = (chunk.EntityCount + 63) / 64;
                var mask = QueryFilterMask.Compute(chunk, _builder.AllEnabled,
                    _builder, words <= stackScratch.Length ? stackScratch[..words] : new ulong[words]);
                if (mask.Length == 0) { total = checked(total + chunk.EntityCount); continue; }
                foreach (ulong word in mask.Bits) total = checked(total + BitOperations.PopCount(word));
            }
            return total;
        }

        /// <summary>返回独立副本；关系和 Enabled 条件按实体应用，不暴露原列的写入视图。</summary>
        public NativeArray<T> ToComponentDataArray<T>(Allocator allocator = Allocator.Persistent) where T : unmanaged
        {
            EnsureUpToDate();
            int total = 0;
            Span<ulong> stackScratch = stackalloc ulong[64];
            foreach (var chunk in _chunks)
            {
                if (!TryGetComponentTypeIndex<T>(chunk.Archetype, out _)) continue;
                if (!NeedsEntityFilter) { total = checked(total + chunk.EntityCount); continue; }
                int words = (chunk.EntityCount + 63) / 64;
                var mask = QueryFilterMask.Compute(chunk, _builder.AllEnabled,
                    _builder, words <= stackScratch.Length ? stackScratch[..words] : new ulong[words]);
                if (mask.Length == 0) { total = checked(total + chunk.EntityCount); continue; }
                foreach (ulong word in mask.Bits) total = checked(total + BitOperations.PopCount(word));
            }
            var result = new NativeArray<T>(total, allocator);
            int destination = 0;
            int size = Unsafe.SizeOf<T>();
            foreach (var chunk in _chunks)
            {
                if (!TryGetComponentTypeIndex<T>(chunk.Archetype, out int column)) continue;
                byte* source = (byte*)chunk.GetComponentArrayPointer(column);
                byte* target = (byte*)result.GetUnsafePtr();
                if (!NeedsEntityFilter)
                {
                    Unsafe.CopyBlock(target + (long)destination * size, source, (uint)(chunk.EntityCount * size));
                    destination += chunk.EntityCount;
                    continue;
                }
                int words = (chunk.EntityCount + 63) / 64;
                var mask = QueryFilterMask.Compute(chunk, _builder.AllEnabled,
                    _builder, words <= stackScratch.Length ? stackScratch[..words] : new ulong[words]);
                if (mask.Length == 0)
                {
                    Unsafe.CopyBlock(target + (long)destination * size, source, (uint)(chunk.EntityCount * size));
                    destination += chunk.EntityCount;
                    continue;
                }
                for (int word = 0; word < mask.UlongCount; word++)
                {
                    ulong candidates = mask.Bits[word];
                    int wordStart = word << 6;
                    while (candidates != 0)
                    {
                        // 连续命中段整段拷贝：全启用时每字一次，而不是逐实体一次。
                        int slot = wordStart + BitOperations.TrailingZeroCount(candidates);
                        int end = QueryEntityRange.End(candidates, slot, chunk.EntityCount);
                        int runLength = end - slot;
                        Unsafe.CopyBlock(target + (long)destination * size, source + (long)slot * size, (uint)(runLength * size));
                        destination += runLength;
                        int consumed = end - wordStart;
                        candidates &= consumed >= 64 ? 0UL : ~((1UL << consumed) - 1);
                    }
                }
            }
            return result;
        }

        private static bool TryGetComponentTypeIndex<T>(Archetype archetype, out int componentIndex) where T : unmanaged
        {
            var componentType = ComponentTypeManager.GetComponentType(typeof(T));
            var types = archetype.Types;
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i].Id == componentType.Id)
                {
                    componentIndex = i;
                    return true;
                }
            }

            componentIndex = -1;
            return false;
        }
    }
}
