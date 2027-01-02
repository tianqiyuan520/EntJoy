using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct RelationChangedLink : IRelationComponent
    {
        public RelationSlot Target;
    }

    [RelationshipComponent(MaxTargets = 2)]
    public partial struct RelationChangedMultiLink : IRelationComponent
    {
        public RelationSlot Target;
    }

    public class RelationChangedPathTests
    {
        [Fact]
        public void CloneMarksCopiedColumnsChanged()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("clone-column-changed");
            var em = world.EntityManager;
            Entity source = em.NewEntity(typeof(Position));
            em.Set(source, new Position { X = 3 });
            em.ClearAllChangedBitMasks();

            Entity[] clones = em.CloneEntities(new[] { source });
            Assert.Single(clones);

            int visited = 0;
            foreach (var chunk in world.Query<Position>().WithChanged<Position>())
                visited += chunk.ReadOnlySpan<Position>().Length;
            Assert.True(visited > 0);

            em.ClearAllChangedBitMasks();
            visited = 0;
            foreach (var chunk in world.Query<Position>().WithChanged<Position>())
                visited += chunk.ReadOnlySpan<Position>().Length;
            Assert.Equal(0, visited);
        }

        [Fact]
        public void SingleRelationMutationMarksRelationColumnChanged()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("single-relation-changed");
            var em = world.EntityManager;
            Entity target = em.NewEntity(typeof(Position));
            Entity source = em.NewEntity(typeof(Position));
            em.AddRelationship<RelationChangedLink>(source, target);
            em.ClearAllChangedBitMasks();

            Assert.Equal(0, CountChanged<RelationChangedLink>(world, target));
            em.RemoveRelationship<RelationChangedLink>(source);
            em.ClearAllChangedBitMasks();
            Assert.Equal(0, CountChanged<RelationChangedLink>(world, target));
            em.AddRelationship<RelationChangedLink>(source, target);
            Assert.Equal(1, CountChanged<RelationChangedLink>(world, target));
        }

        [Fact]
        public void MultiRelationAddMarksRelationColumnChanged()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("multi-relation-changed");
            var em = world.EntityManager;
            Entity target = em.NewEntity(typeof(Position));
            Entity other = em.NewEntity(typeof(Position));
            Entity source = em.NewEntity(typeof(Position));
            em.AddRelationship<RelationChangedMultiLink>(source, target);
            em.ClearAllChangedBitMasks();

            Assert.Equal(0, CountChanged<RelationChangedMultiLink>(world, target));
            em.AddRelationship<RelationChangedMultiLink>(source, other);
            Assert.Equal(1, CountChanged<RelationChangedMultiLink>(world, target));
            em.ClearAllChangedBitMasks();
            Assert.Equal(0, CountChanged<RelationChangedMultiLink>(world, target));
        }

        private static int CountChanged<T>(World world, Entity target) where T : struct, IRelationComponent
        {
            int visited = 0;
            var query = world.Query<Position>()
                .WithRelationship<T>(target)
                .WithChanged<T>();
            foreach (var chunk in query)
                visited += chunk.ReadOnlySpan<Position>().Length;
            return visited;
        }
    }
}
