using System;
using System.IO;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [ECSComponentLifecycle]
    public partial struct NativeHashMapHolder : IComponentData
    {
        public NativeHashMap<int, int> Scores;
    }

    public class NativeHashMapTests
    {
        private struct ReadMapJob : IJobParallelFor
        {
            public NativeHashMap<int, int> Map;
            public NativeArray<int> Output;

            public void Execute(int index)
            {
                Output[index] = Map.TryGetValue(index & 63, out int value) ? value : -1;
            }
        }

        static NativeHashMapTests()
        {
            TestBackend.EnsureInitialized();
        }

        [Fact]
        public void BasicOperations()
        {
            using var map = new NativeHashMap<int, int>(0, Allocator.Persistent);
            Assert.True(map.IsCreated);
            Assert.Equal(4, map.Capacity);
            Assert.Equal(0, map.Count);
            Assert.False(map.TryGetValue(1, out _));

            Assert.True(map.TryAdd(1, 10));
            Assert.True(map.TryAdd(2, 20));
            Assert.False(map.TryAdd(1, 99));
            Assert.Equal(2, map.Count);
            Assert.True(map.TryGetValue(1, out int value));
            Assert.Equal(10, value);
            Assert.True(map.ContainsKey(2));

            Assert.True(map.TrySetValue(2, 22));
            Assert.False(map.TrySetValue(3, 33));
            Assert.Equal(2, map.Count);
            Assert.True(map.TryGetValue(2, out value));
            Assert.Equal(22, value);

            Assert.True(map.Remove(1));
            Assert.False(map.Remove(1));
            Assert.Equal(1, map.Count);
            Assert.False(map.TryGetValue(1, out _));

            map.Clear();
            Assert.Equal(0, map.Count);
            Assert.False(map.TryGetValue(2, out _));
            Assert.True(map.TryAdd(3, 33));
            Assert.Equal(1, map.Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeHashMap<int, int>(-1));
        }

        [Fact]
        public void GrowthTombstonesAndReaddKeepAllPairs()
        {
            using var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
            for (int i = 0; i < 1000; i++)
                Assert.True(map.TryAdd((i * 37) - 500, i));
            Assert.Equal(1000, map.Count);
            Assert.True(map.Capacity >= 1024);

            for (int i = 0; i < 1000; i += 2)
                Assert.True(map.Remove((i * 37) - 500));
            Assert.Equal(500, map.Count);
            for (int i = 1; i < 1000; i += 2)
            {
                Assert.True(map.TryGetValue((i * 37) - 500, out int value));
                Assert.Equal(i, value);
            }

            for (int i = 0; i < 1000; i += 2)
                Assert.True(map.TryAdd((i * 37) - 500, i + 5000));
            Assert.Equal(1000, map.Count);
            for (int i = 0; i < 1000; i++)
            {
                Assert.True(map.TryGetValue((i * 37) - 500, out int value));
                Assert.Equal(i % 2 == 0 ? i + 5000 : i, value);
            }
        }

        [Fact]
        public void AliasCopiesShareLiveTable()
        {
            var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
            var alias = map;
            Assert.True(alias.TryAdd(1, 7));
            Assert.Equal(1, map.Count);
            Assert.True(map.TryGetValue(1, out int value));
            Assert.Equal(7, value);

            Assert.True(map.TrySetValue(1, 9));
            Assert.True(alias.TryGetValue(1, out value));
            Assert.Equal(9, value);

            map.Dispose();
            Assert.False(alias.IsCreated);
            Assert.Equal(0, alias.Count);
            Assert.Throws<InvalidOperationException>(() => alias.TryGetValue(1, out _));
            alias.Dispose();
        }

        [Fact]
        public void DefaultAndDisposedInstancesRejectOperations()
        {
            var empty = default(NativeHashMap<int, int>);
            Assert.False(empty.IsCreated);
            Assert.Equal(0, empty.Count);
            Assert.Equal(0, empty.Capacity);
            Assert.Throws<InvalidOperationException>(() => empty.TryAdd(1, 1));
            Assert.Throws<InvalidOperationException>(() => empty.TryGetValue(1, out _));

            var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
            map.TryAdd(1, 1);
            map.Dispose();
            map.Dispose();
            Assert.False(map.IsCreated);
            Assert.Equal(0, map.Count);
            Assert.Throws<InvalidOperationException>(() => map.TrySetValue(1, 2));
            Assert.Throws<InvalidOperationException>(() => map.Remove(1));
            Assert.Throws<InvalidOperationException>(() => map.Clear());
        }

        [Theory]
        [InlineData(Allocator.Temp)]
        [InlineData(Allocator.TempJob)]
        public void TempAllocatorsOwnAndReleaseStorage(Allocator allocator)
        {
            var map = new NativeHashMap<int, long>(2, allocator);
            try
            {
                for (int i = 0; i < 20; i++)
                    Assert.True(map.TryAdd(i, i * 100L));
                Assert.Equal(20, map.Count);
                Assert.True(map.TryGetValue(19, out long value));
                Assert.Equal(1900, value);
            }
            finally
            {
                map.Dispose();
            }
            Assert.False(map.IsCreated);
        }

        [Fact]
        public void SnapshotIsDeterministicIndependentOfCapacityAndHistory()
        {
            using var ordered = new NativeHashMap<int, int>(4, Allocator.Persistent);
            using var churn = new NativeHashMap<int, int>(1024, Allocator.Persistent);
            for (int i = 0; i < 200; i++)
                ordered.TryAdd(i - 100, (i * 17) - 5);
            for (int i = 199; i >= 0; i--)
                churn.TryAdd(i - 100, (i * 17) - 5);
            for (int i = 0; i < 200; i += 3)
                churn.Remove(i - 100);
            for (int i = 0; i < 200; i += 3)
                churn.TryAdd(i - 100, (i * 17) - 5);

            Assert.NotEqual(ordered.Capacity, churn.Capacity);
            Assert.Equal(GetSnapshot(ordered), GetSnapshot(churn));
        }

        [Fact]
        public void SnapshotRoundTripRestoresPairsIndependently()
        {
            using var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
            for (int i = -30; i <= 30; i++)
                map.TryAdd(i, i * i);
            for (int i = -30; i <= 30; i += 5)
                map.Remove(i);
            byte[] bytes = GetSnapshot(map);
            int count = map.Count;

            using var restored = ReadSnapshot(bytes);
            Assert.True(restored.IsCreated);
            Assert.Equal(count, restored.Count);
            for (int i = -30; i <= 30; i++)
            {
                bool found = restored.TryGetValue(i, out int value);
                Assert.Equal(i % 5 != 0, found);
                if (found) Assert.Equal(i * i, value);
            }

            Assert.True(restored.TryAdd(999, 1));
            Assert.False(map.TryGetValue(999, out _));
            Assert.True(restored.TrySetValue(1, -1));
            Assert.True(map.TryGetValue(1, out int original));
            Assert.Equal(1, original);
        }

        [Fact]
        public void TruncatedSnapshotLeavesExistingMapIntact()
        {
            using var map = new NativeHashMap<int, int>(4, Allocator.Persistent);
            map.TryAdd(1, 10);
            byte[] bytes = GetSnapshot(map);
            using var stream = new MemoryStream(bytes, 0, bytes.Length - 2);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            Assert.Throws<EndOfStreamException>(() => map.ReadSnapshot(reader));
            Assert.Equal(1, map.Count);
            Assert.True(map.TryGetValue(1, out int value));
            Assert.Equal(10, value);
        }

        [Fact]
        public void LifecycleHooksCloneAndRestoreLogicalState()
        {
            WorldSnapshot snapshot;
            Entity originalEntity;
            Entity clone;
            using (var source = new World("NativeHashMapSource"))
            {
                var em = source.EntityManager;
                originalEntity = em.NewEntity(typeof(NativeHashMapHolder));
                var originalMap = new NativeHashMap<int, int>(4, Allocator.Persistent);
                Assert.True(originalMap.TryAdd(1, 10));
                Assert.True(originalMap.TryAdd(2, 20));
                em.Set(originalEntity, new NativeHashMapHolder { Scores = originalMap });

                clone = Assert.Single(source.CloneEntities(new[] { originalEntity }));
                // 通过 GetComponent 的临时副本写入，仍必须落到组件所拥有的同一张表。
                var cloneView = em.GetComponent<NativeHashMapHolder>(clone);
                Assert.True(cloneView.Scores.TrySetValue(1, 111));
                Assert.True(cloneView.Scores.Remove(2));
                Assert.True(cloneView.Scores.TryAdd(3, 30));

                var cloneStored = em.GetComponent<NativeHashMapHolder>(clone);
                Assert.Equal(2, cloneStored.Scores.Count);
                Assert.True(cloneStored.Scores.TryGetValue(1, out int cloneValue));
                Assert.Equal(111, cloneValue);

                var originalStored = em.GetComponent<NativeHashMapHolder>(originalEntity);
                Assert.Equal(2, originalStored.Scores.Count);
                Assert.True(originalStored.Scores.TryGetValue(1, out int originalValue));
                Assert.Equal(10, originalValue);
                Assert.True(originalStored.Scores.ContainsKey(2));

                snapshot = source.TakeSnapshot();
                var mutateView = em.GetComponent<NativeHashMapHolder>(originalEntity);
                Assert.True(mutateView.Scores.TrySetValue(1, 999));
                Assert.True(mutateView.Scores.TryAdd(4, 40));
            }

            using var target = new World("NativeHashMapTarget");
            target.Restore(snapshot);
            var restoredOriginal = target.EntityManager.GetComponent<NativeHashMapHolder>(originalEntity).Scores;
            var restoredClone = target.EntityManager.GetComponent<NativeHashMapHolder>(clone).Scores;
            Assert.Equal(2, restoredOriginal.Count);
            Assert.True(restoredOriginal.TryGetValue(1, out int restoredValue));
            Assert.Equal(10, restoredValue);
            Assert.True(restoredOriginal.ContainsKey(2));
            Assert.False(restoredOriginal.ContainsKey(4));
            Assert.Equal(2, restoredClone.Count);
            Assert.True(restoredClone.TryGetValue(1, out restoredValue));
            Assert.Equal(111, restoredValue);
            Assert.True(restoredClone.ContainsKey(3));
        }

        [Fact]
        public void ParallelJobsCanReadTheSameMap()
        {
            const int length = 256;
            var map = new NativeHashMap<int, int>(128, Allocator.Persistent);
            for (int i = 0; i < 64; i++)
                Assert.True(map.TryAdd(i, (i * 10) + 3));
            using var first = new NativeArray<int>(length, Allocator.Persistent);
            using var second = new NativeArray<int>(length, Allocator.Persistent);
            try
            {
                var firstHandle = new ReadMapJob { Map = map, Output = first }.Schedule(length, 16);
                var secondHandle = new ReadMapJob { Map = map, Output = second }.Schedule(length, 16);
                firstHandle.Complete();
                secondHandle.Complete();
                for (int i = 0; i < length; i++)
                {
                    int expected = ((i & 63) * 10) + 3;
                    Assert.Equal(expected, first[i]);
                    Assert.Equal(expected, second[i]);
                }

                Assert.True(map.TrySetValue(63, 6300));
                Assert.True(map.TryGetValue(63, out int updated));
                Assert.Equal(6300, updated);
            }
            finally
            {
                map.Dispose();
            }
        }

        private static byte[] GetSnapshot(NativeHashMap<int, int> map)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                map.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static NativeHashMap<int, int> ReadSnapshot(byte[] bytes)
        {
            var map = default(NativeHashMap<int, int>);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            map.ReadSnapshot(reader);
            return map;
        }
    }
}
