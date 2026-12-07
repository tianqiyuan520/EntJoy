using System;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 托管回退下同一个 job 必须真的执行：换成托管调度不能变成静默不跑。
    /// </summary>
    public class GeneratedBindingFallbackTests
    {
        private struct CountingJob : IJobChunk
        {
            public static int EntitiesSeen;

            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
            {
                EntitiesSeen += chunk.Count;
            }
        }

        [Fact]
        public void ChunkJob_UnderManagedFallback_RunsEveryEntity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("GeneratedFallbackSchedule");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            em.CreateEntities(12, typeof(Position));

            CountingJob.EntitiesSeen = 0;
            var job = new CountingJob();
            job.Schedule(new QueryBuilder().WithAll<Position>(), world).Complete();

            Assert.Equal(12, CountingJob.EntitiesSeen);
        }
    }
}
