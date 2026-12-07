using System;
using System.Collections.Generic;
using System.Linq;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct ManagedMeshInfo : ISharedComponentData
    {
        public string Name;
        public int Id;
    }

    public class ManagedSharedObserverTests
    {
        private static readonly ComponentType[] MeshPos = { typeof(MeshAsset), typeof(Position) };

        [Fact]
        public void ManagedSharedLifecycle_ReportsActualStoredReferences()
        {
            using var world = new World("ManagedSharedObserver");
            var em = world.EntityManager;
            var added = new List<(Entity[] Entities, string[] Names)>();
            var set = new List<(Entity[] Entities, string[] Names)>();
            var removed = new List<(Entity[] Entities, string[] Names)>();
            var destroyed = new List<(Entity[] Entities, string[] Names)>();

            static (Entity[] Entities, string[] Names) Capture(ReadOnlySpan<Entity> entities, ReadOnlySpan<MeshAsset> values)
            {
                var names = new string[values.Length];
                for (int i = 0; i < values.Length; i++) names[i] = values[i]?.Name;
                return (entities.ToArray(), names);
            }

            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Added, (entities, values) => added.Add(Capture(entities, values)));
            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Set, (entities, values) => set.Add(Capture(entities, values)));
            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Removed, (entities, values) => removed.Add(Capture(entities, values)));
            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Destroyed, (entities, values) => destroyed.Add(Capture(entities, values)));

            var defaultEntity = em.NewEntity(MeshPos);
            var valueA = new MeshAsset("A");
            var entity = em.NewEntity(MeshPos, (typeof(MeshAsset), (object)valueA));

            Assert.Contains(added, item => item.Entities.SequenceEqual(new[] { defaultEntity }) && item.Names.SequenceEqual(new string[] { null }));
            Assert.Contains(added, item => item.Entities.SequenceEqual(new[] { entity }) && item.Names.SequenceEqual(new[] { "A" }));
            var clone = Assert.Single(em.CloneEntities(new[] { entity }));
            Assert.Equal("A", em.GetSharedComponent<MeshAsset>(clone).Name);
            Assert.Contains(added, item => item.Entities.SequenceEqual(new[] { clone }) && item.Names.SequenceEqual(new[] { "A" }));

            em.SetSharedComponent(entity, new MeshAsset("B"));
            Assert.Equal(new[] { "B" }, set[^1].Names);
            em.SetSharedComponent<MeshAsset>(entity, null);
            Assert.Equal(new string[] { null }, set[^1].Names);
            Assert.Null(em.GetSharedComponent<MeshAsset>(entity));

            em.DestroyEntity(entity);
            Assert.Equal(new string[] { null }, destroyed[^1].Names);
            Assert.DoesNotContain(removed, item => item.Entities.Contains(entity));

            em.RemoveComponentRaw(defaultEntity, typeof(MeshAsset));
            Assert.Equal(new string[] { null }, removed[^1].Names);
            Assert.Contains(removed, item => item.Entities.SequenceEqual(new[] { defaultEntity }));
        }

        [Fact]
        public unsafe void ManagedSharedStructWithReference_AndBatchDestroy_AreObserved()
        {
            using var world = new World("ManagedSharedStructObserver");
            var em = world.EntityManager;
            var added = new List<(Entity[] Entities, string[] Names)>();
            var destroyed = new List<(Entity[] Entities, string[] Names)>();
            ComponentType[] types = { typeof(ManagedMeshInfo) };

            world.AddManagedSharedObserver<ManagedMeshInfo>(ObserverEvents.Added, (entities, values) =>
            {
                var names = new string[values.Length];
                for (int i = 0; i < values.Length; i++) names[i] = values[i].Name;
                added.Add((entities.ToArray(), names));
            });
            world.AddManagedSharedObserver<ManagedMeshInfo>(ObserverEvents.Destroyed, (entities, values) =>
            {
                var names = new string[values.Length];
                for (int i = 0; i < values.Length; i++) names[i] = values[i].Name;
                destroyed.Add((entities.ToArray(), names));
            });

            var a = em.NewEntity(types, (typeof(ManagedMeshInfo), new ManagedMeshInfo { Name = "A", Id = 1 }));
            var b = em.NewEntity(types, (typeof(ManagedMeshInfo), new ManagedMeshInfo { Name = "B", Id = 2 }));
            Assert.Contains(added, item => item.Entities.SequenceEqual(new[] { a }) && item.Names.SequenceEqual(new[] { "A" }));
            Assert.Contains(added, item => item.Entities.SequenceEqual(new[] { b }) && item.Names.SequenceEqual(new[] { "B" }));

            var batch = stackalloc Entity[2];
            batch[0] = a;
            batch[1] = b;
            Assert.Equal(2, em.DestroyEntities(batch, 2));
            Assert.Equal(new[] { "A", "B" }, destroyed.SelectMany(item => item.Names).OrderBy(n => n).ToArray());
        }

        [Fact]
        public void ManagedSharedObserver_ThrowingCallback_DoesNotBlockOtherObserver()
        {
            using var world = new World("ManagedSharedObserverException");
            var em = world.EntityManager;
            var seen = new List<string>();
            int throwsRemaining = 1;
            ComponentType[] types = { typeof(MeshAsset) };
            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Added, (entities, values) =>
            {
                if (throwsRemaining-- > 0) throw new InvalidOperationException("intentional observer failure");
            });
            world.AddManagedSharedObserver<MeshAsset>(ObserverEvents.Added, (entities, values) =>
            {
                foreach (var value in values) seen.Add(value?.Name);
            });

            em.NewEntity(types, (typeof(MeshAsset), new MeshAsset("A")));
            em.NewEntity(types, (typeof(MeshAsset), new MeshAsset("B")));
            Assert.Equal(new[] { "A", "B" }, seen);
        }
    }
}
