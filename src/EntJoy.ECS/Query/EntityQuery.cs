using EntJoy.Collections;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
        private readonly QueryRuleSet _rules;
        private readonly int _hash;

        public QueryKey(QueryBuilder builder) : this(builder, true) { }

        internal QueryKey(QueryBuilder builder, bool snapshot)
        {
            _rules = QueryRuleSet.Capture(builder, snapshot);
            _hash = _rules.CalculateHash();
        }

        internal QueryBuilder CreateBuilder(bool snapshot = false) => _rules.ToBuilder(snapshot);

        public bool Equals(QueryKey other) => _rules.Equals(other._rules);

        public override bool Equals(object obj) => obj is QueryKey other && Equals(other);

        public override int GetHashCode()
            => _rules.All == null ? _rules.CalculateHash() : _hash;

    }

    /// <summary>
    /// 实体查询：按规则匹配 Archetype 并收集非空 Chunk；EntityManager 按 <see cref="QueryKey"/> 复用实例。
    /// Archetype 匹配集合跨版本复用（仅新建原型时重扫），结构变更只重收 chunk。
    /// 查询访问时检查管理器版本，版本不符即重建。
    /// </summary>
    public sealed unsafe partial class EntityQuery
    {
        private readonly EntityManager _entityManager;
        private readonly QueryBuilder _builder;
        private readonly QueryKey _key;
        private readonly object _archetypeRefreshLock = new();
        private readonly List<Archetype> _matchingArchetypes = new();
        private Archetype[] _matchingArchetypesSnapshot = Array.Empty<Archetype>();
        private readonly List<Chunk> _chunks = new();
        // 对外只读视图是刷新时发布的独立快照；调用方长期持有的旧视图不会看到内部集合 Clear/Add。
        private ReadOnlyCollection<Archetype> _matchingArchetypesView = Array.AsReadOnly(Array.Empty<Archetype>());
        private ReadOnlyCollection<Chunk> _chunksView = Array.AsReadOnly(Array.Empty<Chunk>());
        private readonly Dictionary<ComponentType[], QueryTraversalPlan> _traversalPlans = new();
        private int _cachedStructuralVersion = -1;
        private long _cachedRelationshipVersion = -1;
        private volatile int _scannedArchetypeVersion = -1;
        // 最近一次取用的 plan；只在 _traversalPlans 锁内写入，命中判据是 plan.Columns 引用相等 + 状态仍有效。
        private QueryTraversalPlan _cachedPlan;

        /// <summary>当前查询的规则指纹（共享注册表键）。</summary>
        public QueryKey Key => _key;

        /// <summary>构造时捕获的完整规则副本；调用方只能传给游标读取，不得修改其中的数组。</summary>
        internal QueryBuilder CaptureRules() => _builder;

        /// <summary>供跨程序集生成代码复用本查询的完整规则；返回数组副本，修改副本不会影响查询。</summary>
        public QueryBuilder SnapshotRules() => _key.CreateBuilder(snapshot: true);

        public EntityManager EntityManager => _entityManager;

        internal QueryTraversalPlan GetTraversalPlan(ComponentType[] columns)
        {
            // 上一次用过的 plan 仍匹配时免锁；plan 自己保存列数组，判据不会出现「新列 + 旧 plan」。
            var cached = _cachedPlan;
            if (cached != null && cached.Matches(columns)) return cached;
            lock (_traversalPlans)
            {
                if (!_traversalPlans.TryGetValue(columns, out var plan) || !plan.MatchesColumns(columns))
                {
                    if (_traversalPlans.Count >= 128) _traversalPlans.Clear();
                    plan = new QueryTraversalPlan(this, _entityManager, _builder, columns);
                    _traversalPlans[columns] = plan;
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
            builder.HasSharedFilterValue = true;
            return _entityManager.MatchesSharedFilter(builder, chunk);
        }

        public EntityQuery(World world, QueryBuilder builder)
            : this((world ?? throw new ArgumentNullException(nameof(world))).EntityManager, builder) { }

        internal EntityQuery(EntityManager entityManager, QueryBuilder builder)
        {
            _entityManager = entityManager;
            _key = new QueryKey(builder);
            _builder = _key.CreateBuilder();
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
                    RefreshArchetypes();
                return _matchingArchetypesView;
            }
        }

        /// <summary>命中原型的数组快照：只在重扫时重建，供调度路径按引用复用、避免逐次复制。</summary>
        internal Archetype[] MatchingArchetypesSnapshot
        {
            get
            {
                _entityManager.CheckDisposed();
                if (_scannedArchetypeVersion != _entityManager.ArchetypeSetVersion)
                    RefreshArchetypes();
                return _matchingArchetypesSnapshot;
            }
        }

        /// <summary>命中的块视图（只读包装，避免调用方把内部 List 强转后改写）。块内存的寿命由 <see cref="Chunk"/> 的视图代次把关。</summary>
        public IReadOnlyList<Chunk> Chunks
        {
            get
            {
                EnsureUpToDate();
                return _chunksView;
            }
        }

        /// <summary>
        /// 全量刷新：重扫所有 Archetype 重建签名匹配集合 + 收集非空 chunk。
        /// </summary>
        public void Refresh()
        {
            _entityManager.CheckDisposed();
            RefreshArchetypes(force: true);
            RefreshChunks();
        }

        private void RefreshArchetypes(bool force = false)
        {
            lock (_archetypeRefreshLock)
            {
                var entityManager = _entityManager;
                int archetypeSetVersion = entityManager.ArchetypeSetVersion;
                if (!force && _scannedArchetypeVersion == archetypeSetVersion) return;
                _matchingArchetypes.Clear();
                for (int i = 0; i < entityManager.ArchetypeCount; i++)
                {
                    var archetype = entityManager.Archetypes[i];
                    if (archetype != null && archetype.IsMatch(_builder))
                        _matchingArchetypes.Add(archetype);
                }
                _matchingArchetypesSnapshot = _matchingArchetypes.ToArray();
                _matchingArchetypesView = Array.AsReadOnly(_matchingArchetypesSnapshot);
                _scannedArchetypeVersion = archetypeSetVersion;
            }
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
            _entityManager.CheckDisposed();
            if (_entityManager.ArchetypeSetVersion != _scannedArchetypeVersion)
                RefreshArchetypes();
            RefreshChunks();
        }

        private void RefreshChunks()
        {
            int structuralVersion = _entityManager.StructuralVersion;
            long relationshipVersion = _entityManager.RelationshipVersion;
            _chunks.Clear();
            foreach (var archetype in _matchingArchetypesSnapshot)
                CollectChunks(archetype);
            _chunksView = Array.AsReadOnly(_chunks.ToArray());
            _cachedStructuralVersion = structuralVersion;
            _cachedRelationshipVersion = relationshipVersion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureUpToDate()
        {
            // 带变更过滤（WithChanged）的查询必须每次访问都重评 chunk 过滤：
            // 变更位是帧级数据态（Set 就地改值、ClearAllChangedBitMasks 都不 bump 结构版本），
            // 仅靠结构版本检查会导致结果陈旧。Shared 值的变化走就地改值或搬块，两条路都 bump
            // 结构版本，因此不需要每次重收 chunk 列表。
            _entityManager.CheckDisposed();
            if (_scannedArchetypeVersion != _entityManager.ArchetypeSetVersion
                || _cachedStructuralVersion != _entityManager.StructuralVersion
                || (_builder.HasRelationshipFilter && _cachedRelationshipVersion != _entityManager.RelationshipVersion)
                || _builder.HasChangeFilter)
            {
                RefreshIncremental();
            }
        }

        private bool NeedsEntityFilter => _builder.HasRelationshipFilter || (_builder.AllEnabled != null && _builder.AllEnabled.Length > 0)
            || _builder.HasStructuralEventFilter;

        public int CalculateEntityCount()
        {
            int total = 0;
            bool needsEntityFilter = NeedsEntityFilter;
            if (!needsEntityFilter && !_builder.HasSharedFilter && !_builder.HasChangeFilter)
            {
                foreach (var archetype in MatchingArchetypesSnapshot)
                    total = checked(total + archetype.EntityCount);
                return total;
            }

            EnsureUpToDate();
            Span<ulong> stackScratch = stackalloc ulong[64];
            foreach (var chunk in _chunks)
            {
                var mask = ComputeChunkMask(chunk, stackScratch);
                total = checked(total + CountMask(mask));
            }
            return total;
        }

        /// <summary>返回满足当前完整过滤规则的实体独立副本；调用方拥有并负责释放返回数组。</summary>
        public NativeArray<Entity> ToEntityArray(Allocator allocator = Allocator.Persistent)
        {
            EnsureUpToDate();
            Span<ulong> stackScratch = stackalloc ulong[64];
            int total = 0;
            foreach (var chunk in _chunks)
                total = checked(total + CountMask(ComputeChunkMask(chunk, stackScratch)));
            var result = new NativeArray<Entity>(total, allocator);
            int destination = 0;
            foreach (var chunk in _chunks)
            {
                var mask = ComputeChunkMask(chunk, stackScratch);
                int next = 0;
                while (mask.TryGetNextRange(ref next, out int start, out int end))
                {
                    int count = end - start;
                    long bytes = (long)count * sizeof(Entity);
                    Unsafe.CopyBlock((byte*)result.GetUnsafePtr() + (long)destination * sizeof(Entity),
                        (byte*)chunk.GetEntityPointer() + (long)start * sizeof(Entity), checked((uint)bytes));
                    destination += count;
                }
            }
            return result;
        }

        /// <summary>对当前查询匹配的实体快照批量添加/覆盖同一普通组件，返回成功处理数。</summary>
        public int AddComponents<T>(in T value) where T : struct
        {
            using var entities = ToEntityArray(Allocator.Temp);
            EntityManager.AddComponents(entities.AsSpan(), in value);
            return entities.Length;
        }

        /// <summary>对当前查询匹配的实体快照批量移除组件，原本缺少的项为空操作，返回处理数。</summary>
        public int RemoveComponents<T>() where T : struct
        {
            using var entities = ToEntityArray(Allocator.Temp);
            EntityManager.RemoveComponents<T>(entities.AsSpan());
            return entities.Length;
        }

        /// <summary>按查询当前枚举顺序写入一一对应值；值数量必须等于匹配实体数，否则不写入。</summary>
        public int SetComponents<T>(ReadOnlySpan<T> values) where T : struct
        {
            using var entities = ToEntityArray(Allocator.Temp);
            EntityManager.SetComponents(entities.AsSpan(), values);
            return entities.Length;
        }

        /// <summary>返回独立副本；关系和 Enabled 条件按实体应用，不暴露原列的写入视图。</summary>
        public NativeArray<T> ToComponentDataArray<T>(Allocator allocator = Allocator.Persistent) where T : unmanaged
        {
            EnsureUpToDate();
            if (ComponentTypeManager.GetComponentType(typeof(T)).IsShared)
                throw new NotSupportedException("ToComponentDataArray does not support shared components; use GetSharedComponent<T>.");
            int total = 0;
            Span<ulong> stackScratch = stackalloc ulong[64];
            foreach (var chunk in _chunks)
            {
                if (!TryGetComponentTypeIndex<T>(chunk.Archetype, out _)) continue;
                total = checked(total + CountMask(ComputeChunkMask(chunk, stackScratch)));
            }
            var result = new NativeArray<T>(total, allocator);
            int destination = 0;
            int size = Unsafe.SizeOf<T>();
            foreach (var chunk in _chunks)
            {
                if (!TryGetComponentTypeIndex<T>(chunk.Archetype, out int column)) continue;
                byte* source = (byte*)chunk.GetComponentArrayPointer(column);
                byte* target = (byte*)result.GetUnsafePtr();
                var mask = ComputeChunkMask(chunk, stackScratch);
                int next = 0;
                while (mask.TryGetNextRange(ref next, out int start, out int end))
                {
                    int runLength = end - start;
                    Unsafe.CopyBlock(target + (long)destination * size, source + (long)start * size, (uint)(runLength * size));
                    destination += runLength;
                }
            }
            return result;
        }

        private ChunkEnabledMask ComputeChunkMask(Chunk chunk, Span<ulong> stackScratch)
        {
            int words = ChunkEnabledMask.GetWordCount(chunk.EntityCount);
            Span<ulong> scratch = words <= stackScratch.Length ? stackScratch[..words] : new ulong[words];
            return QueryFilterMask.Compute(chunk, _builder.AllEnabled, _builder, scratch);
        }

        private static int CountMask(ChunkEnabledMask mask)
        {
            int count = 0;
            int next = 0;
            while (mask.TryGetNextRange(ref next, out int start, out int end))
                count += end - start;
            return count;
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
