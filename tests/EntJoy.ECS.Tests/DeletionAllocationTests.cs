using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 销毁一个被引用的目标属于结构操作：稳态不应产生托管分配。
    /// 这里覆盖"每次销毁都有一条入边、source 存活到下一轮"的真实用法。
    /// </summary>
    public class DeletionAllocationTests
    {
        [Fact]
        public void DestroyingReferencedTargets_DoesNotAllocate()
        {
            using var world = new World("DeletionAllocations");
            var em = world.EntityManager;
            const int batch = 64;
            var sources = new Entity[batch];
            var targets = new Entity[batch];

            void Populate()
            {
                for (int i = 0; i < batch; i++) sources[i] = em.NewEntity(typeof(NonCascadeRef));
                for (int i = 0; i < batch; i++) targets[i] = em.NewEntity(typeof(Position));
                for (int i = 0; i < batch; i++) em.AddRelationship<NonCascadeRef>(sources[i], targets[i]);
            }

            // 预热：让索引、chunk 与复用暂存的容量先长到位。
            for (int round = 0; round < 4; round++)
            {
                Populate();
                for (int i = 0; i < batch; i++) em.DestroyEntity(targets[i]);
                for (int i = 0; i < batch; i++) em.DestroyEntity(sources[i]);
            }

            Populate();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < batch; i++) em.DestroyEntity(targets[i]);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0, allocated);
            Assert.Equal(0, em.VerifyLocateTable(out _));
            var relationType = ComponentTypeManager.GetComponentType<NonCascadeRef>();
            for (int i = 0; i < batch; i++)
                Assert.False(em.GetEntityInfoRef(sources[i].Id).Archetype.Has(relationType));
        }
    }
}
