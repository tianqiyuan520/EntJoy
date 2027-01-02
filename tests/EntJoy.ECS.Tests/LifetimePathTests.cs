using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct LifetimeOverwriteComponent : IComponentData, IDisposable
    {
        public int Value;
        public static int Disposed;
        public void Dispose() => Disposed++;
    }

    public class LifetimePathTests
    {
        [Fact]
        public void ParallelWriterOverwriteDisposesOldDisposableValue()
        {
            TestBackend.EnsureInitialized();
            LifetimeOverwriteComponent.Disposed = 0;
            using var world = new World("parallel-writer-overwrite");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(LifetimeOverwriteComponent));
            em.Set(entity, new LifetimeOverwriteComponent { Value = 1 });
            LifetimeOverwriteComponent.Disposed = 0;

            using var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            writer.SetComponent(entity, new LifetimeOverwriteComponent { Value = 2 });
            ecb.PlaybackParallel(em);

            Assert.Equal(1, LifetimeOverwriteComponent.Disposed);
            Assert.Equal(2, em.GetComponent<LifetimeOverwriteComponent>(entity).Value);
        }
    }
}
