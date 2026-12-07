using EntJoy.Collections;
using System;
using System.Threading;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public unsafe class ChunkScheduleCacheLeaseTests
    {
        private record struct Material(int Id) : ISharedComponentData;

        private struct CountMatches : IJobChunk
        {
            public NativeArray<int> Count;
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
                => Interlocked.Add(ref *(int*)Count.GetUnsafePtr(), chunk.Count);
        }

        [Fact]
        public void DynamicSharedValuesReuseOnlyTheArchetypeRules()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("shared-query-cache");
            var em = world.EntityManager;
            var types = new ComponentType[] { typeof(Position), typeof(Material) };
            em.NewEntity(types.AsSpan(), (typeof(Material), new Material(1)));
            em.NewEntity(types.AsSpan(), (typeof(Material), new Material(2)));

            using var count = new NativeArray<int>(1, Allocator.Persistent);
            var job = new CountMatches { Count = count };
            var query = new QueryBuilder().WithAll<Position>();
            job.Schedule(query, world).Complete();
            Assert.Equal(2, count[0]);
            for (int value = 0; value < 256; value++)
            {
                job.Count[0] = 0;
                job.Schedule(query.WithShared(new Material(value)), world).Complete();
                Assert.Equal(value is 1 or 2 ? 1 : 0, count[0]);
            }

            Assert.Equal(TestBackend.IsNative ? 1 : 0, em.ScheduleCaches?.Managed.Count ?? 0);
            Assert.Equal(2, em.QueryCacheCount);
        }

        [Fact]
        public void LayoutId_DistinguishesPayloadsWithTheSameStructuralVersion()
        {
            using var firstWorld = new World("first-cache");
            using var secondWorld = new World("second-cache");
            var query = new QueryBuilder().WithAll<Position>();
            firstWorld.EntityManager.NewEntity(typeof(Position));
            secondWorld.EntityManager.NewEntity(typeof(Position));
            var firstManager = firstWorld.EntityManager;
            var secondManager = secondWorld.EntityManager;
            using var first = new ChunkJobScheduler.EntityBatchScheduleCache(
                ChunkJobCollector.CollectMatchingChunks(firstManager, query, out _).ToArray(), query, default);
            using var second = new ChunkJobScheduler.EntityBatchScheduleCache(
                ChunkJobCollector.CollectMatchingChunks(secondManager, query, out _).ToArray(), query, default);
            Assert.Equal(firstManager.StructuralVersion, secondManager.StructuralVersion);
            Assert.Equal(0u, first.LayoutId);
            Assert.Equal(0u, second.LayoutId);
            first.EnableNativeLayoutCache();
            second.EnableNativeLayoutCache();
            Assert.NotEqual(0u, first.LayoutId);
            Assert.NotEqual(0u, second.LayoutId);
            Assert.NotEqual(first.LayoutId, second.LayoutId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EntityBatchCache_RetirementWaitsForBothLeaseKinds(bool releaseSynchronousFirst)
        {
            using var world = new World("cache-leases");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position));
            var query = new QueryBuilder().WithAll<Position>();
            var chunks = ChunkJobCollector.CollectMatchingChunks(em, query, out _).ToArray();
            var cache = new ChunkJobScheduler.EntityBatchScheduleCache(chunks, query, default);
            var asynchronousLease = cache.RetainLease();
            Assert.Null(cache.RetainLease(synchronous: true));
            var store = new ChunkJobScheduler.WorldScheduleCaches();
            var version = em.GetQueryBorrowVersion(relationships: false);
            store.Refresh(version);
            store.Batches.Add(new ChunkJobScheduler.ScheduleCacheKey(query, null), cache);
            em.NewEntity(typeof(Position));
            store.Refresh(version);
            Assert.Empty(store.Batches);
            try
            {
                if (releaseSynchronousFirst) cache.ReleaseLease();
                else asynchronousLease.Dispose();
                // A retired cache remains usable while either kind of lease still holds its buffers.
                cache.RetainLease().Dispose();
            }
            finally
            {
                if (releaseSynchronousFirst) asynchronousLease.Dispose();
                else cache.ReleaseLease();
            }
            Assert.Throws<ObjectDisposedException>(() => cache.RetainLease());
            asynchronousLease.Dispose();
            cache.Dispose();
        }
    }
}
