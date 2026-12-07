using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    // ECB 回放把连续的同类 Add/RemoveComponent 合并成一次批量搬移，
    // 因此单条命令的路径不再是唯一路径：批量路径必须和逐条回放等价。
    public class DeferredCommandBufferBatchPlaybackTests
    {
        private struct BatchTag : IComponentData { public int Value; }
        private struct BatchOther : IComponentData { public int Value; }
        private struct ByteTag : IComponentData { public byte Value; }

        private static Entity New(EntityManager manager) => manager.NewEntity(typeof(Position));

        [Fact]
        public void ConsecutiveAddComponent_AppliesEveryValue()
        {
            using var world = new World("EcbBatchAdd");
            var em = world.EntityManager;
            var entities = new[] { New(em), New(em), New(em) };

            using var ecb = new DeferredCommandBuffer();
            for (int i = 0; i < entities.Length; i++)
                ecb.AddComponent(entities[i], new BatchTag { Value = 10 + i });

            ecb.Playback(em);

            for (int i = 0; i < entities.Length; i++)
                Assert.Equal(10 + i, em.GetComponentReadOnly<BatchTag>(entities[i]).Value);
        }

        [Fact]
        public void BytePayloadCanPrecedeWideComponentsAndRelationshipCommands()
        {
            using var world = new World("EcbUnalignedCommands");
            var manager = world.EntityManager;
            var source = New(manager);
            var target = New(manager);
            using var commands = new DeferredCommandBuffer();
            commands.AddComponent(source, new ByteTag { Value = 19 });
            commands.AddComponent(source, new LifecycleRelation { Target = RelationSlot.From(target), Data = 123 });
            commands.RemoveComponent<Position>(source);
            commands.Playback(manager);

            Assert.Equal((byte)19, manager.GetComponentReadOnly<ByteTag>(source).Value);
            Assert.Equal(123, manager.GetComponentReadOnly<LifecycleRelation>(source).Data);
            Assert.Equal(target, manager.GetRelationship<LifecycleRelation>(source));
            Assert.Equal(new[] { source }, manager.GetRelationsOf<LifecycleRelation>(target));
        }

        // 关系列必须走关系入口：批量路径漏掉就会丢反向索引，查询侧看不到这条关系。
        [Fact]
        public void ConsecutiveAddComponent_RelationKeepsReverseIndex()
        {
            using var world = new World("EcbBatchAddRelation");
            var em = world.EntityManager;
            var sources = new[] { New(em), New(em), New(em) };
            var targets = new[] { New(em), New(em), New(em) };

            using var ecb = new DeferredCommandBuffer();
            for (int i = 0; i < sources.Length; i++)
                ecb.AddComponent(sources[i], new LifecycleRelation { Target = RelationSlot.From(targets[i]), Data = 30 + i });

            ecb.Playback(em);

            for (int i = 0; i < sources.Length; i++)
            {
                Assert.Equal(targets[i], em.GetRelationship<LifecycleRelation>(sources[i]));
                Assert.Equal(30 + i, em.GetComponentReadOnly<LifecycleRelation>(sources[i]).Data);
                Assert.Equal(new[] { sources[i] }, em.GetRelationsOf<LifecycleRelation>(targets[i]));
            }
        }

        [Fact]
        public void ConsecutiveRemoveComponent_RelationClearsReverseIndex()
        {
            using var world = new World("EcbBatchRemoveRelation");
            var em = world.EntityManager;
            var sources = new[] { New(em), New(em), New(em) };
            var targets = new[] { New(em), New(em), New(em) };
            for (int i = 0; i < sources.Length; i++)
                em.AddComponent(sources[i], new LifecycleRelation { Target = RelationSlot.From(targets[i]), Data = i });

            using var ecb = new DeferredCommandBuffer();
            for (int i = 0; i < sources.Length; i++) ecb.RemoveComponent<LifecycleRelation>(sources[i]);

            ecb.Playback(em);

            for (int i = 0; i < sources.Length; i++)
            {
                Assert.False(em.GetEntityInfoRef(sources[i].Id).Archetype.Has(typeof(LifecycleRelation)));
                Assert.Empty(em.GetRelationsOf<LifecycleRelation>(targets[i]));
            }
        }

        // 段边界只看“连续 + 同类型”：中间插入另一类型必须断开成两段，两段都要落地。
        [Fact]
        public void InterleavedTypes_SplitRunsWithoutLosingCommands()
        {
            using var world = new World("EcbBatchInterleaved");
            var em = world.EntityManager;
            var entities = new[] { New(em), New(em), New(em), New(em) };

            using var ecb = new DeferredCommandBuffer();
            ecb.AddComponent(entities[0], new BatchTag { Value = 1 });
            ecb.AddComponent(entities[1], new BatchTag { Value = 2 });
            ecb.AddComponent(entities[2], new BatchOther { Value = 3 });
            ecb.AddComponent(entities[3], new BatchTag { Value = 4 });

            ecb.Playback(em);

            Assert.Equal(1, em.GetComponentReadOnly<BatchTag>(entities[0]).Value);
            Assert.Equal(2, em.GetComponentReadOnly<BatchTag>(entities[1]).Value);
            Assert.Equal(3, em.GetComponentReadOnly<BatchOther>(entities[2]).Value);
            Assert.Equal(4, em.GetComponentReadOnly<BatchTag>(entities[3]).Value);
        }

        // 批量段内失败时，报告的下标必须是失败的那一条，而不是整段的起点。
        [Fact]
        public void FailingCommandInsideBatch_ReportsTheExactIndex()
        {
            using var world = new World("EcbBatchFailure");
            var em = world.EntityManager;
            var entities = new[] { New(em), New(em), New(em) };

            using var ecb = new DeferredCommandBuffer();
            for (int i = 0; i < entities.Length; i++)
                ecb.AddComponent(entities[i], new BatchTag { Value = i });

            em.DestroyEntity(entities[1]);

            var error = Assert.Throws<CommandPlaybackException>(() => ecb.Playback(em));
            Assert.Equal(1, error.CommandIndex);
            Assert.Equal(1, error.UnexecutedCommandCount);
        }
    }
}
