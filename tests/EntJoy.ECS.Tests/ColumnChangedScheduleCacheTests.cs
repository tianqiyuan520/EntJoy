using System;
using System.Threading;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct ColumnScheduleProbeJob : IJobChunk
    {
        public static int Count;

        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            => Interlocked.Add(ref Count, chunk.Count);
    }

    /// <summary>
    /// 变更过滤读的是帧级位：调度缓存不能跨帧复用，否则前一次（可能为空的）块集合被沿用，
    /// 后续帧新置的位看不到——作业静默跑 0 个实体。
    /// </summary>
    public class ColumnChangedScheduleCacheTests
    {
        [Fact]
        public void ChangedFilter_RebuildsScheduleCacheEachFrame()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ColumnChangedSchedule" + Guid.NewGuid().ToString("N"));
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            em.Set(entity, new ChgPos { X = 1 });
            em.Set(entity, new ChgVel { X = 1 });
            em.ClearAllChangedBitMasks();

            // 帧 1：只写 Vel，按 Pos 的列过滤应跑 0 个实体，并把「0 块」的结果留在缓存里。
            em.Set(entity, new ChgVel { X = 2 });
            Assert.Equal(0, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgPos>()));

            // 帧 2：清位后写 Pos。沿用帧 1 的缓存会仍然跑 0 个。
            em.ClearAllChangedBitMasks();
            em.Set(entity, new ChgPos { X = 2 });
            Assert.Equal(1, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgPos>()));
            Assert.Equal(1, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged()));
            Assert.Equal(0, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgVel>()));
        }

        private static int Run(QueryBuilder query)
        {
            ColumnScheduleProbeJob.Count = 0;
            var handle = new ColumnScheduleProbeJob().Schedule(query);
            handle.Complete();
            return ColumnScheduleProbeJob.Count;
        }
    }
}
