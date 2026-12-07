using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 存储层不变式：布局算术不许回绕、复用槽位不继承上一任的变更标记、
    /// 复用实体 id 的定位表版本必须与托管表同步、销毁后的原型拒绝再分配。
    /// </summary>
    public unsafe class ChunkStorageInvariantTests
    {
        // 64 × 32 MiB 超过 32 位偏移：布局必须显式报错，而不是回绕成负偏移。
        private struct HugeComponent
        {
            public fixed byte Data[32 * 1024 * 1024];
        }

        [Fact]
        public void OversizedComponent_ThrowsInsteadOfOverflowingChunkOffsets()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HugeComponentLayout");
            var ex = Assert.ThrowsAny<Exception>(() => world.EntityManager.CreateEntities(1, typeof(HugeComponent)));
            Assert.Contains("chunk offset", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RecycledSlot_DoesNotInheritChangedBitFromDestroyedEntity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("RecycledSlotChangedBit");
            var em = world.EntityManager;
            var entities = em.CreateEntities(2, typeof(Position));
            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
            var chunk = query.Chunks[0];

            chunk.MarkEntityChanged(1);
            Assert.True(chunk.IsEntityChanged(1));

            em.DestroyEntity(entities[1]);
            em.CreateEntities(1, typeof(Position));

            // 新实体复用槽位 1：它没有被写过，不能凭空带"本帧已修改"。
            Assert.False(chunk.IsEntityChanged(1));
        }

        [Fact]
        public void RecycledEntityId_WithSharedValue_IsWritableThroughParallelWriter()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("RecycledIdLocateVersion");
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(Position), typeof(TagShared));
            em.DestroyEntity(first);

            // 同一个 id 被回收：version 递增，定位表版本必须跟着走，否则并行写入按旧版本被丢弃。
            var second = em.NewEntity(typeof(Position), typeof(TagShared));

            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            writer.SetComponent(second, new Position { X = 7f });
            ecb.PlaybackParallel(em);

            Assert.Equal(7f, em.GetComponent<Position>(second).X);
        }

        [Fact]
        public void DisposedArchetype_RejectsNewEntities()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DisposedArchetype");
            var em = world.EntityManager;
            var entities = em.CreateEntities(1, typeof(Position));
            var archetype = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>()).Chunks[0].Archetype;

            archetype.Dispose();

            Assert.Throws<ObjectDisposedException>(() => archetype.AddEntity(entities[0], out _, out _));
        }

        // 删除块内最后一个实体不搬槽位：变更位若留在原位，下一次扫描会把整块当成"本帧有改动"。
        [Fact]
        public void DestroyingLastSlot_ClearsItsChangedBit()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("LastSlotChangedBit");
            var em = world.EntityManager;
            var entities = em.CreateEntities(1, typeof(Position));
            var chunk = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>()).Chunks[0];

            chunk.MarkEntityChanged(0);
            Assert.True(chunk.IsEntityChanged(0));

            em.DestroyEntity(entities[0]);

            Assert.False(chunk.IsEntityChanged(0));
            Assert.False(chunk.HasAnyEntityChanged());
        }

        // 组件 Dispose 抛异常时，结构变更必须完成：实体不能同时留在新旧两个原型里。
        [Fact]
        public void ComponentDisposeThrow_DoesNotLeaveEntityInTwoArchetypes()
        {
            TestBackend.EnsureInitialized();
            Exploding.Armed = true;
            var world = new World("DisposeThrowStructural");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Exploding), typeof(Position));
            int before = em.EntityCount;

            // 触发旧原型移除（把实体搬到新原型），旧原型的 Exploding 会被析构并抛异常。
            em.AddComponent(entity, new Velocity());

            Assert.Equal(before, em.EntityCount);
            var arch = em.GetEntityInfoRef(entity.Id).Archetype;
            Assert.True(arch.HasComponent(ComponentTypeManager.GetComponentType<Velocity>()));
            Assert.True(arch.HasComponent(ComponentTypeManager.GetComponentType<Exploding>()));

            int matches = 0;
            foreach (var chunk in world.Query<Exploding, Velocity>()) matches += chunk.Count;
            Assert.Equal(1, matches);   // 同一实体只出现一次

            Exploding.Armed = false;    // 收尾销毁不再触发同一个异常
            world.Dispose();
        }

        public struct Exploding : IComponentData, IDisposable
        {
            public static bool Armed = true;
            public void Dispose()
            {
                if (Armed) throw new InvalidOperationException("component-dispose-boom");
            }
        }

        private struct TagShared : ISharedComponentData
        {
            public int Value;
        }
    }
}
