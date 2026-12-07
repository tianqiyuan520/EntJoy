using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct ChgPos : IComponentData { public int X; }
    public struct ChgVel : IComponentData { public int X; }
    public struct ChgTag : IComponentData { }

    /// <summary>变更过滤是块级过滤：整块里只要有实体被改过，整块都进来（与 DOTS 的 WithChangeFilter 一致）。</summary>
    public class ChangedFilterTests
    {
        [Fact]
        public void Query_WithChangedTyped_FiltersByWrittenColumn()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedColumnFilter");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            em.Set(entity, new ChgPos { X = 1 });
            em.Set(entity, new ChgVel { X = 1 });
            em.ClearAllChangedBitMasks();

            // 只写 ChgVel：按实体过滤仍然命中，按列过滤只有 ChgVel 命中。
            em.Set(entity, new ChgVel { X = 2 });

            Assert.Equal(1, CountVisited(world.Query<ChgPos, ChgVel>().WithChanged()));
            Assert.Equal(0, CountVisited(world.Query<ChgPos, ChgVel>().WithChanged<ChgPos>()));
            Assert.Equal(1, CountVisited(world.Query<ChgPos, ChgVel>().WithChanged<ChgVel>()));

            // 帧末清位：实体位与列位一起清，两条过滤都不再命中。
            em.ClearAllChangedBitMasks();
            Assert.Equal(0, CountVisited(world.Query<ChgPos, ChgVel>().WithChanged()));
            Assert.Equal(0, CountVisited(world.Query<ChgPos, ChgVel>().WithChanged<ChgVel>()));

            static int CountVisited(QuerySelection<ChgPos, ChgVel> query)
            {
                int visited = 0;
                foreach (var chunk in query) visited += chunk.ReadOnlySpan<ChgPos>().Length;
                return visited;
            }
        }

        [Fact]
        public void Query_WithChanged_AndTypedColumns_UsesUnionSemantics()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedColumnUnion");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            em.Set(entity, new ChgVel { X = 1 });
            em.ClearAllChangedBitMasks();
            em.Set(entity, new ChgVel { X = 2 });

            int visited = 0;
            var query = world.Query<ChgPos, ChgVel>().WithChanged<ChgPos>().WithChanged();
            foreach (var chunk in query) visited += chunk.Count;
            Assert.Equal(1, visited);
        }

        [Fact]
        public void Query_WithChanged_YieldsOnlyChunksWithChanges()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedFilter");
            var em = world.EntityManager;
            var changed = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            var clean = em.NewEntity(typeof(ChgPos), typeof(ChgVel), typeof(ChgTag));
            em.Set(changed, new ChgPos { X = 1 });
            em.Set(clean, new ChgPos { X = 2 });
            em.ClearAllChangedBitMasks();
            em.Set(changed, new ChgPos { X = 3 });

            int visited = 0;
            foreach (var chunk in world.Query<ChgPos, ChgVel>().WithChanged())
            {
                var positions = chunk.ReadOnlySpan<ChgPos>();
                for (int i = 0; i < positions.Length; i++)
                {
                    Assert.Equal(3, positions[i].X);
                    visited++;
                }
            }

            Assert.Equal(1, visited);
        }

        [Fact]
        public void Query_WithChanged_YieldsNothingWhenNoChunkIsDirty()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedFilterClean");
            var em = world.EntityManager;
            em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            em.Set(em.NewEntity(typeof(ChgPos), typeof(ChgVel)), new ChgPos { X = 1 });
            em.ClearAllChangedBitMasks();

            int visited = 0;
            foreach (var chunk in world.Query<ChgPos, ChgVel>().WithChanged()) visited += chunk.Count;
            Assert.Equal(0, visited);
        }

        [Fact]
        public void Chunks_WithChanged_YieldsOnlyDirtyChunks()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedFilterChunks");
            var em = world.EntityManager;
            var changed = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            var clean = em.NewEntity(typeof(ChgPos), typeof(ChgVel), typeof(ChgTag));
            em.Set(changed, new ChgPos { X = 1 });
            em.Set(clean, new ChgPos { X = 2 });
            em.ClearAllChangedBitMasks();
            em.Set(changed, new ChgPos { X = 3 });

            int chunks = 0;
            foreach (var chunk in world.Query<ChgPos, ChgVel>().WithChanged())
            {
                var positions = chunk.Span<ChgPos>();
                for (int i = 0; i < chunk.Count; i++) Assert.Equal(3, positions[i].X);
                chunks++;
            }

            Assert.Equal(1, chunks);
        }
    }
}
