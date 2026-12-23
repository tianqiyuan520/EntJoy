using System;
using System.IO;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [ECSComponentLifecycle]
    public partial struct NativeReferenceHolder : IComponentData
    {
        public NativeReference<int> Reference;
    }

    public class NativeReferenceTests
    {
        private struct ReadReferenceJob : IJobParallelFor
        {
            public NativeReference<int> Reference;
            public NativeArray<int> Output;

            public void Execute(int index)
            {
                System.Threading.Thread.SpinWait(4);
                Output[index] = Reference.Value + index;
            }
        }

        static NativeReferenceTests()
        {
            TestBackend.EnsureInitialized();
        }

        [Fact]
        public unsafe void ValueSetGetAndDisposeAreChecked()
        {
            var reference = new NativeReference<int>(42, Allocator.Persistent);
            Assert.True(reference.IsCreated);
            Assert.Equal(1, reference.Length);
            Assert.True(reference.GetUnsafePtr() != null);
            Assert.Equal(42, reference.Value);

            reference.Value = 73;
            Assert.Equal(73, reference.Value);

            reference.Dispose();
            Assert.False(reference.IsCreated);
            Assert.Throws<InvalidOperationException>(() => _ = reference.Value);
            Assert.Throws<InvalidOperationException>(() => reference.Value = 1);
            reference.Dispose();
        }

        [Fact]
        public void CopyOwnsIndependentStorage()
        {
            var source = new NativeReference<int>(11, Allocator.Persistent);
            var destination = default(NativeReference<int>);
            destination.OnCopy(in source, ref destination);

            Assert.Equal(11, destination.Value);
            destination.Value = 29;
            Assert.Equal(11, source.Value);
            source.Dispose();
            Assert.Equal(29, destination.Value);
            destination.Dispose();
        }

        [Fact]
        public void LifecycleHooksCloneAndRestoreLogicalValue()
        {
            WorldSnapshot snapshot;
            Entity entity;
            using (var source = new World("NativeReferenceSource"))
            {
                var em = source.EntityManager;
                entity = em.NewEntity(typeof(NativeReferenceHolder));
                em.Set(entity, new NativeReferenceHolder
                {
                    Reference = new NativeReference<int>(41, Allocator.Persistent),
                });

                Entity clone = Assert.Single(source.CloneEntities(new[] { entity }));
                em.GetComponent<NativeReferenceHolder>(clone).Reference.Value = 77;
                Assert.Equal(77, em.GetComponent<NativeReferenceHolder>(clone).Reference.Value);
                Assert.Equal(41, em.GetComponent<NativeReferenceHolder>(entity).Reference.Value);

                snapshot = source.TakeSnapshot();
                em.GetComponent<NativeReferenceHolder>(entity).Reference.Value = 99;
            }

            using var target = new World("NativeReferenceTarget");
            target.Restore(snapshot);
            var restored = target.EntityManager.GetComponent<NativeReferenceHolder>(entity);
            Assert.Equal(41, restored.Reference.Value);
        }

        [Fact]
        public void SnapshotRoundTripAllocatesIndependentReference()
        {
            var original = new NativeReference<long>(0x1234567890, Allocator.TempJob);
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                original.WriteSnapshot(writer);
            stream.Position = 0;
            var restored = default(NativeReference<long>);
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                restored.ReadSnapshot(reader);

            Assert.Equal(0x1234567890, restored.Value);
            restored.Value = 5;
            Assert.Equal(0x1234567890, original.Value);
            original.Dispose();
            Assert.Equal(5, restored.Value);
            restored.Dispose();
        }

        [Fact]
        public void ParallelJobsCanReadReference()
        {
            const int length = 64;
            var reference = new NativeReference<int>(37, Allocator.Persistent);
            using var first = new NativeArray<int>(length, Allocator.Persistent);
            using var second = new NativeArray<int>(length, Allocator.Persistent);
            try
            {
                var firstHandle = new ReadReferenceJob { Reference = reference, Output = first }.Schedule(length, 8);
                var secondHandle = new ReadReferenceJob { Reference = reference, Output = second }.Schedule(length, 8);
                firstHandle.Complete();
                secondHandle.Complete();

                for (int i = 0; i < length; i++)
                {
                    Assert.Equal(37 + i, first[i]);
                    Assert.Equal(37 + i, second[i]);
                }

                reference.Value = 50;
                Assert.Equal(50, reference.Value);
            }
            finally
            {
                reference.Dispose();
            }
        }
    }
}
