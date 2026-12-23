using System;
using EntJoy.Collections;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class MultiComponentAndBatchApiTests
    {
        private struct BatchPosition : IComponentData { public int X; }
        private struct BatchVelocity : IComponentData { public int X; }
        private struct BatchHealth : IComponentData { public int Value; }
        private struct BatchTag : IComponentData { public int Id; }
        private struct BatchShared : ISharedComponentData { public int Theme; }

        [Fact]
        public void MultiGetAndSetUseCopiesAndRejectMissingColumnsBeforeWriting()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("MultiComponentAccess");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity), typeof(BatchHealth));
            em.Set<BatchPosition, BatchVelocity>(entity, new BatchPosition { X = 1 }, new BatchVelocity { X = 2 });
            em.Set(entity, new BatchHealth { Value = 3 });
            var pair = em.Get<BatchPosition, BatchVelocity>(entity);
            Assert.Equal((1, 2), (pair.Item1.X, pair.Item2.X));
            var triple = em.Get<BatchPosition, BatchVelocity, BatchHealth>(entity);
            Assert.Equal((1, 2, 3), (triple.Item1.X, triple.Item2.X, triple.Item3.Value));
            pair.Item1.X = 90;
            Assert.Equal(1, em.GetComponent<BatchPosition>(entity).X);
            em.Set<BatchPosition, BatchVelocity, BatchHealth>(entity,
                new BatchPosition { X = 10 }, new BatchVelocity { X = 20 }, new BatchHealth { Value = 30 });
            Assert.Equal((10, 20, 30), (em.GetComponent<BatchPosition>(entity).X,
                em.GetComponent<BatchVelocity>(entity).X, em.GetComponent<BatchHealth>(entity).Value));

            var partial = em.NewEntity(typeof(BatchVelocity));
            Assert.Throws<InvalidOperationException>(() => em.Get<BatchPosition, BatchVelocity>(partial));
            Assert.Throws<InvalidOperationException>(() => em.Set<BatchPosition, BatchVelocity>(partial,
                new BatchPosition { X = 99 }, new BatchVelocity { X = 98 }));
            Assert.False(em.Has<BatchPosition>(partial));
            Assert.Equal(0, em.GetComponent<BatchVelocity>(partial).X);
            Assert.Throws<ArgumentException>(() => em.Set<BatchPosition, BatchPosition>(entity,
                new BatchPosition { X = 70 }, new BatchPosition { X = 80 }));
            Assert.Equal(10, em.GetComponent<BatchPosition>(entity).X);
        }

        [Fact]
        public void AddComponentsWritesSameValueAcrossExistingAndNewColumns()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("BatchAddComponents");
            var em = world.EntityManager;
            var existing = em.NewEntity(typeof(BatchPosition));
            em.Set(existing, new BatchPosition { X = -1 });
            var a = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            var b = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            var c = em.NewEntity(typeof(BatchHealth));
            em.AddComponents(new[] { existing, a, b, c }, new BatchPosition { X = 7 });
            foreach (var entity in new[] { existing, a, b, c })
                Assert.Equal(7, em.GetComponentReadOnly<BatchPosition>(entity).X);
            Assert.Equal(4, em.GetArchetypeQuery(new QueryBuilder().WithAll<BatchPosition>()).CalculateEntityCount());
            em.AddComponents<BatchPosition>(ReadOnlySpan<Entity>.Empty, new BatchPosition { X = 123 });
        }

        [Fact]
        public void RemoveComponentsAppliesAcrossArchetypesAndIgnoresMissing()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("BatchRemoveComponents");
            var em = world.EntityManager;
            var a = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            var b = em.NewEntity(typeof(BatchPosition), typeof(BatchTag));
            var c = em.NewEntity(typeof(BatchTag));
            em.RemoveComponents<BatchPosition>(new[] { a, c, b });
            Assert.False(em.Has<BatchPosition>(a));
            Assert.False(em.Has<BatchPosition>(b));
            Assert.True(em.Has<BatchVelocity>(a));
            Assert.True(em.Has<BatchTag>(c));
            Assert.Equal(0, em.GetArchetypeQuery(new QueryBuilder().WithAll<BatchPosition>()).CalculateEntityCount());
            em.RemoveComponents<BatchPosition>(ReadOnlySpan<Entity>.Empty);
        }

        [Fact]
        public void SetComponentsValidatesWholeBatchBeforeAnyWrite()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("BatchSetComponents");
            var em = world.EntityManager;
            var a = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            var b = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            var c = em.NewEntity(typeof(BatchVelocity));
            em.SetComponents(new[] { a, b }, new[] { new BatchPosition { X = 11 }, new BatchPosition { X = 22 } });
            Assert.Equal(11, em.GetComponent<BatchPosition>(a).X);
            Assert.Equal(22, em.GetComponent<BatchPosition>(b).X);
            Assert.Throws<ArgumentException>(() =>
                em.SetComponents(new[] { a, b }, new[] { new BatchPosition { X = 33 } }));
            Assert.Throws<InvalidOperationException>(() => em.SetComponents(new[] { a, c },
                new[] { new BatchPosition { X = 44 }, new BatchPosition { X = 55 } }));
            Assert.Equal(11, em.GetComponent<BatchPosition>(a).X);
            em.DestroyEntity(b);
            Assert.Throws<InvalidOperationException>(() => em.SetComponents(new[] { a, b },
                new[] { new BatchPosition { X = 66 }, new BatchPosition { X = 77 } }));
            Assert.Equal(11, em.GetComponent<BatchPosition>(a).X);
            em.SetComponents<BatchPosition>(ReadOnlySpan<Entity>.Empty, ReadOnlySpan<BatchPosition>.Empty);
        }

        [Fact]
        public void TryGetAndFourComponentBatchAccessReturnCopiesAndRejectAtomicallyBeforeWrite()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ExpandedMultiComponentAccess");
            var em = world.EntityManager;
            Entity full = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity), typeof(BatchHealth), typeof(BatchTag));
            em.Set<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(full,
                new BatchPosition { X = 1 }, new BatchVelocity { X = 2 },
                new BatchHealth { Value = 3 }, new BatchTag { Id = 4 });
            var four = em.Get<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(full);
            Assert.Equal((1, 2, 3, 4), (four.Item1.X, four.Item2.X, four.Item3.Value, four.Item4.Id));
            four.Item1.X = 99;
            Assert.Equal(1, em.GetComponent<BatchPosition>(full).X);
            Assert.True(em.TryGet<BatchPosition, BatchVelocity>(full, out var p2, out var v2));
            Assert.Equal((1, 2), (p2.X, v2.X));
            Assert.True(em.TryGet<BatchPosition, BatchVelocity, BatchHealth>(full, out var p3, out var v3, out var h3));
            Assert.Equal((1, 2, 3), (p3.X, v3.X, h3.Value));
            Assert.True(em.TryGet<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(full,
                out var p4, out var v4, out var h4, out var t4));
            Assert.Equal((1, 2, 3, 4), (p4.X, v4.X, h4.Value, t4.Id));
            em.Set<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(full,
                new BatchPosition { X = 11 }, new BatchVelocity { X = 12 },
                new BatchHealth { Value = 13 }, new BatchTag { Id = 14 });
            Assert.Equal(11, em.GetComponent<BatchPosition>(full).X);
            Assert.Equal(14, em.GetComponent<BatchTag>(full).Id);

            Entity partial = em.NewEntity(typeof(BatchVelocity), typeof(BatchHealth), typeof(BatchTag));
            Assert.False(em.TryGet<BatchPosition, BatchVelocity>(partial, out _, out _));
            Assert.False(em.TryGet<BatchPosition, BatchVelocity, BatchHealth>(partial, out _, out _, out _));
            Assert.False(em.TryGet<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(partial,
                out _, out _, out _, out _));
            Assert.Throws<InvalidOperationException>(() => em.Set<BatchPosition, BatchVelocity, BatchHealth, BatchTag>(partial,
                new BatchPosition { X = 90 }, new BatchVelocity { X = 91 },
                new BatchHealth { Value = 92 }, new BatchTag { Id = 93 }));
            Assert.False(em.Has<BatchPosition>(partial));
            Assert.Equal(0, em.GetComponent<BatchVelocity>(partial).X);
            Assert.Throws<ArgumentException>(() => em.Set<BatchPosition, BatchVelocity, BatchHealth, BatchPosition>(full,
                new BatchPosition { X = 70 }, new BatchVelocity { X = 71 },
                new BatchHealth { Value = 72 }, new BatchPosition { X = 73 }));
            Assert.Equal(11, em.GetComponent<BatchPosition>(full).X);
            Assert.Equal(12, em.GetComponent<BatchVelocity>(full).X);
            em.DestroyEntity(full);
            Assert.False(em.TryGet<BatchPosition, BatchVelocity>(full, out _, out _));
        }

        [Fact]
        public void EntityQueryBatchMaterializesFilteredSnapshotAndWritesInEnumerableOrder()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("QueryBatchComponents");
            var em = world.EntityManager;
            Entity a = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity));
            em.Set(a, new BatchPosition { X = 1 });
            Entity b = em.NewEntity(typeof(BatchPosition), typeof(BatchVelocity), typeof(BatchTag));
            em.Set(b, new BatchPosition { X = 2 });
            Entity c = em.NewEntity(typeof(BatchPosition));
            em.Set(c, new BatchPosition { X = 3 });
            Entity dead = em.NewEntity(typeof(BatchPosition));
            em.DestroyEntity(dead);
            EntityQuery query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<BatchPosition>().WithNone<BatchTag>());
            Assert.Equal(2, query.CalculateEntityCount());
            using (var entities = query.ToEntityArray(Allocator.Temp))
            {
                Assert.Equal(new[] { a, c }, entities.AsSpan().ToArray());
            }

            Assert.Equal(2, query.AddComponents(new BatchHealth { Value = 7 }));
            Assert.Equal(7, em.GetComponent<BatchHealth>(a).Value);
            Assert.Equal(7, em.GetComponent<BatchHealth>(c).Value);
            Assert.False(em.Has<BatchHealth>(b));
            using var matched = query.ToEntityArray(Allocator.Temp);
            var values = new BatchHealth[matched.Length];
            for (int i = 0; i < values.Length; i++)
                values[i] = new BatchHealth { Value = 100 + em.GetComponent<BatchPosition>(matched[i]).X };
            Assert.Equal(2, query.SetComponents<BatchHealth>(values));
            for (int i = 0; i < matched.Length; i++)
                Assert.Equal(100 + em.GetComponent<BatchPosition>(matched[i]).X, em.GetComponent<BatchHealth>(matched[i]).Value);
            Assert.False(em.Has<BatchHealth>(b));
            int before = em.GetComponent<BatchHealth>(a).Value;
            Assert.Throws<ArgumentException>(() => query.SetComponents<BatchHealth>(new[] { new BatchHealth { Value = 999 } }));
            Assert.Equal(before, em.GetComponent<BatchHealth>(a).Value);
            Assert.Equal(2, query.RemoveComponents<BatchHealth>());
            Assert.False(em.Has<BatchHealth>(a));
            Assert.False(em.Has<BatchHealth>(c));
            Assert.False(em.Has<BatchHealth>(b));
        }

        [Fact]
        public void SpawnBatchCreatesTypedValuesWithAdditionalDefaultComponents()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("SpawnBatchValues");
            var em = world.EntityManager;
            Entity[] entities = world.SpawnBatch(new[]
            {
                new BatchHealth { Value = 10 }, new BatchHealth { Value = 20 }, new BatchHealth { Value = 30 }
            }, typeof(BatchVelocity));
            Assert.Equal(3, entities.Length);
            Assert.Equal(new[] { 10, 20, 30 }, Array.ConvertAll(entities, e => em.GetComponent<BatchHealth>(e).Value));
            foreach (Entity entity in entities)
            {
                Assert.True(em.Has<BatchVelocity>(entity));
                Assert.Equal(0, em.GetComponent<BatchVelocity>(entity).X);
            }
            Assert.Empty(world.SpawnBatch<BatchHealth>(ReadOnlySpan<BatchHealth>.Empty));
            int before = em.LiveEntityCount;
            Assert.Throws<NotSupportedException>(() => world.SpawnBatch(new[] { new BatchShared { Theme = 1 } }));
            Assert.Equal(before, em.LiveEntityCount);
        }
    }
}
