using System;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class RequiredComponentsPathTests
    {
        public struct PathBase : IComponentData { public int Value; }

        [RequireComponent(typeof(PathBase))]
        public struct PathShared : ISharedComponentData { public int Value; }

        [RequireComponent(typeof(PathBase))]
        public struct PathRelation : IRelationComponent { public RelationSlot Target; }

        [Fact]
        public void SharedValueCreationExpandsRequirements()
        {
            using var world = new World("required-shared-create");
            var em = world.EntityManager;
            Entity entity = world.Spawn()
                .WithShared(new PathShared { Value = 12 })
                .Build();

            Assert.True(em.Has<PathBase>(entity));
            Assert.Equal(0, em.GetComponent<PathBase>(entity).Value);
        }

        [Fact]
        public void RelationshipAddExpandsRequirementsBeforePreparingTheEdge()
        {
            using var world = new World("required-relation-add");
            var em = world.EntityManager;
            Entity source = em.NewEntity(Array.Empty<Type>());
            Entity target = em.NewEntity(Array.Empty<Type>());

            em.AddRelationship<PathRelation>(source, target);

            Assert.True(em.Has<PathBase>(source));
            Assert.True(em.TryGetRelationship<PathRelation>(source, out Entity actual));
            Assert.Equal(target, actual);
        }
    }
}
