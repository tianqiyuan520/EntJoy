using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct GenPos : IComponentData { public int X; }

    /// <summary>
    /// ChangedSince 按变更世代过滤：世代由 ClearAllChangedBitMasks 推进，
    /// 0 是"从未变更"哨兵，因此未写过的块任何世代都匹配不到。
    /// </summary>
    public class ChangedSinceTests
    {
        [Fact]
        public void ChunkWrittenInGeneration_MatchesThatGeneration()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedSinceMatch");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(GenPos));
            em.ClearAllChangedBitMasks();
            ulong generation = em.ChangeVersion;

            em.Set(e, new GenPos { X = 1 });

            Assert.Equal(1, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince((int)generation))));
            Assert.Equal(0, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince((int)generation + 1))));
        }

        [Fact]
        public void ChunkNotWrittenInGeneration_DoesNotMatch()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedSinceMiss");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(GenPos));
            em.Set(e, new GenPos { X = 1 });
            em.ClearAllChangedBitMasks();
            ulong generation = em.ChangeVersion;

            Assert.Equal(0, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince((int)generation))));
        }

        [Fact]
        public void NeverWrittenChunk_DoesNotMatchAnyGeneration()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedSinceNeverWritten");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            em.NewEntity(typeof(GenPos));
            em.ClearAllChangedBitMasks();

            Assert.Equal(0, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince(0))));
        }
        [Fact]
        public void GenerationOrLater_IncludesLaterWrites()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedSinceLater");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(GenPos));
            em.ClearAllChangedBitMasks();
            ulong captured = em.ChangeVersion;

            em.ClearAllChangedBitMasks();
            em.Set(e, new GenPos { X = 2 });

            Assert.Equal(1, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince((int)captured))));
            Assert.Equal(1, CountChunks(world.Query<GenPos>(new QueryBuilder().ChangedSince((int)em.ChangeVersion))));
        }

        [Fact]
        public void NegativeVersion_IsRejected()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedSinceNegative");
            Assert.Throws<ArgumentOutOfRangeException>(() => world.Query<GenPos>(new QueryBuilder().ChangedSince(-1)));
        }

        private static int CountChunks(QuerySelection<GenPos> query)
        {
            int count = 0;
            foreach (var chunk in query) count += chunk.ReadOnlySpan<GenPos>().Length;
            return count;
        }
    }
}
