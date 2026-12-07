using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct MarkPos : IComponentData { public int X; }
    public struct MarkVel : IComponentData { public int X; }

    /// <summary>
    /// IJobEntity 写 `ref` 组件后，该列必须被标记为已变更（块级），
    /// 否则 `WithChanged&lt;T&gt;()` 看不到这次写入。
    /// </summary>
    public class JobEntityChangeMarkTests
    {
        public struct BumpJob : IJobEntity
        {
            public void Execute(ref MarkPos pos) => pos.X += 1;
        }

        [Fact]
        public void WritingRefComponent_MarksThatColumnOnly()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("JobEntityChangeMark");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(MarkPos), typeof(MarkVel));
            em.Set(e, new MarkPos { X = 0 });
            em.Set(e, new MarkVel { X = 0 });
            em.ClearAllChangedBitMasks();

            new BumpJob().Schedule(new QueryBuilder().WithAll<MarkPos>().WithAll<MarkVel>(), world).Complete();

            Assert.Equal(1, CountVisited(world.Query<MarkPos, MarkVel>().WithChanged<MarkPos>()));
            Assert.Equal(0, CountVisited(world.Query<MarkPos, MarkVel>().WithChanged<MarkVel>()));
        }

        [Fact]
        public void ReadOnlyComponent_IsNotMarked()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("JobEntityChangeMarkReadOnly");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(MarkPos), typeof(MarkVel));
            em.Set(e, new MarkPos { X = 0 });
            em.Set(e, new MarkVel { X = 0 });
            em.ClearAllChangedBitMasks();

            new ReadOnlyJob().Schedule(new QueryBuilder().WithAll<MarkPos>().WithAll<MarkVel>(), world).Complete();

            Assert.Equal(0, CountVisited(world.Query<MarkPos, MarkVel>().WithChanged<MarkPos>()));
            Assert.Equal(0, CountVisited(world.Query<MarkPos, MarkVel>().WithChanged<MarkVel>()));
        }

        public struct ReadOnlyJob : IJobEntity
        {
            public void Execute(in MarkPos pos) { _ = pos.X; }
        }


        [Fact]
        public void Run_WritingRefComponent_MarksColumn()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("JobEntityChangeMarkRun");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            Entity e = em.NewEntity(typeof(MarkPos), typeof(MarkVel));
            em.Set(e, new MarkPos { X = 0 });
            em.Set(e, new MarkVel { X = 0 });
            em.ClearAllChangedBitMasks();

            new BumpJob().Run(new QueryBuilder().WithAll<MarkPos>().WithAll<MarkVel>(), world);

            Assert.Equal(1, CountVisited(world.Query<MarkPos, MarkVel>().WithChanged<MarkPos>()));
        }
        private static int CountVisited(QuerySelection<MarkPos, MarkVel> query)
        {
            int visited = 0;
            foreach (var chunk in query) visited += chunk.ReadOnlySpan<MarkPos>().Length;
            return visited;
        }
    }
}
