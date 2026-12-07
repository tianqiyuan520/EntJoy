using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 写入路径的变更位不变量：同一份用户代码落到 <c>Set</c>、主线程 ECB 回放、并行 ECB 回放的任一条路径，
    /// 变更位（实体位 + 列位）必须一致。并行回放内部有「按关系键排序」与「按录制序」两条分支，
    /// 分支的选择只由批里是否记录过关系命令决定，因此两条分支都必须置位。
    /// </summary>
    public class PlaybackChangedBitTests
    {
        [Theory]
        [InlineData(false)] // 无关系命令：按录制序回放
        [InlineData(true)]  // 有关系命令：整批按 sortKey 排序回放
        public void ParallelPlayback_SetComponent_MarksWrittenColumn(bool withRelationshipCommand)
        {
            TestBackend.EnsureInitialized();
            using var world = new World("EcbChangedBit");
            var em = world.EntityManager;
            var written = em.NewEntity(typeof(Position));
            // 关系端点放进另一个 Archetype，使它们不与被写实体共用块级变更位。
            var source = em.NewEntity(typeof(Position), typeof(ChgTag));
            var target = em.NewEntity(typeof(Position), typeof(ChgTag));

            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            writer.SetComponent(written, new Position { X = 42 });
            if (withRelationshipCommand)
                writer.SetRelationshipTarget<LifecycleRelation>(1, source, target);
            ecb.PlaybackParallel(em);

            Assert.Equal(42, em.GetComponent<Position>(written).X);
            Assert.Equal(1, CountVisited(world.Query<Position>().WithChanged<Position>()));
        }

        private static int CountVisited(QuerySelection<Position> query)
        {
            int visited = 0;
            foreach (var chunk in query) visited += chunk.ReadOnlySpan<Position>().Length;
            return visited;
        }
    }
}
