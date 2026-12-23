using System;
using System.Collections.Generic;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class RequiredComponentsTests
    {
        public struct ReqBase : IComponentData { public int Value; }

        [RequireComponent(typeof(ReqBase))]
        public struct ReqFeature : IComponentData { public int Value; }

        public struct ReqExtra : IComponentData { public int Value; }

        [RequireComponent(typeof(ReqFeature), typeof(ReqExtra))]
        public struct ReqComposite : IComponentData { public int Value; }

        [RequireComponent(typeof(ReqCycleA))]
        public struct ReqCycleA : IComponentData { public int Value; }

        public struct ReqCycleB : IComponentData { public int Value; }

        [RequireComponent(typeof(ReqShared))]
        public struct ReqNeedsShared : IComponentData { public int Value; }

        public struct ReqShared : ISharedComponentData { public int Value; }

        [Fact]
        public void CreatingEntityAddsTransitiveRequiredDefaults()
        {
            using var world = new World("required-create");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(ReqComposite));
            Assert.Equal(0, em.GetComponent<ReqBase>(entity).Value);
            Assert.Equal(0, em.GetComponent<ReqFeature>(entity).Value);
            Assert.Equal(0, em.GetComponent<ReqExtra>(entity).Value);
            Assert.Equal(0, em.GetComponent<ReqComposite>(entity).Value);

            em.Set(entity, new ReqComposite { Value = 9 });
            em.Set(entity, new ReqFeature { Value = 5 });
            em.Set(entity, new ReqExtra { Value = 7 });
            Assert.Equal(9, em.GetComponent<ReqComposite>(entity).Value);
            Assert.Equal(5, em.GetComponent<ReqFeature>(entity).Value);
            Assert.Equal(7, em.GetComponent<ReqExtra>(entity).Value);
            Assert.Equal(0, em.GetComponent<ReqBase>(entity).Value);
        }

        [Fact]
        public void ExplicitValuesWinAndAddRuntimeFillsOnlyMissingDependencies()
        {
            using var world = new World("required-values");
            var em = world.EntityManager;
            Entity built = world.Spawn()
                .With(new ReqBase { Value = 42 })
                .With(new ReqFeature { Value = 3 })
                .With(new ReqExtra { Value = 8 })
                .Build();
            Assert.Equal(42, em.GetComponent<ReqBase>(built).Value);
            Assert.Equal(3, em.GetComponent<ReqFeature>(built).Value);
            Assert.Equal(8, em.GetComponent<ReqExtra>(built).Value);

            Entity added = em.NewEntity(Array.Empty<Type>());
            em.AddComponent(added, new ReqFeature { Value = 11 });
            Assert.Equal(11, em.GetComponent<ReqFeature>(added).Value);
            Assert.Equal(0, em.GetComponent<ReqBase>(added).Value);
            em.Set(added, new ReqBase { Value = 77 });
            em.AddComponent(added, new ReqFeature { Value = 12 });
            Assert.Equal(12, em.GetComponent<ReqFeature>(added).Value);
            Assert.Equal(77, em.GetComponent<ReqBase>(added).Value);

            Entity explicitBase = em.NewEntity(typeof(ReqBase));
            em.Set(explicitBase, new ReqBase { Value = 99 });
            em.AddComponent(explicitBase, new ReqFeature { Value = 4 });
            Assert.Equal(99, em.GetComponent<ReqBase>(explicitBase).Value);
            Assert.Equal(4, em.GetComponent<ReqFeature>(explicitBase).Value);

            em.RemoveComponent<ReqFeature>(explicitBase);
            Assert.Equal(99, em.GetComponent<ReqBase>(explicitBase).Value);
        }

        [Fact]
        public unsafe void BulkCreationAndExplicitDuplicateTypesStillProduceOneDependencyColumn()
        {
            using var world = new World("required-bulk");
            var em = world.EntityManager;
            Entity[] entities = em.CreateEntities(3, new ComponentType[]
            {
                ComponentTypeManager.GetComponentType<ReqComposite>()
            });
            Assert.Equal(3, entities.Length);
            foreach (Entity entity in entities)
            {
                Assert.Equal(0, em.GetComponent<ReqBase>(entity).Value);
                Assert.Equal(0, em.GetComponent<ReqExtra>(entity).Value);
            }

            Entity both = em.NewEntity(new ComponentType[]
            {
                ComponentTypeManager.GetComponentType<ReqComposite>(),
                ComponentTypeManager.GetComponentType<ReqFeature>(),
                ComponentTypeManager.GetComponentType<ReqBase>()
            });
            em.Set(both, new ReqFeature { Value = 6 });
            Assert.Equal(6, em.GetComponent<ReqFeature>(both).Value);
            Assert.Equal(0, em.GetComponent<ReqBase>(both).Value);

            Entity[] copied = new Entity[2];
            fixed (Entity* target = copied)
            {
                int created = em.CreateEntities(2, new ComponentType[]
                {
                    ComponentTypeManager.GetComponentType<ReqFeature>()
                }, target, copied.Length);
                Assert.Equal(2, created);
            }
            Assert.Equal(0, em.GetComponent<ReqBase>(copied[1]).Value);
            Assert.Equal(0, em.GetComponent<ReqFeature>(copied[1]).Value);
        }

        [Fact]
        public void InvalidRequiredDeclarationsFailExplicitly()
        {
            Assert.Throws<ArgumentNullException>(() => new RequireComponentAttribute(null));
            Assert.Throws<ArgumentException>(() => new RequireComponentAttribute());
            using var world = new World("required-invalid");
            var em = world.EntityManager;
            Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(ReqCycleA)));
            Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(ReqNeedsShared)));
            Entity entity = em.NewEntity(Array.Empty<Type>());
            Assert.Throws<InvalidOperationException>(() => em.AddComponent(entity, new ReqCycleA()));
            Assert.Throws<InvalidOperationException>(() => em.AddComponent(entity, new ReqNeedsShared()));
        }

        [Fact]
        public void DeferredPlaybackAddsDependenciesThroughBatchPath()
        {
            using var world = new World("required-deferred");
            var em = world.EntityManager;
            Entity first = em.NewEntity(Array.Empty<Type>());
            Entity second = em.NewEntity(Array.Empty<Type>());
            using var commands = new DeferredCommandBuffer();
            commands.AddComponent(first, new ReqComposite { Value = 15 });
            commands.AddComponent(second, new ReqComposite { Value = 16 });
            commands.Playback(em);

            foreach (var (entity, value) in new[] { (first, 15), (second, 16) })
            {
                Assert.Equal(value, em.GetComponent<ReqComposite>(entity).Value);
                Assert.Equal(0, em.GetComponent<ReqFeature>(entity).Value);
                Assert.Equal(0, em.GetComponent<ReqBase>(entity).Value);
                Assert.Equal(0, em.GetComponent<ReqExtra>(entity).Value);
            }
        }

        [Fact]
        public void AddedObserversSeeDependenciesBeforeDependentOnCreateAndRuntimeAdd()
        {
            using var world = new World("required-observers");
            var em = world.EntityManager;
            var events = new List<string>();
            ObserverHandle baseObserver = em.AddObserver<ReqBase>(ObserverEvents.Added,
                (entities, values) => events.Add($"base:{entities.Length}:{values[0].Value}"));
            ObserverHandle featureObserver = em.AddObserver<ReqFeature>(ObserverEvents.Added,
                (entities, values) => events.Add($"feature:{entities.Length}:{values[0].Value}"));
            try
            {
                Entity created = em.NewEntity(typeof(ReqFeature));
                Assert.Equal(new[] { "base:1:0", "feature:1:0" }, events);
                events.Clear();

                Entity added = em.NewEntity(Array.Empty<Type>());
                em.AddComponent(added, new ReqFeature { Value = 11 });
                Assert.Equal(new[] { "base:1:0", "feature:1:11" }, events);
                Assert.Equal(11, em.GetComponent<ReqFeature>(added).Value);
            }
            finally
            {
                em.RemoveObserver<ReqBase>(baseObserver);
                em.RemoveObserver<ReqFeature>(featureObserver);
            }
        }

        [Fact]
        public void CloneAndSnapshotPreserveDependenciesAndValues()
        {
            WorldSnapshot snapshot;
            Entity original;
            Entity clone;
            using (var source = new World("required-snapshot"))
            {
                var em = source.EntityManager;
                original = source.Spawn()
                    .With(new ReqBase { Value = 77 })
                    .With(new ReqComposite { Value = 15 })
                    .Build();
                clone = Assert.Single(source.CloneEntities(new[] { original }));
                Assert.Equal(77, em.GetComponent<ReqBase>(clone).Value);
                Assert.Equal(0, em.GetComponent<ReqFeature>(clone).Value);
                Assert.Equal(0, em.GetComponent<ReqExtra>(clone).Value);
                Assert.Equal(15, em.GetComponent<ReqComposite>(clone).Value);

                snapshot = source.TakeSnapshot();
                em.Set(original, new ReqBase { Value = 99 });
                em.Set(original, new ReqComposite { Value = 5 });
            }
            using var target = new World("required-restored");
            target.Restore(snapshot);
            var restored = target.EntityManager;
            Assert.Equal(77, restored.GetComponent<ReqBase>(original).Value);
            Assert.Equal(15, restored.GetComponent<ReqComposite>(original).Value);
            Assert.Equal(0, restored.GetComponent<ReqFeature>(original).Value);
            Assert.Equal(0, restored.GetComponent<ReqExtra>(original).Value);
            Assert.Equal(77, restored.GetComponent<ReqBase>(clone).Value);
            Assert.Equal(15, restored.GetComponent<ReqComposite>(clone).Value);
        }
    }
}
