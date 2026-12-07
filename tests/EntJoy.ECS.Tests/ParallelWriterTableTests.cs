using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// ParallelWriter 的值里存的是 writer 表内的地址。表一旦发放过 writer 就冻结：
    /// 再扩容会释放旧表，已发放的 writer 会写进已释放内存。契约要求"扩容只发生在发放之前"。
    /// </summary>
    public class ParallelWriterTableTests
    {
        [Fact]
        public void GrowAfterWriterIssued_IsRejected_AndIssuedWriterStillWorks()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("WriterTableFrozen");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));

            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);

            Assert.Throws<InvalidOperationException>(() => ecb.EnsureParallelWriters(2));

            // 拒绝扩容后，已发放的 writer 仍指向原表：记录与回放都正常。
            writer.SetComponent(entity, new Position { X = 9f });
            ecb.PlaybackParallel(em);
            Assert.Equal(9f, em.GetComponent<Position>(entity).X);
        }

        [Fact]
        public void GrowBeforeWriterIssued_IsAllowed()
        {
            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            ecb.EnsureParallelWriters(4);
            Assert.Equal(4, ecb.ParallelWriterCount);
        }
    }
}
