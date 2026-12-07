using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 实体体被内联进适配器执行，因此 job 自身字段的读写落在适配器的那份副本上：
    /// 同一次调度内跨实体共享，调度结束后不回传调用方的结构体。
    /// </summary>
    public class JobEntityFieldIsolationTests
    {
        public struct SeqTag : IComponentData
        {
            public int Value;
        }

        public struct CounterJob : IJobEntity
        {
            public int Seen;

            public void Execute(Entity entity, ref SeqTag tag)
            {
                tag.Value = Seen;
                Seen++;
            }
        }

        [Fact]
        public void SelfFieldMutations_AreSharedWithinSchedule_AndNotReturnedToCaller()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("JobEntityFieldIsolation");
            World.DefaultWorld = world;
            ref EntityManager entityManager = ref world.EntityManager;
            const int count = 8;
            for (int i = 0; i < count; i++) entityManager.NewEntity(typeof(SeqTag));

            var job = new CounterJob();
            job.Schedule(new QueryBuilder().WithAll<SeqTag>(), world).Complete();

            Assert.Equal(0, job.Seen);

            int expected = 0;
            foreach (var chunk in world.QueryChunks<SeqTag>())
            {
                Span<SeqTag> tags = chunk.GetSpan0();
                for (int i = 0; i < tags.Length; i++)
                {
                    Assert.Equal(expected, tags[i].Value);
                    expected++;
                }
            }
            Assert.Equal(count, expected);
        }
    }
}
