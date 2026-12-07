using System.Linq;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 空 Chunk 不参与分发：清空后的 Archetype 仍保留它的 Chunk（回收交给 CompactChunks），
    /// 但它没有实体可执行，调度一次都不应调用 <c>Execute</c>——契约是"每个非空物理 Chunk 调用一次"。
    /// </summary>
    public class EmptyChunkDispatchTests
    {
        private struct CountingJob : IJobChunk
        {
            public static int Invocations;
            public static int EntitiesSeen;

            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            {
                Invocations++;
                EntitiesSeen += chunk.Count;
            }
        }

        [Fact]
        public void EmptiedArchetype_IsNotDispatched()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("EmptyChunkDispatch");
            var em = world.EntityManager;
            em.CreateEntities(8, typeof(Position));
            var archetype = em.GetAllArchetypes().Single(ContainsPosition);
            archetype.ClearAllEntities();

            CountingJob.Invocations = 0;
            CountingJob.EntitiesSeen = 0;
            var job = new CountingJob();
            job.Schedule(new QueryBuilder().WithAll<Position>(), world).Complete();

            Assert.Equal(0, CountingJob.Invocations);
            Assert.Equal(0, CountingJob.EntitiesSeen);
        }

        private static bool ContainsPosition(Archetype archetype)
        {
            var types = archetype.Types;
            for (int i = 0; i < types.Length; i++)
                if (types[i].Type == typeof(Position)) return true;
            return false;
        }
    }
}
