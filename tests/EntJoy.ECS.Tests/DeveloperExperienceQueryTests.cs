using System;
using System.Collections.Generic;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class DeveloperExperienceQueryTests
    {
        private struct DxPosition : IComponentData { public int X; }
        private struct DxVelocity { public int X; }
        private struct DxMarker { public int Id; }
        private struct DxGate : IEnableableComponent { public int Value; }
        private struct DxGate2 : IEnableableComponent { public int Value; }

        [Fact]
        public void AddedFilterTracksCreationAddReAddClearAndStaleIds()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxAdded");
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(DxVelocity));
            var second = em.NewEntity(typeof(DxVelocity));
            em.Set(first, new DxVelocity { X = 1 });
            em.Set(second, new DxVelocity { X = 2 });
            em.ClearAllChangedBitMasks();
            em.AddComponent(second, new DxPosition { X = 3 });
            em.AddComponent(first, new DxPosition { X = 4 });
            em.RemoveComponent<DxPosition>(second);
            em.AddComponent(second, new DxPosition { X = 5 });

            var addedPosition = CollectVelocity(world.Query<DxVelocity>().WithAdded<DxPosition>());
            Assert.Equal(new[] { 1, 2 }, addedPosition);
            var both = em.NewEntity(typeof(DxPosition), typeof(DxVelocity));
            em.Set(both, new DxVelocity { X = 6 });
            var addedBoth = CollectVelocity(world.Query<DxVelocity>().WithAdded<DxPosition>().WithAdded<DxVelocity>());
            Assert.Equal(new[] { 6 }, addedBoth);

            em.ClearAllChangedBitMasks();
            Assert.Empty(CollectVelocity(world.Query<DxVelocity>().WithAdded<DxPosition>()));
            em.AddComponent(first, new DxPosition { X = 6 });
            Assert.Empty(CollectVelocity(world.Query<DxVelocity>().WithAdded<DxPosition>()));

            em.ClearAllChangedBitMasks();
            var stale = em.NewEntity(typeof(DxVelocity), typeof(DxPosition));
            em.DestroyEntity(stale);
            em.ClearAllChangedBitMasks();
            em.NewEntity(typeof(DxVelocity));
            Assert.Empty(CollectVelocity(world.Query<DxVelocity>().WithAdded<DxPosition>()));
        }

        [Fact]
        public void RemovedFilterTracksRemovalReadditionAndClear()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxRemoved");
            var em = world.EntityManager;
            var removed = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            var kept = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            var neverHad = em.NewEntity(typeof(DxMarker));
            em.Set(removed, new DxMarker { Id = 11 });
            em.Set(kept, new DxMarker { Id = 22 });
            em.Set(neverHad, new DxMarker { Id = 33 });
            em.RemoveComponent<DxPosition>(removed);
            em.RemoveComponent<DxPosition>(neverHad);
            var count = em.GetArchetypeQuery(new QueryBuilder().WithRemoved<DxPosition>()).CalculateEntityCount();
            Assert.Equal(1, count);
            Assert.Equal(new[] { 11 }, CollectMarker(world.Query<DxMarker>().WithRemoved<DxPosition>()));

            em.ClearAllChangedBitMasks();
            Assert.Empty(CollectMarker(world.Query<DxMarker>().WithRemoved<DxPosition>()));
            em.RemoveComponent<DxPosition>(kept);
            Assert.Equal(new[] { 22 }, CollectMarker(world.Query<DxMarker>().WithRemoved<DxPosition>()));
            em.AddComponent(kept, new DxPosition { X = 7 });
            Assert.Empty(CollectMarker(world.Query<DxMarker>().WithRemoved<DxPosition>()));
            em.RemoveComponent<DxPosition>(kept);
            Assert.Equal(new[] { 22 }, CollectMarker(world.Query<DxMarker>().WithRemoved<DxPosition>()));
        }

        [Fact]
        public void DisabledFilterComplementsEnabledAndRequiresComponentPresence()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxDisabled");
            var em = world.EntityManager;
            var a = em.NewEntity(typeof(DxPosition), typeof(DxGate), typeof(DxGate2));
            var b = em.NewEntity(typeof(DxPosition), typeof(DxGate), typeof(DxGate2));
            var c = em.NewEntity(typeof(DxPosition), typeof(DxGate), typeof(DxGate2));
            var absent = em.NewEntity(typeof(DxPosition));
            em.Set(a, new DxPosition { X = 1 });
            em.Set(b, new DxPosition { X = 2 });
            em.Set(c, new DxPosition { X = 3 });
            em.Set(absent, new DxPosition { X = 4 });
            em.SetComponentEnabled<DxGate>(a, false);
            em.SetComponentEnabled<DxGate>(b, false);
            em.SetComponentEnabled<DxGate2>(b, false);
            em.SetComponentEnabled<DxGate2>(c, false);

            Assert.Equal(new[] { 1, 2 }, CollectPositions(world.Query<DxPosition>().WithDisabled<DxGate>()));
            Assert.Equal(new[] { 2, 3 }, CollectPositions(world.Query<DxPosition>().WithDisabled<DxGate2>()));
            Assert.Equal(new[] { 2 }, CollectPositions(world.Query<DxPosition>().WithDisabled<DxGate>().WithDisabled<DxGate2>()));
            Assert.Equal(new[] { 3 }, CollectPositions(world.Query<DxPosition>().WithEnabled<DxGate>().WithDisabled<DxGate2>()));
            Assert.Empty(CollectPositions(world.Query<DxPosition>().WithDisabled<DxGate>().WithEnabled<DxGate>()));
            var disabled = new QueryBuilder().WithDisabled<DxGate>();
            var added = new QueryBuilder().WithAdded<DxGate>();
            var removed = new QueryBuilder().WithRemoved<DxGate>();
            ChunkJobCollector.ValidateJobQuery(disabled);
            ChunkJobCollector.ValidateJobQuery(added);
            ChunkJobCollector.ValidateJobQuery(removed);
            ChunkJobCollector.ValidateJobQuery(disabled, nativeRaw: true);
            ChunkJobCollector.ValidateJobQuery(added, nativeRaw: true);
            ChunkJobCollector.ValidateJobQuery(removed, nativeRaw: true);
        }

        [Fact]
        public void EntityQueryCountAndArrayUseEntityFilters()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxQueryApi");
            var em = world.EntityManager;
            var e1 = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            var e2 = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            var e3 = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            em.Set(e1, new DxPosition { X = 10 });
            em.Set(e2, new DxPosition { X = 20 });
            em.Set(e3, new DxPosition { X = 30 });
            em.ClearAllChangedBitMasks();
            em.RemoveComponent<DxMarker>(e2);
            var added = em.GetArchetypeQuery(new QueryBuilder().WithAll<DxPosition>().WithRemoved<DxMarker>());
            Assert.Equal(1, added.CalculateEntityCount());
            using var array = added.ToComponentDataArray<DxPosition>();
            Assert.Equal(20, array[0].X);
            em.RemoveComponent<DxPosition>(e1);
            var removed = em.GetArchetypeQuery(new QueryBuilder().WithRemoved<DxPosition>());
            Assert.Equal(1, removed.CalculateEntityCount());
            using var removedArray = removed.ToComponentDataArray<DxPosition>();
            Assert.Equal(0, removedArray.Length);
        }

        [Fact]
        public void OptionalAccessDistinguishesMissingAndDefaultValues()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxOptional");
            var em = world.EntityManager;
            var withZeroVelocity = em.NewEntity(typeof(DxPosition), typeof(DxVelocity));
            var missing = em.NewEntity(typeof(DxPosition));
            var withValue = em.NewEntity(typeof(DxPosition), typeof(DxVelocity));
            em.Set(withZeroVelocity, new DxPosition { X = 1 });
            em.Set(missing, new DxPosition { X = 2 });
            em.Set(withValue, new DxPosition { X = 3 });
            em.Set(withZeroVelocity, new DxVelocity { X = 0 });
            em.Set(withValue, new DxVelocity { X = 30 });

            var seen = new Dictionary<int, int>();
            var missingSeen = new List<int>();
            foreach (var chunk in world.Query<DxPosition>())
            {
                var optional = chunk.ReadOnlyOptional<DxVelocity>();
                var positions = chunk.ReadOnlySpan<DxPosition>();
                if (!optional.HasValue)
                {
                    foreach (var p in positions) missingSeen.Add(p.X);
                    continue;
                }
                Assert.True(optional.TryGetSpan(out var velocities));
                Assert.Equal(positions.Length, velocities.Length);
                for (int i = 0; i < positions.Length; i++) seen[positions[i].X] = velocities[i].X;
            }
            Assert.Equal(new[] { 2 }, missingSeen);
            Assert.Equal(0, seen[1]);
            Assert.Equal(30, seen[3]);

            Optional<DxVelocity> present = Optional<DxVelocity>.Some(new DxVelocity { X = 0 });
            Assert.True(present.HasValue);
            Assert.Equal(0, present.Value.X);
            Assert.True(present.TryGet(out var value));
            Assert.Equal(0, value.X);
            Assert.False(Optional<DxVelocity>.None.HasValue);
            Assert.Equal(-1, Optional<DxVelocity>.None.GetValueOrDefault(new DxVelocity { X = -1 }).X);
        }

        [Fact]
        public void SingleAndTrySingleRespectFiltersAndArity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxSingle");
            var em = world.EntityManager;
            Assert.False(world.Query<DxPosition>().TrySingle(out _));
            Assert.Throws<InvalidOperationException>(() => world.Query<DxPosition>().Single());
            var only = em.NewEntity(typeof(DxPosition), typeof(DxVelocity));
            Assert.True(world.Query<DxPosition>().TrySingle(out var found));
            Assert.Equal(only, found);
            Assert.Equal(only, world.Query<DxPosition, DxVelocity>().Single());
            var second = em.NewEntity(typeof(DxPosition), typeof(DxVelocity));
            Assert.False(world.Query<DxPosition>().TrySingle(out _));
            Assert.Throws<InvalidOperationException>(() => world.Query<DxPosition>().Single());
            em.AddComponent(only, new DxVelocity());
            em.ClearAllChangedBitMasks();
            em.RemoveComponent<DxVelocity>(second);
            var gate = em.NewEntity(typeof(DxPosition), typeof(DxGate));
            em.SetComponentEnabled<DxGate>(gate, false);
            Assert.Equal(gate, world.Query<DxPosition>().WithDisabled<DxGate>().Single());
            Assert.Equal(gate, world.Query<DxPosition>().WithAdded<DxGate>().Single());
            Assert.True(world.Query<DxPosition>().WithRemoved<DxVelocity>().TrySingle(out var removed));
            Assert.Equal(second, removed);
        }

        [Fact]
        public void HasTryGetAndOptionalRandomAccessAreCopies()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxRandomAccess");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(DxPosition));
            em.Set(entity, new DxPosition { X = 42 });
            Assert.True(em.Has<DxPosition>(entity));
            Assert.False(em.Has<DxVelocity>(entity));
            Assert.True(em.TryGet<DxPosition>(entity, out var value));
            Assert.Equal(42, value.X);
            Assert.True(em.TryGetReadOnly<DxPosition>(entity, out var readOnly));
            Assert.Equal(42, readOnly.X);
            value.X = 99;
            Assert.Equal(42, em.GetComponent<DxPosition>(entity).X);
            Assert.False(em.TryGet<DxVelocity>(entity, out var missing));
            Assert.Equal(0, missing.X);
            var optional = em.GetOptional<DxPosition>(entity);
            Assert.True(optional.HasValue);
            Assert.Equal(42, optional.Value.X);
            Assert.False(em.GetOptional<DxVelocity>(entity).HasValue);

            em.DestroyEntity(entity);
            Assert.False(em.Has<DxPosition>(entity));
            Assert.False(em.TryGet<DxPosition>(entity, out _));
            Assert.False(em.GetOptional<DxPosition>(entity).HasValue);
        }

        [Fact]
        public void ClearAndSnapshotRestoreResetTrackedEvents()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("DxEventsReset");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(DxPosition), typeof(DxMarker));
            em.Set(entity, new DxMarker { Id = 7 });
            var snapshot = world.TakeSnapshot();
            Assert.Single(CollectMarker(world.Query<DxMarker>().WithAdded<DxPosition>()));
            em.ClearAllChangedBitMasks();
            Assert.Empty(CollectMarker(world.Query<DxMarker>().WithAdded<DxPosition>()));
            var clone = em.CloneEntities(new[] { entity })[0];
            em.Set(clone, new DxMarker { Id = 8 });
            Assert.Equal(new[] { 8 }, CollectMarker(world.Query<DxMarker>().WithAdded<DxPosition>()));
            Assert.True(em.TryGet<DxMarker>(entity, out _));
            world.Restore(snapshot);
            Assert.Empty(CollectMarker(world.Query<DxMarker>().WithAdded<DxPosition>()));
            Assert.False(em.Has<DxMarker>(clone));
        }

        private static int[] CollectPositions(QuerySelection<DxPosition> query)
        {
            var result = new List<int>();
            foreach (var chunk in query)
                foreach (ref readonly var value in chunk.ReadOnlySpan<DxPosition>()) result.Add(value.X);
            return result.ToArray();
        }

        private static int[] CollectVelocity(QuerySelection<DxVelocity> query)
        {
            var result = new List<int>();
            foreach (var chunk in query)
                foreach (ref readonly var value in chunk.ReadOnlySpan<DxVelocity>()) result.Add(value.X);
            return result.ToArray();
        }

        private static int[] CollectMarker(QuerySelection<DxMarker> query)
        {
            var result = new List<int>();
            foreach (var chunk in query)
                foreach (ref readonly var value in chunk.ReadOnlySpan<DxMarker>()) result.Add(value.Id);
            return result.ToArray();
        }
    }
}
