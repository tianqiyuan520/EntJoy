using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class AuditFixEcsDisposableObserverTests
    {
        public struct AuditObsDisposable : IComponentData, IDisposable
        {
            public int Value;
            public static int Disposed;
            public void Dispose() => Disposed++;
        }

        public struct AuditGenericDisposable<T> : IComponentData, IDisposable where T : struct
        {
            public int Value;
            public void Dispose() { }
        }

        [Fact]
        public void DisposableComponentDestroyedObserverReceivesZeroedValue()
        {
            ComponentTypeManager.RegisterDisposable<AuditObsDisposable>();
            using var world = new World("audit-disposable-destroyed-observer");
            var em = world.EntityManager;
            int calls = 0;
            int observed = -1;
            em.AddObserver<AuditObsDisposable>(ObserverEvents.Destroyed, (entities, values) =>
            {
                calls++;
                if (values.Length > 0) observed = values[0].Value;
            });
            var entity = em.NewEntity(typeof(AuditObsDisposable));
            em.Set(entity, new AuditObsDisposable { Value = 42 });

            em.DestroyEntity(entity);

            Assert.Equal(1, calls);
            Assert.Equal(0, observed);
        }

        [Fact]
        public void DisposableComponentRemovedObserverReceivesZeroedValue()
        {
            ComponentTypeManager.RegisterDisposable<AuditObsDisposable>();
            using var world = new World("audit-disposable-removed-observer");
            var em = world.EntityManager;
            int calls = 0;
            int observed = -1;
            em.AddObserver<AuditObsDisposable>(ObserverEvents.Removed, (entities, values) =>
            {
                calls++;
                if (values.Length > 0) observed = values[0].Value;
            });
            var entity = em.NewEntity(typeof(AuditObsDisposable));
            em.Set(entity, new AuditObsDisposable { Value = 43 });

            em.RemoveComponent<AuditObsDisposable>(entity);

            Assert.Equal(1, calls);
            Assert.Equal(0, observed);
            Assert.False(em.GetEntityInfoRef(entity.Id).Archetype.HasComponent(
                ComponentTypeManager.GetComponentType<AuditObsDisposable>()));
        }

        [Fact]
        public void ArchetypeSetRawDispatchesSetObserver()
        {
            ComponentTypeManager.RegisterDisposable<AuditObsDisposable>();
            using var world = new World("audit-archetype-setraw-observer");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(AuditObsDisposable));
            em.Set(entity, new AuditObsDisposable { Value = 1 });
            int calls = 0;
            int observed = -1;
            em.AddObserver<AuditObsDisposable>(ObserverEvents.Set, (entities, values) =>
            {
                calls++;
                if (values.Length > 0) observed = values[0].Value;
            });
            ref var info = ref em.GetEntityInfoRef(entity.Id);

            info.Archetype.SetRaw(info.ChunkIndex, info.SlotInChunk, typeof(AuditObsDisposable),
                new AuditObsDisposable { Value = 99 });

            Assert.Equal(1, calls);
            Assert.Equal(99, observed);
        }

        [Fact]
        public void UnregisteredGenericDisposableIsRejectedBeforeEntityCreation()
        {
            using var world = new World("audit-unregistered-disposable");
            var em = world.EntityManager;
            var error = Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(AuditGenericDisposable<int>)));
            Assert.Contains("RegisterDisposable", error.Message);
        }
    }
}
