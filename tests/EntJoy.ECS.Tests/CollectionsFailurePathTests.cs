using System;
using System.IO;
using System.Reflection;
using System.Text;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [CollectionDefinition(nameof(CollectionsFailureInjectionCollection), DisableParallelization = true)]
    public class CollectionsFailureInjectionCollection
    {
    }

    [Collection(nameof(CollectionsFailureInjectionCollection))]
    public class CollectionsFailurePathTests
    {
        private const nint FakeJobContext = 0x5A5A5A5A;

        [Fact]
        public void NativeListClone_RejectsActiveJobWriter()
        {
            using var list = new NativeList<int>(4, Allocator.Persistent);
            list.Add(10);
            list.Add(20);
            AtomicSafetyHandle handle = GetListSafety(list);

            RegisterWriter(handle);
            try
            {
                var error = Assert.Throws<InvalidOperationException>(() => list.Clone());
                Assert.Contains("active job", error.Message);
            }
            finally
            {
                ReleaseWriter();
            }

            using var clone = list.Clone();
            Assert.Equal(new[] { 10, 20 }, clone.AsReadOnlySpan().ToArray());
            clone.Add(30);
            Assert.Equal(2, list.Length);
        }

        [Fact]
        public void NativeReferenceReadSnapshot_DisposesCandidateWhenOldValueDisposeFails()
        {
            using var source = new NativeReference<int>(42, Allocator.Persistent);
            using var reference = new NativeReference<int>(5, Allocator.Persistent);
            byte[] bytes = Serialize(source);
            AtomicSafetyHandle handle = GetReferenceSafety(reference);

            RegisterWriter(handle);
            try
            {
                PersistentAllocator.Stats before = PersistentAllocator.GetStats();
                using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
                var error = Assert.Throws<InvalidOperationException>(() => reference.ReadSnapshot(reader));
                Assert.Contains("active job", error.Message);
                PersistentAllocator.Stats after = PersistentAllocator.GetStats();
                int allocated = after.Allocs - before.Allocs;
                int freed = after.Frees - before.Frees;
                Assert.True(allocated > 0);
                Assert.Equal(allocated, freed);
            }
            finally
            {
                ReleaseWriter();
            }

            Assert.Equal(5, reference.Value);
            using (var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8))
                reference.ReadSnapshot(reader);
            Assert.Equal(42, reference.Value);
        }

        private static void RegisterWriter(AtomicSafetyHandle handle)
        {
            JobIdentity.SetCurrentContext(FakeJobContext);
            try { SafetyHandleManager.CheckWriteAndThrow(handle); }
            finally { JobIdentity.SetCurrentContext(default); }
        }

        private static void ReleaseWriter()
        {
            JobIdentity.SetCurrentContext(FakeJobContext);
            try { SafetyHandleManager.ReleaseJobDeclarations(FakeJobContext); }
            finally { JobIdentity.SetCurrentContext(default); }
        }

        private static byte[] Serialize(NativeReference<int> reference)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                reference.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static AtomicSafetyHandle GetListSafety<T>(NativeList<T> list) where T : unmanaged
        {
            var field = typeof(NativeList<T>).GetField("_safety", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            object boxed = list;
            return (AtomicSafetyHandle)field.GetValue(boxed)!;
        }

        private static AtomicSafetyHandle GetReferenceSafety<T>(NativeReference<T> reference) where T : unmanaged
        {
            var valueField = typeof(NativeReference<T>).GetField("_value", BindingFlags.Instance | BindingFlags.NonPublic);
            var safetyField = typeof(NativeArray<T>).GetField("_safety", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(valueField);
            Assert.NotNull(safetyField);
            object boxed = reference;
            object array = valueField!.GetValue(boxed)!;
            return (AtomicSafetyHandle)safetyField!.GetValue(array)!;
        }
    }
}
