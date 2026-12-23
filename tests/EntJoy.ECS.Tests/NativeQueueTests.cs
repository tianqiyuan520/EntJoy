using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [ECSComponentLifecycle]
    public partial struct NativeQueueHolder : IComponentData
    {
        public NativeQueue<int> Items;
    }

    [ECSComponentLifecycle]
    public partial struct NativeRingQueueHolder : IComponentData
    {
        public NativeRingQueue<int> Items;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct QueuePair
    {
        public int A;
        public long B;
    }

    public class NativeQueueTests
    {
        static NativeQueueTests()
        {
            TestBackend.EnsureInitialized();
        }

        [Fact]
        public void GrowableQueueKeepsFifoAcrossGrowthAndWrap()
        {
            using var queue = new NativeQueue<int>(4, Allocator.Persistent);
            Assert.True(queue.IsCreated);
            Assert.Equal(4, queue.Capacity);
            Assert.Equal(0, queue.Count);
            Assert.True(queue.IsEmpty);
            Assert.False(queue.TryDequeue(out int emptyValue));
            Assert.Equal(0, emptyValue);
            Assert.False(queue.TryPeek(out _));
            Assert.Throws<InvalidOperationException>(() => queue.Dequeue());
            Assert.Throws<InvalidOperationException>(() => queue.Peek());

            for (int i = 0; i < 1000; i++)
                queue.Enqueue(i);
            Assert.Equal(1000, queue.Count);
            Assert.True(queue.Capacity >= 1024);
            Assert.Equal(0, queue.Peek());
            for (int i = 0; i < 1000; i++)
            {
                Assert.True(queue.TryDequeue(out int value));
                Assert.Equal(i, value);
            }
            Assert.Equal(0, queue.Count);
            Assert.True(queue.IsEmpty);
            Assert.Throws<InvalidOperationException>(() => queue.Dequeue());

            for (int i = 0; i < 200; i++)
                queue.Enqueue(i + 1000);
            for (int i = 0; i < 200; i++)
                Assert.Equal(i + 1000, queue.Dequeue());
            Assert.Equal(0, queue.Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeQueue<int>(-1));

            using var defaultAllocator = new NativeQueue<long>();
            Assert.True(defaultAllocator.IsCreated);
            defaultAllocator.Enqueue(42L);
            Assert.Equal(42L, defaultAllocator.Dequeue());
        }

        [Fact]
        public void GrowableQueueAliasesShareStateAndRejectDisuse()
        {
            var queue = new NativeQueue<int>(4, Allocator.Persistent);
            var alias = queue;
            queue.Enqueue(1);
            alias.Enqueue(2);
            Assert.Equal(2, queue.Count);
            Assert.Equal(1, alias.Dequeue());
            Assert.Equal(2, queue.Dequeue());
            queue.Enqueue(3);
            alias.Enqueue(4);
            queue.Clear();
            Assert.True(alias.IsEmpty);
            Assert.Equal(0, alias.Count);
            alias.Enqueue(9);
            Assert.Equal(9, queue.Dequeue());

            queue.Dispose();
            Assert.False(alias.IsCreated);
            Assert.Equal(0, alias.Count);
            Assert.Throws<InvalidOperationException>(() => alias.Enqueue(5));
            alias.Dispose();
            queue.Dispose();

            var empty = default(NativeQueue<int>);
            Assert.Equal(0, empty.Count);
            Assert.False(empty.IsCreated);
            Assert.Throws<InvalidOperationException>(() => empty.Enqueue(1));
            empty.Dispose();
        }

        [Theory]
        [InlineData(Allocator.Temp)]
        [InlineData(Allocator.TempJob)]
        public void GrowableQueueTempAllocatorsOwnStorage(Allocator allocator)
        {
            var queue = new NativeQueue<int>(2, allocator);
            try
            {
                for (int i = 0; i < 20; i++)
                    queue.Enqueue(i);
                Assert.Equal(20, queue.Count);
                for (int i = 0; i < 20; i++)
                    Assert.Equal(i, queue.Dequeue());
            }
            finally
            {
                queue.Dispose();
            }
            Assert.False(queue.IsCreated);
        }

        [Fact]
        public void GrowableQueueSnapshotIsFifoAndIndependentOfCapacityOrHead()
        {
            using var first = new NativeQueue<int>(4, Allocator.Persistent);
            for (int i = 0; i < 20; i++)
                first.Enqueue(i);
            for (int i = 0; i < 5; i++)
                first.Dequeue();
            using var second = new NativeQueue<int>(64, Allocator.Persistent);
            for (int i = 5; i < 20; i++)
                second.Enqueue(i);

            Assert.NotEqual(first.Capacity, second.Capacity);
            byte[] snapshot = Snapshot(first);
            Assert.Equal(snapshot, Snapshot(second));

            var restored = default(NativeQueue<int>);
            using var snapshotReader = BytesReader(snapshot);
            restored.ReadSnapshot(snapshotReader);
            try
            {
                Assert.Equal(15, restored.Count);
                for (int i = 5; i < 20; i++)
                    Assert.Equal(i, restored.Dequeue());
                restored.Enqueue(99);
                Assert.Equal(15, first.Count);
                Assert.Equal(5, first.Dequeue());
                Assert.Equal(99, restored.Dequeue());
            }
            finally
            {
                restored.Dispose();
            }
        }

        [Fact]
        public void TruncatedGrowableQueueSnapshotLeavesExistingQueueIntact()
        {
            using var queue = new NativeQueue<int>(4, Allocator.Persistent);
            queue.Enqueue(7);
            queue.Enqueue(8);
            byte[] snapshot = Snapshot(queue);
            using var stream = new MemoryStream(snapshot, 0, snapshot.Length - 1);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            Assert.Throws<EndOfStreamException>(() => queue.ReadSnapshot(reader));
            Assert.Equal(2, queue.Count);
            Assert.Equal(7, queue.Dequeue());
            Assert.Equal(8, queue.Dequeue());
        }

        [Fact]
        public void GrowableQueueLifecycleClonesAndRestoresFifo()
        {
            WorldSnapshot snapshot;
            Entity originalEntity;
            Entity clone;
            byte[] originalExpected = SnapshotOfQueue(2, 3);
            byte[] cloneExpected = SnapshotOfQueue(2, 3, 4);
            using (var source = new World("NativeQueueSource"))
            {
                var em = source.EntityManager;
                originalEntity = em.NewEntity(typeof(NativeQueueHolder));
                var queue = new NativeQueue<int>(4, Allocator.Persistent);
                queue.Enqueue(1);
                queue.Enqueue(2);
                queue.Enqueue(3);
                Assert.Equal(1, queue.Dequeue());
                em.Set(originalEntity, new NativeQueueHolder { Items = queue });

                clone = Assert.Single(source.CloneEntities(new[] { originalEntity }));
                var cloneView = em.GetComponent<NativeQueueHolder>(clone);
                cloneView.Items.Enqueue(4);
                Assert.Equal(cloneExpected, Snapshot(em.GetComponent<NativeQueueHolder>(clone).Items));
                Assert.Equal(originalExpected, Snapshot(em.GetComponent<NativeQueueHolder>(originalEntity).Items));

                snapshot = source.TakeSnapshot();
                var mutateView = em.GetComponent<NativeQueueHolder>(originalEntity);
                Assert.Equal(2, mutateView.Items.Dequeue());
                mutateView.Items.Enqueue(9);
            }
            using var target = new World("NativeQueueTarget");
            target.Restore(snapshot);
            Assert.Equal(originalExpected, Snapshot(target.EntityManager.GetComponent<NativeQueueHolder>(originalEntity).Items));
            Assert.Equal(cloneExpected, Snapshot(target.EntityManager.GetComponent<NativeQueueHolder>(clone).Items));
        }

        [Fact]
        public void GrowableQueueStoresMultiWordUnmanagedElements()
        {
            using var queue = new NativeQueue<QueuePair>(1, Allocator.Persistent);
            queue.Enqueue(new QueuePair { A = 3, B = 0x123456789L });
            queue.Enqueue(new QueuePair { A = 5, B = 77L });
            var value = queue.Dequeue();
            Assert.Equal(3, value.A);
            Assert.Equal(0x123456789L, value.B);
            value = queue.Dequeue();
            Assert.Equal(5, value.A);
            Assert.Equal(77L, value.B);
        }

        private static NativeQueue<int> MakeQueue(params int[] values)
        {
            var queue = new NativeQueue<int>(4, Allocator.Persistent);
            foreach (int value in values)
                queue.Enqueue(value);
            return queue;
        }

        private static byte[] SnapshotOfQueue(params int[] values)
        {
            using var queue = MakeQueue(values);
            return Snapshot(queue);
        }

        private static byte[] Snapshot(NativeQueue<int> queue)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                queue.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static BinaryReader BytesReader(byte[] bytes)
        {
            var stream = new MemoryStream(bytes, writable: false);
            return new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        }
    }

    public class NativeRingQueueTests
    {
        static NativeRingQueueTests()
        {
            TestBackend.EnsureInitialized();
        }

        [Fact]
        public void BoundedQueueReportsFullEmptyAndWrapsFifo()
        {
            using var queue = new NativeRingQueue<int>(3, Allocator.Persistent);
            Assert.True(queue.IsCreated);
            Assert.Equal(3, queue.Capacity);
            Assert.Equal(0, queue.Count);
            Assert.True(queue.IsEmpty);
            Assert.False(queue.IsFull);
            Assert.False(queue.TryPeek(out int peekEmpty));
            Assert.Equal(0, peekEmpty);
            Assert.False(queue.TryDequeue(out int emptyValue));
            Assert.Equal(0, emptyValue);
            Assert.Throws<InvalidOperationException>(() => queue.Peek());
            Assert.Throws<InvalidOperationException>(() => queue.Dequeue());

            Assert.True(queue.TryEnqueue(1));
            Assert.True(queue.TryEnqueue(2));
            Assert.True(queue.TryEnqueue(3));
            Assert.True(queue.IsFull);
            Assert.Equal(3, queue.Count);
            Assert.False(queue.TryEnqueue(4));
            Assert.Throws<InvalidOperationException>(() => queue.Enqueue(4));
            Assert.Equal(1, queue.Peek());
            Assert.Equal(1, queue.Dequeue());
            Assert.True(queue.TryEnqueue(4));
            Assert.True(queue.TryEnqueue(5) == false);
            Assert.False(queue.TryEnqueue(5));
            Assert.Equal(2, queue.Dequeue());
            Assert.Equal(3, queue.Dequeue());
            Assert.Equal(4, queue.Dequeue());
            Assert.Equal(0, queue.Count);
            Assert.True(queue.IsEmpty);
            Assert.False(queue.TryPeek(out _));

            for (int i = 0; i < 100; i++)
            {
                Assert.True(queue.TryEnqueue(i));
                Assert.True(queue.TryEnqueue(i + 1000));
                Assert.Equal(i, queue.Dequeue());
                Assert.Equal(i + 1000, queue.Dequeue());
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeRingQueue<int>(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeRingQueue<int>(-2));

            using var range = new NativeRingQueue<long>(2);
            Assert.True(range.TryEnqueue(9L));
            Assert.Equal(9L, range.Dequeue());
        }

        [Fact]
        public void RingQueueAliasesShareStateAndRejectDisuse()
        {
            var queue = new NativeRingQueue<int>(3, Allocator.Persistent);
            var alias = queue;
            Assert.True(queue.TryEnqueue(1));
            Assert.True(alias.TryEnqueue(2));
            Assert.Equal(2, queue.Count);
            Assert.Equal(1, alias.Dequeue());
            Assert.Equal(2, queue.Peek());
            queue.Clear();
            Assert.Equal(0, alias.Count);
            Assert.True(alias.IsEmpty);
            Assert.True(alias.TryEnqueue(9));
            Assert.Equal(9, queue.Dequeue());

            queue.Dispose();
            Assert.False(alias.IsCreated);
            Assert.Equal(0, alias.Count);
            Assert.Equal(0, alias.Capacity);
            Assert.Throws<InvalidOperationException>(() => alias.TryEnqueue(5));
            Assert.Throws<InvalidOperationException>(() => alias.TryDequeue(out _));
            alias.Dispose();
            queue.Dispose();

            var empty = default(NativeRingQueue<int>);
            Assert.False(empty.IsCreated);
            Assert.Equal(0, empty.Count);
            Assert.True(empty.IsEmpty);
            Assert.Throws<InvalidOperationException>(() => empty.TryEnqueue(1));
            empty.Dispose();
        }

        [Theory]
        [InlineData(Allocator.Temp)]
        [InlineData(Allocator.TempJob)]
        public void RingQueueTempAllocatorsOwnStorage(Allocator allocator)
        {
            var queue = new NativeRingQueue<int>(2, allocator);
            try
            {
                Assert.True(queue.TryEnqueue(10));
                Assert.True(queue.TryEnqueue(20));
                Assert.False(queue.TryEnqueue(30));
                Assert.Equal(10, queue.Dequeue());
                Assert.Equal(20, queue.Dequeue());
            }
            finally
            {
                queue.Dispose();
            }
            Assert.False(queue.IsCreated);
        }

        [Fact]
        public void RingQueueSnapshotIsLogicalFifoAndIncludesCapacity()
        {
            using var wrapped = new NativeRingQueue<int>(3, Allocator.Persistent);
            wrapped.Enqueue(1);
            wrapped.Enqueue(2);
            wrapped.Enqueue(3);
            Assert.Equal(1, wrapped.Dequeue());
            using var sequential = new NativeRingQueue<int>(3, Allocator.Persistent);
            sequential.Enqueue(2);
            sequential.Enqueue(3);
            using var larger = new NativeRingQueue<int>(4, Allocator.Persistent);
            larger.Enqueue(2);
            larger.Enqueue(3);

            byte[] snapshot = Snapshot(wrapped);
            Assert.Equal(snapshot, Snapshot(sequential));
            Assert.NotEqual(snapshot, Snapshot(larger));

            var restored = default(NativeRingQueue<int>);
            using var snapshotReader = BytesReader(snapshot);
            restored.ReadSnapshot(snapshotReader);
            try
            {
                Assert.Equal(3, restored.Capacity);
                Assert.Equal(2, restored.Count);
                Assert.True(restored.TryEnqueue(4));
                Assert.False(restored.TryEnqueue(5));
                Assert.Equal(2, restored.Dequeue());
                Assert.Equal(3, restored.Dequeue());
                Assert.Equal(4, restored.Dequeue());
                Assert.True(restored.IsEmpty);
                Assert.True(wrapped.TryEnqueue(8));
                Assert.Equal(2, wrapped.Dequeue());
                Assert.Equal(3, wrapped.Dequeue());
                Assert.Equal(8, wrapped.Dequeue());
                Assert.Equal(0, restored.Count);
            }
            finally
            {
                restored.Dispose();
            }
        }

        [Fact]
        public void TruncatedRingQueueSnapshotLeavesExistingQueueIntact()
        {
            using var queue = new NativeRingQueue<int>(2, Allocator.Persistent);
            queue.Enqueue(7);
            queue.Enqueue(8);
            byte[] snapshot = Snapshot(queue);
            using var stream = new MemoryStream(snapshot, 0, snapshot.Length - 1);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            Assert.Throws<EndOfStreamException>(() => queue.ReadSnapshot(reader));
            Assert.Equal(2, queue.Count);
            Assert.Equal(7, queue.Dequeue());
            Assert.Equal(8, queue.Dequeue());
        }

        [Fact]
        public void RingQueueLifecycleClonesAndRestoresLogicalFifo()
        {
            WorldSnapshot snapshot;
            Entity originalEntity;
            Entity clone;
            byte[] originalExpected = SnapshotOfRing(4, 1, 2, 3);
            byte[] cloneExpected = SnapshotOfRing(4, 1, 2, 3, 4);
            using (var source = new World("NativeRingQueueSource"))
            {
                var em = source.EntityManager;
                originalEntity = em.NewEntity(typeof(NativeRingQueueHolder));
                var queue = MakeRing(4, 1, 2, 3);
                em.Set(originalEntity, new NativeRingQueueHolder { Items = queue });

                clone = Assert.Single(source.CloneEntities(new[] { originalEntity }));
                var cloneView = em.GetComponent<NativeRingQueueHolder>(clone);
                cloneView.Items.Enqueue(4);
                Assert.True(cloneView.Items.IsFull);
                Assert.Equal(originalExpected, Snapshot(em.GetComponent<NativeRingQueueHolder>(originalEntity).Items));
                Assert.Equal(cloneExpected, Snapshot(em.GetComponent<NativeRingQueueHolder>(clone).Items));

                snapshot = source.TakeSnapshot();
                var mutateView = em.GetComponent<NativeRingQueueHolder>(originalEntity);
                Assert.Equal(1, mutateView.Items.Dequeue());
                mutateView.Items.Enqueue(9);
            }
            using var target = new World("NativeRingQueueTarget");
            target.Restore(snapshot);
            Assert.Equal(originalExpected, Snapshot(target.EntityManager.GetComponent<NativeRingQueueHolder>(originalEntity).Items));
            Assert.Equal(cloneExpected, Snapshot(target.EntityManager.GetComponent<NativeRingQueueHolder>(clone).Items));
        }

        [Fact]
        public void RingQueueStoresMultiWordUnmanagedElements()
        {
            using var queue = new NativeRingQueue<QueuePair>(2, Allocator.Persistent);
            Assert.True(queue.TryEnqueue(new QueuePair { A = 3, B = 0x123456789L }));
            Assert.True(queue.TryEnqueue(new QueuePair { A = 5, B = 77L }));
            Assert.False(queue.TryEnqueue(new QueuePair { A = 9, B = 9L }));
            var value = queue.Dequeue();
            Assert.Equal(3, value.A);
            Assert.Equal(0x123456789L, value.B);
            Assert.True(queue.TryEnqueue(new QueuePair { A = 9, B = 9L }));
            value = queue.Dequeue();
            Assert.Equal(5, value.A);
            Assert.Equal(77L, value.B);
            value = queue.Dequeue();
            Assert.Equal(9, value.A);
            Assert.Equal(9L, value.B);
        }

        [Fact]
        public async Task RingQueueSingleProducerAndSingleConsumerRunConcurrently()
        {
            const int total = 100_000;
            using var queue = new NativeRingQueue<int>(64, Allocator.Persistent);
            using var start = new ManualResetEventSlim(false);
            var producer = Task.Factory.StartNew(() =>
            {
                start.Wait();
                for (int i = 0; i < total; i++)
                {
                    while (!queue.TryEnqueue(i))
                        Thread.Yield();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var consumer = Task.Factory.StartNew(() =>
            {
                start.Wait();
                int expected = 0;
                while (expected < total)
                {
                    if (queue.TryDequeue(out int value))
                    {
                        if (value != expected)
                            throw new InvalidOperationException($"SPSC order mismatch: got {value}, expected {expected}.");
                        expected++;
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            start.Set();
            await Task.WhenAll(producer, consumer).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TaskStatus.RanToCompletion, producer.Status);
            Assert.Equal(TaskStatus.RanToCompletion, consumer.Status);
            Assert.Equal(0, queue.Count);
            Assert.True(queue.IsEmpty);
            Assert.True(queue.TryEnqueue(-1));
            Assert.Equal(-1, queue.Dequeue());
        }

        private static NativeRingQueue<int> MakeRing(int capacity, params int[] values)
        {
            var queue = new NativeRingQueue<int>(capacity, Allocator.Persistent);
            foreach (int value in values)
                Assert.True(queue.TryEnqueue(value));
            return queue;
        }

        private static byte[] SnapshotOfRing(int capacity, params int[] values)
        {
            using var queue = MakeRing(capacity, values);
            return Snapshot(queue);
        }

        private static byte[] Snapshot(NativeRingQueue<int> queue)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                queue.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static BinaryReader BytesReader(byte[] bytes)
        {
            var stream = new MemoryStream(bytes, writable: false);
            return new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        }
    }
}
