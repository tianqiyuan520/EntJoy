using EntJoy.JobSystem;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        private static TCache GetCached<TCache>(EntityManager entityManager, QueryBuilder query, int[] required,
            Func<WorldScheduleCaches, Dictionary<ScheduleCacheKey, TCache>> select,
            Func<EntityManager, QueryBuilder, int[], TCache> build, bool synchronousLease, out IDisposable lease)
            where TCache : ScheduleCacheLifetime
        {
            var store = LazyInitializer.EnsureInitialized(ref entityManager.ScheduleCaches, static () => new WorldScheduleCaches());
            var key = new ScheduleCacheKey(query, required);
            lock (store)
            {
                store.Refresh(entityManager.GetQueryBorrowVersion(relationships: false));
                var entries = select(store);
                if (!entries.TryGetValue(key, out var cache))
                {
                    var storedKey = new ScheduleCacheKey(query, required, snapshot: true);
                    cache = build(entityManager, query, required);
                    cache.EnableNativeLayoutCache();
                    entries[storedKey] = cache;
                }
                lease = RetainLeaseIf(cache, synchronousLease);
                return cache;
            }
        }

        // 空 payload 不领租约：没有数据要保活，领了反而多一次引用计数。
        private static IDisposable RetainLeaseIf<TCache>(TCache cache, bool synchronousLease) where TCache : ScheduleCacheLifetime
            => cache.PayloadCount > 0 ? cache.RetainLease(synchronousLease) : null;

        private static TCache RetainTransient<TCache>(TCache cache, bool synchronousLease, out IDisposable lease)
            where TCache : ScheduleCacheLifetime
        {
            try { lease = RetainLeaseIf(cache, synchronousLease); }
            finally { cache.Dispose(); }
            return cache;
        }

        // Dynamic chunk selections reuse the archetype query but own their per-submission payload.
        private static RawChunkScheduleCache GetRawChunkScheduleCache(EntityManager entityManager, QueryBuilder query, int[] requiredComponentTypeIds, out IDisposable lease, bool synchronousLease)
        {
            if (query.HasRelationshipFilter || query.HasSharedFilter || query.HasChangeFilter || query.HasStructuralEventFilter)
                return RetainTransient(BuildRawChunkScheduleCache(entityManager, query, requiredComponentTypeIds), synchronousLease, out lease);
            return GetCached(entityManager, query, requiredComponentTypeIds, static store => store.Raw,
                BuildRawChunkScheduleCache, synchronousLease, out lease);
        }
        private static RawChunkScheduleCache GetManagedChunkScheduleCache(EntityManager entityManager, QueryBuilder query, out IDisposable lease)
        {
            if (query.HasSharedFilter || query.HasChangeFilter)
                return RetainTransient(BuildManagedChunkScheduleCache(entityManager, query, null), false, out lease);
            // 托管作业执行时按本次目标计算实体掩码，块表只依赖关系类型。
            var chunkQuery = query;
            chunkQuery.RelationshipFilterTarget = default;
            return GetCached(entityManager, chunkQuery, null, static store => store.Managed,
                BuildManagedChunkScheduleCache, synchronousLease: false, out lease);
        }
        private static EntityBatchScheduleCache GetEntityBatchScheduleCache(EntityManager entityManager, QueryBuilder query, int[] requiredComponentTypeIds, out IDisposable lease, bool synchronousLease)
        {
            // Enabled bitmaps are read by the native job after its dependencies complete.
            if (query.HasRelationshipFilter || query.HasSharedFilter || query.HasChangeFilter || query.HasStructuralEventFilter)
                return RetainTransient(BuildEntityBatchScheduleCache(entityManager, query, requiredComponentTypeIds), synchronousLease, out lease);
            return GetCached(entityManager, query, requiredComponentTypeIds, static store => store.Batches,
                BuildEntityBatchScheduleCache, synchronousLease, out lease);
        }

        private static EntityBatchScheduleCache BuildEntityBatchScheduleCache(EntityManager entityManager, QueryBuilder query, int[] requiredComponentTypeIds)
        {
            query = query.WithRequiredColumns(requiredComponentTypeIds);
            var chunks = ChunkJobCollector.CollectMatchingChunks(entityManager, query, out _);
            return new EntityBatchScheduleCache(CollectionsMarshal.AsSpan(chunks), query, requiredComponentTypeIds);
        }

        private static RawChunkScheduleCache BuildRawChunkScheduleCache(EntityManager entityManager, QueryBuilder query, int[] requiredComponentTypeIds)
        {
            query = query.WithRequiredColumns(requiredComponentTypeIds);
            var chunks = ChunkJobCollector.CollectMatchingChunks(entityManager, query, out var archetypes);
            return new RawChunkScheduleCache(CollectionsMarshal.AsSpan(chunks), query, requiredComponentTypeIds, archetypes);
        }

        private static RawChunkScheduleCache BuildManagedChunkScheduleCache(EntityManager entityManager, QueryBuilder query, int[] _)
        {
            var chunks = ChunkJobCollector.CollectMatchingChunks(entityManager, query, out var archetypes).ToArray();
            return new RawChunkScheduleCache(chunks, archetypes);
        }

    }
}
