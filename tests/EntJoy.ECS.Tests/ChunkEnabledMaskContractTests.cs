using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 掩码契约：<see cref="ChunkEnabledMask"/> 要么"有过滤"（位图逐实体判定），要么"无过滤"（整块都参与）。
    /// 两者不能用同一个数值同时表达——无过滤时 <c>TryGetNextRange</c> 必须给出覆盖整块的一个区间，
    /// 否则只用区间遍历写法的 job 在无过滤查询下会静默一个实体都不执行。
    /// </summary>
    public class ChunkEnabledMaskContractTests
    {
        private struct RangeJob : IJobChunk
        {
            public static int EntitiesSeen;

            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
            {
                int start = 0;
                while (mask.TryGetNextRange(ref start, out int rangeStart, out int rangeEnd))
                    EntitiesSeen += rangeEnd - rangeStart;
            }
        }

        [Fact]
        public void UnfilteredQuery_RangeTraversal_CoversEveryEntity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("MaskUnfiltered");
            var em = world.EntityManager;
            em.CreateEntities(10, typeof(Position));

            RangeJob.EntitiesSeen = 0;
            var job = new RangeJob();
            job.Schedule(new QueryBuilder().WithAll<Position>(), world).Complete();

            Assert.Equal(10, RangeJob.EntitiesSeen);
        }

        [Fact]
        public void FilteredQuery_RangeTraversal_CountsOnlyEnabledEntities()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("MaskFiltered");
            var em = world.EntityManager;
            var entities = em.CreateEntities(4, typeof(Position), typeof(ChunkFilterFlag));
            em.SetComponentEnabled<ChunkFilterFlag>(entities[1], false);
            em.SetComponentEnabled<ChunkFilterFlag>(entities[3], false);

            RangeJob.EntitiesSeen = 0;
            var job = new RangeJob();
            job.Schedule(new QueryBuilder().WithAll<Position>().WithEnabled<ChunkFilterFlag>(), world).Complete();

            Assert.Equal(2, RangeJob.EntitiesSeen);
        }
    }
}
