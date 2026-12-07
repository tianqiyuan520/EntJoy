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
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ChangedFilter_UsesCurrentColumnsAndGeneration(bool schedule)
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ColumnChangedSchedule" + Guid.NewGuid().ToString("N"));
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(ChgPos), typeof(ChgVel));
            em.Set(entity, new ChgPos { X = 1 });
            em.Set(entity, new ChgVel { X = 1 });
            em.ClearAllChangedBitMasks();

            em.Set(entity, new ChgVel { X = 2 });
            Assert.Equal(0, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgPos>()));
            int generation = checked((int)em.ChangeVersion);
            Assert.Equal(1, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().ChangedSince(generation)));
            Assert.Equal(0, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().ChangedSince(generation + 1)));

            em.ClearAllChangedBitMasks();
            em.Set(entity, new ChgPos { X = 2 });
            Assert.Equal(1, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgPos>()));
            Assert.Equal(1, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged()));
            Assert.Equal(0, Run(new QueryBuilder().WithAll<ChgPos, ChgVel>().WithChanged<ChgVel>()));
            Assert.Equal(1, world.QueryCacheCount);
            Assert.Null(em.ScheduleCaches);

            int Run(QueryBuilder query)
            {
                ColumnScheduleProbeJob.Count = 0;
                var job = new ColumnScheduleProbeJob();
                if (schedule) job.Schedule(query, world).Complete();
                else job.Run(query, world);
                return ColumnScheduleProbeJob.Count;
            }
        }
    }
}
