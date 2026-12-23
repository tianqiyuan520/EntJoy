using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 查询借用版本源：结构/关系写入推进版本并作废旧视图；缓存条目由 QueryCache 自身管理。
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

        internal readonly Dictionary<QueryKey, EntityQuery> QueryCache = new();
        internal readonly object QueryCacheLock = new();

        public int QueryCacheCount { get { lock (QueryCacheLock) return QueryCache.Count; } }

        /// <summary>复用静态匹配条件；动态过滤值由当前枚举器保存。</summary>
        public EntityQuery GetArchetypeQuery(QueryBuilder builder)
        {
            builder.RequiresChanged = false;
            builder.ChangedColumns = null;
            builder.HasChangedSince = false;
            builder.ChangedSinceVersion = 0;
            builder.SharedFilterValue = null;
            builder.HasSharedFilterValue = false;
            builder.RelationshipFilterTarget = default;
            return GetOrCreateEntityQuery(builder);
        }

        /// <summary>复用规则相同的查询；查找不分配规则数组，首次注册时保存独立指纹。</summary>
        public EntityQuery GetOrCreateEntityQuery(QueryBuilder builder)
        {
            CheckDisposed();
            var lookup = new QueryKey(builder, false);
            lock (QueryCacheLock)
            {
                if (QueryCache.TryGetValue(lookup, out var query))
                {
                    return query;
                }
                query = new EntityQuery(this, builder);
                QueryCache.Add(query.Key, query);
                return query;
            }
        }
    }
}
