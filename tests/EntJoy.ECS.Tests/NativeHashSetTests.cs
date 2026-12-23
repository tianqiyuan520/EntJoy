using System;
using System.IO;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [ECSComponentLifecycle]
    public partial struct NativeHashSetHolder : IComponentData
    {
        public NativeHashSet<int> Values;
    }

    public class NativeHashSetTests
    {
        private struct ReadSetJob : IJobParallelFor
        {
            public NativeHashSet<int> Set;
            public NativeArray<int> Output;

            public void Execute(int index)
            {
                int key = index & 63;
                Output[index] = Set.Contains(key) ? key : -1;
            }
        }

        static NativeHashSetTests()
        {
            TestBackend.EnsureInitialized();
        }

        [Fact]
        public void BasicOperations()
        {
            using var set = new NativeHashSet<int>(0, Allocator.Persistent);
            Assert.True(set.IsCreated);
            Assert.Equal(4, set.Capacity);
            Assert.Equal(0, set.Count);
            Assert.False(set.Contains(1));

            Assert.True(set.Add(1));
            Assert.True(set.Add(2));
            Assert.False(set.Add(1));
            Assert.Equal(2, set.Count);
            Assert.True(set.Contains(1));

            Assert.True(set.Remove(1));
            Assert.False(set.Remove(1));
            Assert.Equal(1, set.Count);
            Assert.False(set.Contains(1));

            set.Clear();
            Assert.Equal(0, set.Count);
            Assert.False(set.Contains(2));
            Assert.True(set.Add(3));
            Assert.Equal(1, set.Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeHashSet<int>(-1));

            using var defaultAllocator = new NativeHashSet<long>();
            Assert.True(defaultAllocator.IsCreated);
            Assert.True(defaultAllocator.Add(123L));
        }

        [Fact]
        public void GrowthTombstonesAndReaddKeepMembership()
        {
            using var set = new NativeHashSet<int>(4, Allocator.Persistent);
            for (int i = 0; i < 1000; i++)
                Assert.True(set.Add((i * 41) - 700));
            Assert.Equal(1000, set.Count);
            Assert.True(set.Capacity >= 1024);

            for (int i = 0; i < 1000; i += 2)
                Assert.True(set.Remove((i * 41) - 700));
            Assert.Equal(500, set.Count);
            for (int i = 1; i < 1000; i += 2)
                Assert.True(set.Contains((i * 41) - 700));

            for (int i = 0; i < 1000; i += 2)
                Assert.True(set.Add((i * 41) - 700));
            Assert.Equal(1000, set.Count);
            for (int i = 0; i < 1000; i++)
                Assert.True(set.Contains((i * 41) - 700));
        }

        [Fact]
        public void AliasCopiesShareLiveSet()
        {
            var set = new NativeHashSet<int>(4, Allocator.Persistent);
            var alias = set;
            Assert.True(alias.Add(7));
            Assert.Equal(1, set.Count);
            Assert.True(set.Contains(7));
            Assert.True(set.Remove(7));
            Assert.False(alias.Contains(7));

            set.Dispose();
            Assert.False(alias.IsCreated);
            Assert.Equal(0, alias.Count);
            Assert.Throws<InvalidOperationException>(() => alias.Contains(7));
            alias.Dispose();
        }

        [Fact]
        public void DefaultAndDisposedInstancesRejectOperations()
        {
            var empty = default(NativeHashSet<int>);
            Assert.False(empty.IsCreated);
            Assert.Equal(0, empty.Count);
            Assert.Equal(0, empty.Capacity);
            Assert.Throws<InvalidOperationException>(() => empty.Add(1));
            Assert.Throws<InvalidOperationException>(() => empty.Contains(1));

            var set = new NativeHashSet<int>(4, Allocator.Persistent);
            set.Add(1);
            set.Dispose();
            set.Dispose();
            Assert.False(set.IsCreated);
            Assert.Equal(0, set.Count);
            Assert.Throws<InvalidOperationException>(() => set.Add(2));
            Assert.Throws<InvalidOperationException>(() => set.Remove(1));
            Assert.Throws<InvalidOperationException>(() => set.Clear());
        }

        [Theory]
        [InlineData(Allocator.Temp)]
        [InlineData(Allocator.TempJob)]
        public void TempAllocatorsOwnAndReleaseStorage(Allocator allocator)
        {
            var set = new NativeHashSet<int>(2, allocator);
            try
            {
                for (int i = 0; i < 20; i++)
                    Assert.True(set.Add(i));
                Assert.Equal(20, set.Count);
                Assert.True(set.Contains(19));
            }
            finally
            {
                set.Dispose();
            }
            Assert.False(set.IsCreated);
        }

        [Fact]
        public void SnapshotIsDeterministicIndependentOfCapacityAndHistory()
        {
            using var ordered = new NativeHashSet<int>(4, Allocator.Persistent);
            using var churn = new NativeHashSet<int>(1024, Allocator.Persistent);
            for (int i = 0; i < 200; i++)
                ordered.Add(i - 100);
            for (int i = 199; i >= 0; i--)
                churn.Add(i - 100);
            for (int i = 0; i < 200; i += 3)
                churn.Remove(i - 100);
            for (int i = 0; i < 200; i += 3)
                churn.Add(i - 100);

            Assert.NotEqual(ordered.Capacity, churn.Capacity);
            Assert.Equal(GetSnapshot(ordered), GetSnapshot(churn));
        }

        [Fact]
        public void SnapshotRoundTripRestoresMembershipIndependently()
        {
            using var set = new NativeHashSet<int>(4, Allocator.Persistent);
            for (int i = -30; i <= 30; i++)
                set.Add(i);
            for (int i = -30; i <= 30; i += 5)
                set.Remove(i);
            byte[] bytes = GetSnapshot(set);
            int count = set.Count;

            using var restored = ReadSnapshot(bytes);
            Assert.True(restored.IsCreated);
            Assert.Equal(count, restored.Count);
            for (int i = -30; i <= 30; i++)
                Assert.Equal(i % 5 != 0, restored.Contains(i));

            Assert.True(restored.Add(999));
            Assert.False(set.Contains(999));
            Assert.True(restored.Remove(1));
            Assert.True(set.Contains(1));
        }

        [Fact]
        public void TruncatedSnapshotLeavesExistingSetIntact()
        {
            using var set = new NativeHashSet<int>(4, Allocator.Persistent);
            set.Add(1);
            byte[] bytes = GetSnapshot(set);
            using var stream = new MemoryStream(bytes, 0, bytes.Length - 2);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            Assert.Throws<EndOfStreamException>(() => set.ReadSnapshot(reader));
            Assert.Equal(1, set.Count);
            Assert.True(set.Contains(1));
        }

        [Fact]
        public void LifecycleHooksCloneAndRestoreLogicalState()
        {
            WorldSnapshot snapshot;
            Entity originalEntity;
            Entity clone;
            using (var source = new World("NativeHashSetSource"))
            {
                var em = source.EntityManager;
                originalEntity = em.NewEntity(typeof(NativeHashSetHolder));
                var originalSet = new NativeHashSet<int>(4, Allocator.Persistent);
                Assert.True(originalSet.Add(1));
                Assert.True(originalSet.Add(2));
                em.Set(originalEntity, new NativeHashSetHolder { Values = originalSet });

                clone = Assert.Single(source.CloneEntities(new[] { originalEntity }));
                var cloneView = em.GetComponent<NativeHashSetHolder>(clone);
                Assert.True(cloneView.Values.Add(3));
                Assert.True(cloneView.Values.Remove(2));

                var cloneStored = em.GetComponent<NativeHashSetHolder>(clone);
                Assert.Equal(2, cloneStored.Values.Count);
                Assert.True(cloneStored.Values.Contains(1));
                Assert.True(cloneStored.Values.Contains(3));
                var originalStored = em.GetComponent<NativeHashSetHolder>(originalEntity);
                Assert.Equal(2, originalStored.Values.Count);
                Assert.True(originalStored.Values.Contains(2));
                Assert.False(originalStored.Values.Contains(3));

                snapshot = source.TakeSnapshot();
                var mutateView = em.GetComponent<NativeHashSetHolder>(originalEntity);
                Assert.True(mutateView.Values.Remove(1));
                Assert.True(mutateView.Values.Add(4));
            }

            using var target = new World("NativeHashSetTarget");
            target.Restore(snapshot);
            var restoredOriginal = target.EntityManager.GetComponent<NativeHashSetHolder>(originalEntity).Values;
            var restoredClone = target.EntityManager.GetComponent<NativeHashSetHolder>(clone).Values;
            Assert.Equal(2, restoredOriginal.Count);
            Assert.True(restoredOriginal.Contains(1));
            Assert.True(restoredOriginal.Contains(2));
            Assert.False(restoredOriginal.Contains(4));
            Assert.Equal(2, restoredClone.Count);
            Assert.True(restoredClone.Contains(1));
            Assert.True(restoredClone.Contains(3));
            Assert.False(restoredClone.Contains(2));
        }

        [Fact]
        public void ParallelJobsCanReadTheSameSet()
        {
            const int length = 256;
            var set = new NativeHashSet<int>(128, Allocator.Persistent);
            for (int i = 0; i < 64; i += 2)
                Assert.True(set.Add(i));
            using var first = new NativeArray<int>(length, Allocator.Persistent);
            using var second = new NativeArray<int>(length, Allocator.Persistent);
            try
            {
                var firstHandle = new ReadSetJob { Set = set, Output = first }.Schedule(length, 16);
                var secondHandle = new ReadSetJob { Set = set, Output = second }.Schedule(length, 16);
                firstHandle.Complete();
                secondHandle.Complete();
                for (int i = 0; i < length; i++)
                {
                    int key = i & 63;
                    int expected = (key & 1) == 0 ? key : -1;
                    Assert.Equal(expected, first[i]);
                    Assert.Equal(expected, second[i]);
                }

                Assert.True(set.Add(77));
                Assert.True(set.Contains(77));
            }
            finally
            {
                set.Dispose();
            }
        }

        private static byte[] GetSnapshot(NativeHashSet<int> set)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                set.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static NativeHashSet<int> ReadSnapshot(byte[] bytes)
        {
            var set = default(NativeHashSet<int>);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            set.ReadSnapshot(reader);
            return set;
        }
    }
}
