using System;
using System.Linq;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// Chunk 是 24 字节的值 + 裸内存指针。从查询拿到副本后，若中间发生块内存回收（清空 Archetype、
    /// 压缩、销毁），副本必须拒绝访问，而不是继续读写已归还的 slab。
    /// </summary>
    public class ChunkViewLifetimeTests
    {
        [Fact]
        public void ChunkCopyAfterArchetypeCleared_ThrowsInsteadOfReadingFreedMemory()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkViewLifetime");
            var em = world.EntityManager;
            em.CreateEntities(8, typeof(Position));

            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
            var chunk = query.Chunks[0];
            Assert.Equal(8, chunk.EntityCount);

            em.DestroyAllInArchetype(chunk.Archetype);

            Assert.Throws<ObjectDisposedException>(() => chunk.GetComponentArrayPointer(0));
            Assert.Throws<ObjectDisposedException>(() => chunk.GetEntityPointer());
        }

        [Fact]
        public void QueryViews_CannotBeCastBackToMutableLists()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkViewCast");
            var em = world.EntityManager;
            em.CreateEntities(2, typeof(Position));

            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
            Assert.False(query.Chunks is System.Collections.Generic.List<Chunk>);
            Assert.False(query.MatchingArchetypes is System.Collections.Generic.List<Archetype>);
        }

        [Fact]
        public void EveryPublicAccessor_RejectsRetainedCopyAfterRelease()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkViewAllAccessors");
            var em = world.EntityManager;
            em.CreateEntities(4, typeof(Position));
            var chunk = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>()).Chunks[0];

            em.DestroyAllInArchetype(chunk.Archetype);

            // 逐个入口验证：漏掉任何一个，旧副本就能读写已归还的 slab。
            Assert.Throws<ObjectDisposedException>(() => chunk.HasAnyEntityChanged());
            Assert.Throws<ObjectDisposedException>(() => chunk.MarkEntityChanged(0));
            Assert.Throws<ObjectDisposedException>(() => chunk.IsEntityChanged(0));
            Assert.Throws<ObjectDisposedException>(() => chunk.MarkColumnChanged(0));
            Assert.Throws<ObjectDisposedException>(() => chunk.HasColumnChanged(0));
            Assert.Throws<ObjectDisposedException>(() => chunk.ClearChangedBitMask());
            Assert.Throws<ObjectDisposedException>(() => chunk.GetSharedValuePointer(0));
        }

        [Fact]
        public void ZeroValueChunk_RejectsAccessInsteadOfDereferencingNull()
        {
            Chunk empty = default;
            Assert.Throws<ObjectDisposedException>(() => empty.HasAnyEntityChanged());
        }

        [Fact]
        public void SurvivingChunkCopy_StaysUsableWhenAnotherBlockIsCompacted()
        {
            TestBackend.EnsureInitialized();
            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var world = new World("ChunkViewSurvivor");
                var em = world.EntityManager;
                var entities = em.CreateEntities(128, typeof(Position));
                var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
                Assert.Equal(2, query.Chunks.Count);

                var survivor = query.Chunks[1];
                for (int i = 0; i < 64; i++) em.DestroyEntity(entities[i]);   // 第一块清空
                em.CompactChunks();

                // 另一块被回收不影响这一块的副本：租约是逐块的，不是整个 Archetype 的代次。
                Assert.NotEqual(nint.Zero, survivor.GetEntityPointer());
            }
            finally { Archetype.ChunkCapacityOverride = savedCapacity; }
        }

        [Fact]
        public void LiveChunkCopy_StaysUsableAcrossStructuralChange()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkViewLive");
            var em = world.EntityManager;
            var entities = em.CreateEntities(4, typeof(Position));

            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
            var chunk = query.Chunks[0];

            // 结构变更但块内存没被回收：副本继续可用（swap-pop 之后重新取列指针仍然有效）。
            em.DestroyEntity(entities[0]);

            Assert.NotEqual(nint.Zero, chunk.GetComponentArrayPointer(0));
        }
    }
}
