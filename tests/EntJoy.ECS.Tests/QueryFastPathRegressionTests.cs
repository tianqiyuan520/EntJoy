using System;
using System.Collections.Generic;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class QueryFastPathRegressionTests
    {
        private struct ExtraColumn : IComponentData { }
        private struct EnableFlag : IEnableableComponent { public int Value; }
        private struct EnableGate : IEnableableComponent { public int Value; }

        [Fact]
        public void SignatureCount_SeesNewArchetypesAndChangesWithinKnownArchetypes()
        {
            using var world = new World("SignatureCount");
            var manager = world.EntityManager;
            var builder = new QueryBuilder().WithAll<Position>();
            var query = manager.GetArchetypeQuery(builder);
            var first = manager.NewEntity(typeof(Position));
            Assert.Equal(1, query.CalculateEntityCount());
            var second = manager.NewEntity(typeof(Position), typeof(Velocity));
            Assert.Equal(2, query.CalculateEntityCount());
            manager.DestroyEntity(first);
            Assert.Equal(1, query.CalculateEntityCount());
            manager.DestroyEntity(second);
            manager.NewEntity(typeof(Position));
            manager.NewEntity(typeof(Position));
            Assert.Equal(2, query.CalculateEntityCount());
            Assert.Equal(2, Assert.Single(query.Chunks).EntityCount);
        }

        [Fact]
        public void ChunkMaskJoinsAdjacentWordsAndClipsTheFinalRange()
        {
            Span<ulong> words = stackalloc ulong[] { ulong.MaxValue - 1, ulong.MaxValue, ulong.MaxValue - 2 };
            var mask = new ChunkEnabledMask(words, 135);
            int next = 0;
            Assert.True(mask.TryGetNextRange(ref next, out int first, out int end));
            Assert.Equal((1, 129), (first, end));
            Assert.True(mask.TryGetNextRange(ref next, out first, out end));
            Assert.Equal((130, 135), (first, end));
            Assert.False(mask.TryGetNextRange(ref next, out _, out _));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(64, 1)]
        [InlineData(65, 2)]
        [InlineData(int.MaxValue, 33_554_432)]
        public void ChunkMaskWordCountRoundsUpAcrossTheIntRange(int entityCount, int expected)
            => Assert.Equal(expected, ChunkEnabledMask.GetWordCount(entityCount));

        [Fact]
        public void ChunkMaskIgnoresPaddingWhenNoEntityMatches()
        {
            Span<ulong> words = stackalloc ulong[] { 0, 0, ulong.MaxValue << 1 };
            var mask = new ChunkEnabledMask(words, 129);
            int next = 63;
            Assert.False(mask.HasMatches);
            Assert.False(mask.TryGetNextRange(ref next, out _, out _));
            Assert.Equal(63, next);

            words[2] |= 1;
            next = 63;
            Assert.True(mask.HasMatches);
            Assert.True(mask.TryGetNextRange(ref next, out int first, out int end));
            Assert.Equal((128, 129), (first, end));
        }

        [Fact]
        public void EnabledFilter_RunExtendsAcrossWordsAndSkipsEmptyWords()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("EnabledRunExtend");
            var em = world.EntityManager;
            const int n = 200;
            var entities = new Entity[n];
            for (int i = 0; i < n; i++)
            {
                entities[i] = em.NewEntity(typeof(Position), typeof(Velocity), typeof(EnableFlag), typeof(EnableGate));
                em.Set(entities[i], new Position { X = i });
            }
            // 同时覆盖整字空缺、字接缝上的关闭位与单个启用位。
            for (int i = 64; i < 192; i++) em.SetComponentEnabled<EnableFlag>(entities[i], false);
            em.SetComponentEnabled<EnableFlag>(entities[100], true);
            // 第二个启用位条件从 128 起关闭，与上一条位图求交。
            for (int i = 128; i < n; i++) em.SetComponentEnabled<EnableGate>(entities[i], false);

            var single = new List<int>();
            for (int i = 0; i < n; i++) if (i < 64 || i >= 192 || i == 100) single.Add(i);
            var visited = new List<int>();
            foreach (var chunk in world.Query<Position>().WithEnabled<EnableFlag>())
                foreach (ref readonly var position in chunk.ReadOnlySpan<Position>())
                    visited.Add((int)position.X);
            Assert.Equal(single, visited);

            var builder = new QueryBuilder().WithAll<Position>().WithEnabled<EnableFlag>();
            Assert.Equal(single.Count, em.GetArchetypeQuery(builder).CalculateEntityCount());

            var both = new List<int>();
            for (int i = 0; i < n; i++) if (i < 64 || i == 100) both.Add(i);
            visited.Clear();
            foreach (var chunk in world.Query<Position, Velocity>().WithEnabled<EnableFlag>().WithEnabled<EnableGate>())
                foreach (ref readonly var position in chunk.ReadOnlySpan<Position>())
                    visited.Add((int)position.X);
            Assert.Equal(both, visited);
        }

        [Fact]
        public unsafe void FilteredChunkPointerStartsAtTheFirstMatchingEntity()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("FilteredChunkPointer");
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(Position), typeof(Velocity), typeof(EnableFlag));
            var second = em.NewEntity(typeof(Position), typeof(Velocity), typeof(EnableFlag));
            em.Set(first, new Position { X = 10 });
            em.Set(second, new Position { X = 11 });
            em.SetComponentEnabled<EnableFlag>(first, false);

            foreach (var chunk in world.Query<Position, Velocity>().WithEnabled<EnableFlag>())
            {
                Assert.Equal(11, chunk.GetPtr0()->X);
                Assert.Equal(chunk.GetReadOnlySpan0()[0].X, chunk.GetPtr0()->X);
            }
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void ChangedOnlyFilter_TracksClearAndWriteAcrossTupleWidths(int width)
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChangedOnlyFastPath");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position), typeof(Velocity), typeof(Health), typeof(ExtraColumn));
            em.NewEntity(typeof(Position), typeof(Velocity), typeof(Health), typeof(ExtraColumn), typeof(RelActiveComponent));
            int unfiltered = 0;
            foreach (var item in world.Query<Position, Velocity, Health, ExtraColumn>()) unfiltered += item.Count;
            Assert.Equal(2, unfiltered);
            var builder = new QueryBuilder().WithAll<Position, Velocity>().WithAll<Health>().WithAll<ExtraColumn>()
                .WithChanged();

            void AssertCount(int expected)
            {
                int count = 0, chunks = 0;
                if (width == 2)
                    foreach (var item in new QueryEnumerable<Position, Velocity>(em, builder)) count += item.Count;
                else if (width == 3)
                    foreach (var item in new QueryEnumerable<Position, Velocity, Health>(em, builder)) count += item.Count;
                else
                    foreach (var item in new QueryEnumerable<Position, Velocity, Health, ExtraColumn>(em, builder)) count += item.Count;
                foreach (var item in new ChunkEnumerable<Position, Velocity>(em, builder)) chunks += item.Length;
                Assert.Equal(expected, count);
                Assert.Equal(expected, chunks);
            }

            em.ClearAllChangedBitMasks();
            AssertCount(0);
            em.Set(entity, new Position { X = 42 });
            AssertCount(1);
            em.ClearAllChangedBitMasks();
            AssertCount(0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Current_RejectsUnstartedAndFinishedEnumeration(bool filtered)
        {
            TestBackend.EnsureInitialized();
            using var world = new World("PairCurrentState");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position), typeof(Velocity));
            em.Set(entity, new Position { X = 42 });
            var builder = new QueryBuilder().WithAll<Position, Velocity>();
            if (filtered) builder = builder.WithChanged();
            var iterator = new QueryEnumerable<Position, Velocity>(em, builder).GetEnumerator();

            Exception error = null;
            try { _ = iterator.Current.Count; }
            catch (Exception exception) { error = exception; }
            Assert.IsType<InvalidOperationException>(error);
            Assert.True(iterator.MoveNext());
            Assert.Equal(42, iterator.Current.ReadOnlySpan<Position>()[0].X);
            Assert.False(iterator.MoveNext());
            Assert.False(iterator.MoveNext());
            error = null;
            try { _ = iterator.Current.Count; }
            catch (Exception exception) { error = exception; }
            Assert.IsType<InvalidOperationException>(error);
            iterator.Dispose();
        }

        [Fact]
        public void SharedCursorAdvancesFilteredAndPlainQueriesThroughOneEntry()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("SharedCursorEntry");
            var em = world.EntityManager;
            var disabled = em.NewEntity(typeof(Position), typeof(EnableFlag));
            em.NewEntity(typeof(Position), typeof(EnableFlag));
            em.SetComponentEnabled<EnableFlag>(disabled, false);
            var columns = new[] { ComponentTypeManager.GetComponentType(typeof(Position)) };

            var filtered = new QueryTraversalCursor(
                em,
                new QueryBuilder().WithAll<Position>().WithEnabled<EnableFlag>(),
                columns);
            QueryTraversalCursor.Next(ref filtered, 0);
            Assert.True(filtered.HasChunk);
            Assert.Equal(1, filtered.Slot);
            Assert.Equal(2, filtered.RangeEnd);
            QueryTraversalCursor.Next(ref filtered, filtered.RangeEnd);
            Assert.False(filtered.HasChunk);

            var plain = new QueryTraversalCursor(
                em,
                new QueryBuilder().WithAll<Position>(),
                columns);
            QueryTraversalCursor.Next(ref plain, 0);
            Assert.True(plain.HasChunk);
            Assert.Equal(0, plain.Slot);
            Assert.Equal(2, plain.RangeEnd);
            QueryTraversalCursor.Next(ref plain, plain.RangeEnd);
            Assert.False(plain.HasChunk);
        }

        [Fact]
        public void ListRelationColumnIsExcludedAtEveryTuplePosition()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ListRelationTupleColumns");
            var em = world.EntityManager;
            var target = em.NewEntity(typeof(Position));
            var source = em.NewEntity(typeof(Skill), typeof(Position), typeof(Velocity));
            em.AddRelationship<Skill>(source, target);
            var builder = new QueryBuilder()
                .WithAll<Skill>()
                .WithAll<Position, Velocity>()
                .WithRelationship<Skill>(target);
            var skill = ComponentTypeManager.GetComponentType(typeof(Skill));
            var position = ComponentTypeManager.GetComponentType(typeof(Position));
            var velocity = ComponentTypeManager.GetComponentType(typeof(Velocity));

            var first = new QueryTraversalCursor(em, builder, new[] { skill, position, velocity });
            QueryTraversalCursor.Next(ref first, 0);
            Assert.True(first.HasChunk);
            Assert.Equal((nint)0, first.ComponentBase(0));
            Assert.NotEqual((nint)0, first.ComponentBase(1));

            var last = new QueryTraversalCursor(em, builder, new[] { position, velocity, skill });
            QueryTraversalCursor.Next(ref last, 0);
            Assert.True(last.HasChunk);
            Assert.NotEqual((nint)0, last.ComponentBase(0));
            Assert.Equal((nint)0, last.ComponentBase(2));
        }
    }
}
