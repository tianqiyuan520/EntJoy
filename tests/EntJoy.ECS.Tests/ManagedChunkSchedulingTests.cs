using System;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 纯 C# chunk job 的执行结果与后端无关：有没有原生库都必须访问每个 chunk、每个实体一次。
    /// 调度器由后端决定，但执行体与覆盖范围不该改变。
    /// </summary>
    public class ManagedChunkSchedulingTests
    {
        private struct CountChunksJob : IJobChunk
        {
            public static int Chunks;
            public static int Entities;

            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            {
                Chunks++;
                Entities += chunk.Count;
            }
        }

        [Fact]
        public void ChunkJob_VisitsEveryChunkAndEntity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ManagedChunkScheduling");
            World.DefaultWorld = world;
            ref EntityManager em = ref world.EntityManager;
            for (int i = 0; i < 8; i++) em.NewEntity(typeof(Position));

            CountChunksJob.Chunks = 0;
            CountChunksJob.Entities = 0;
            var job = new CountChunksJob();
            job.Schedule(new QueryBuilder().WithAll<Position>(), world).Complete();

            Assert.Equal(8, CountChunksJob.Entities);
            Assert.True(CountChunksJob.Chunks > 0);
        }
    }
}
