using System;
using System.Threading;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>探针 A：统计收到的 chunk 实体数。</summary>
    public struct AliasProbeJobA : IJobChunk
    {
        public static int Count;

        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            => Interlocked.Add(ref Count, chunk.Count);
    }

    /// <summary>探针 B：统计第二次查询命中的实体数。</summary>
    public struct AliasProbeJobB : IJobChunk
    {
        public static int Count;

        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            => Interlocked.Add(ref Count, chunk.Count);
    }

    /// <summary>验证查询收集的结果独立性和 Chunk 视图的使用期限。</summary>
    public class ManagedChunkCollectionTests
    {
        public sealed class ReentrantShared : ISharedComponentData
        {
            public Action OnCompare;

            public override bool Equals(object obj)
            {
                OnCompare?.Invoke();
                return obj is ReentrantShared;
            }

            public override int GetHashCode() => 0;
        }

        [Fact]
        public void SharedComparison_CanCollectAnotherQueryWithoutChangingTheOuterResult()
        {
            using var world = new World("NestedCollection");
            var em = world.EntityManager;
            var value = new ReentrantShared();
            ComponentType shared = typeof(ReentrantShared);
            var first = em.NewEntity(new ComponentType[] { typeof(Position), shared }, (typeof(ReentrantShared), (object)value));
            var second = em.NewEntity(new ComponentType[] { typeof(Position), typeof(Velocity), shared }, (typeof(ReentrantShared), (object)value));
            var nested = em.NewEntity(typeof(Velocity));
            var expectedFirst = em.GetEntityInfoRef(first.Id).Archetype;
            var expectedSecond = em.GetEntityInfoRef(second.Id).Archetype;
            var expectedNested = em.GetEntityInfoRef(nested.Id).Archetype;
            var nestedQuery = new QueryBuilder().WithAll<Velocity>().WithNone<Position>();
            int comparisons = 0;
            value.OnCompare = () =>
            {
                if (++comparisons != 2) return;
                var inner = ChunkJobCollector.CollectMatchingChunks(em, nestedQuery, out _);
                Assert.Same(expectedNested, Assert.Single(inner).Archetype);
            };

            var query = new QueryBuilder().WithAll<Position>().WithShared(new ReentrantShared());
            var chunks = ChunkJobCollector.CollectMatchingChunks(em, query, out var archetypes);
            Assert.Equal(2, comparisons);
            Assert.Collection(chunks,
                chunk => Assert.Same(expectedFirst, chunk.Archetype),
                chunk => Assert.Same(expectedSecond, chunk.Archetype));
            Assert.Equal(new[] { expectedFirst, expectedSecond }, archetypes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ChunkView_RejectsInvalidatedCountAndSpans(bool disposeArchetype)
        {
            using var world = new World("ChunkViewLifetime");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position), typeof(RelActiveComponent));
            var info = em.GetEntityInfoRef(entity.Id);
            var chunk = new ArchetypeChunk(info.Archetype.ChunkList[info.ChunkIndex]);
            Assert.Equal(1, chunk.Count);
            Assert.Equal(chunk.Count, chunk.GetComponentDataSpan<Position>().Length);
            Assert.Equal(chunk.Count, chunk.GetComponentReadOnlyDataSpan<Position>().Length);
            Assert.Equal(chunk.Count, chunk.GetEntitySpan().Length);

            if (disposeArchetype) info.Archetype.Dispose();
            else em.NewEntity(typeof(Position));

            Assert.ThrowsAny<InvalidOperationException>(() => { _ = chunk.Count; });
            Assert.ThrowsAny<InvalidOperationException>(() => { chunk.GetComponentDataSpan<Position>(); });
            Assert.ThrowsAny<InvalidOperationException>(() => { chunk.GetComponentReadOnlyDataSpan<Position>(); });
            Assert.ThrowsAny<InvalidOperationException>(() => { chunk.GetEntitySpan(); });
            Assert.ThrowsAny<InvalidOperationException>(() => { chunk.GetEnabledMask<RelActiveComponent>(); });
        }

        [Fact]
        public void Collection_UsesTheCallingThreadsQuery()
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var world = new World("ThreadCollection" + Guid.NewGuid().ToString("N"));
                    world.EntityManager.NewEntity(typeof(Position));
                    Assert.Single(ChunkJobCollector.CollectMatchingChunks(world.EntityManager,
                        new QueryBuilder().WithAll<Position>(), out _));
                }
                catch (Exception ex) { error = ex; }
            });
            thread.Start();
            thread.Join();
            Assert.Null(error);
        }

        [Fact]
        public void AsyncChunkJobs_UseTheirOwnQueryResult()
        {
            TestBackend.EnsureInitialized();

            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;   // 两个 archetype 各 1 个 chunk（count 是 **chunk 数**，不是实体数）
            try
            {
                using var world = new World("Alias" + Guid.NewGuid().ToString("N"));
                World.DefaultWorld = world;
                var em = world.EntityManager;

                // archetype1 = Position（8 个实体，1 chunk）
                for (int i = 0; i < 8; i++) em.NewEntity(typeof(Position));
                // archetype2 = Position + Velocity（3 个实体，1 chunk）
                for (int i = 0; i < 3; i++) em.NewEntity(typeof(Position), typeof(Velocity));

                var chunksA = ChunkJobCollector.CollectMatchingChunks(em,
                    new QueryBuilder().WithAll<Position>().WithNone<Velocity>(), out _);
                var archetypeA0 = Assert.Single(chunksA).Archetype;
                var chunksB = ChunkJobCollector.CollectMatchingChunks(em, new QueryBuilder().WithAll<Position, Velocity>(), out _);
                Assert.NotSame(archetypeA0, Assert.Single(chunksB).Archetype);
                Assert.Same(archetypeA0, chunksA[0].Archetype);

                AliasProbeJobA.Count = 0;
                AliasProbeJobB.Count = 0;
                var handleA = new AliasProbeJobA().Schedule(new QueryBuilder().WithAll<Position>().WithNone<Velocity>());
                var handleB = new AliasProbeJobB().Schedule(new QueryBuilder().WithAll<Position, Velocity>());
                handleA.Complete();
                handleB.Complete();
                Assert.Equal(8, AliasProbeJobA.Count);
                Assert.Equal(3, AliasProbeJobB.Count);
            }
            finally
            {
                Archetype.ChunkCapacityOverride = savedCapacity;
            }
        }

        [Fact]
        public void CollectMatchingChunks_ReturnsTheChunksAndArchetypesForManagedScheduling()
        {
            TestBackend.EnsureInitialized();

            using var world = new World("NoPayload" + Guid.NewGuid().ToString("N"));
            World.DefaultWorld = world;
            var em = world.EntityManager;
            em.NewEntity(typeof(Position));

            var chunks = ChunkJobCollector.CollectMatchingChunks(em, new QueryBuilder().WithAll<Position>(), out var archetypes);
            Assert.Same(Assert.Single(archetypes), Assert.Single(chunks).Archetype);
        }
    }
}
