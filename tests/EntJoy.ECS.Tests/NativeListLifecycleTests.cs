using System;
using System.Collections.Generic;
using System.IO;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class NativeListLifecycleTests
    {
        [Fact]
        public void MutationsMatchManagedListSequence()
        {
            using var list = new NativeList<int>(1, Allocator.Persistent);
            var expected = new List<int>();
            list.Add(7); expected.Add(7);
            list.Add(9); expected.Add(9);
            list.Insert(1, 8); expected.Insert(1, 8);
            list.Insert(0, 5); expected.Insert(0, 5);
            list.RemoveAt(1); expected.RemoveAt(1);
            RemoveAtSwapBack(list, 1);
            RemoveAtSwapBack(expected, 1);
            list.Add(13); expected.Add(13);
            list.Resize(9, NativeArrayOptions.ClearMemory);
            Assert.Equal(new[] { 5, 9, 13, 0, 0, 0, 0, 0, 0 }, list.AsReadOnlySpan().ToArray());
            list.Resize(3, NativeArrayOptions.UninitializedMemory);
            Assert.Equal(new[] { 5, 9, 13 }, list.AsReadOnlySpan().ToArray());
            RemoveAtSwapBack(list, 2);
            RemoveAtSwapBack(list, 0);
            Assert.Equal(new[] { 9 }, list.AsReadOnlySpan().ToArray());
            list.Clear();
            expected.Clear();
            Assert.Equal(0, list.Length);
            Assert.True(list.Capacity >= 9);
            Assert.Empty(expected);

            var native = new NativeList<int>(1, Allocator.Persistent);
            try
            {
                native.Add(7);
                native.Add(9);
                native.Insert(1, 8);
                native.Insert(0, 5);
                native.RemoveAt(1);
                native.RemoveAtSwapBack(1);
                native.Add(13);
                native.Resize(9, NativeArrayOptions.ClearMemory);
                native.Resize(3, NativeArrayOptions.UninitializedMemory);
                native.RemoveAtSwapBack(2);
                native.RemoveAtSwapBack(0);
                var managedEquivalent = new List<int> { 7, 9 };
                managedEquivalent.Insert(1, 8);
                managedEquivalent.Insert(0, 5);
                managedEquivalent.RemoveAt(1);
                RemoveAtSwapBack(managedEquivalent, 1);
                managedEquivalent.Add(13);
                managedEquivalent.AddRange(new[] { 0, 0, 0, 0, 0, 0 });
                managedEquivalent.RemoveRange(3, 6);
                RemoveAtSwapBack(managedEquivalent, 2);
                RemoveAtSwapBack(managedEquivalent, 0);
                Assert.Equal(managedEquivalent, native.AsReadOnlySpan().ToArray());
            }
            finally { native.Dispose(); }
        }

        [Fact]
        public void InvalidOperationsThrowWithoutChangingState()
        {
            using var list = new NativeList<int>(4, Allocator.Persistent);
            list.Add(11);
            list.Add(22);
            int capacity = list.Capacity;
            var snapshot = list.AsReadOnlySpan().ToArray();
            Assert.Throws<ArgumentOutOfRangeException>(() => list.Insert(-1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.Insert(3, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveAt(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveAt(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveAtSwapBack(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.RemoveAtSwapBack(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.Resize(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => list.EnsureCapacity(-1));
            Assert.Throws<OverflowException>(() => list.EnsureCapacity(int.MaxValue));
            Assert.Equal(capacity, list.Capacity);
            Assert.Equal(snapshot, list.AsReadOnlySpan().ToArray());
        }

        [Fact]
        public void ViewsSurviveInPlaceMutationAndInvalidateOnReplacement()
        {
            using var list = new NativeList<int>(4, Allocator.Persistent);
            var alias = list;
            alias.Add(1);
            alias.Add(3);
            var view = alias.AsArray();
            alias.Insert(1, 2);
            alias.RemoveAtSwapBack(0);
            Assert.True(view.IsCreated);
            Assert.Equal(2, alias.Length);
            alias.Clear();
            Assert.True(view.IsCreated);
            alias.EnsureCapacity(4);
            Assert.True(view.IsCreated);
            alias.EnsureCapacity(32);
            Assert.False(view.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => view.ToArray());
            alias.TrimExcess();
            Assert.Equal(0, alias.Capacity);
            Assert.True(alias.IsCreated);
        }

        [Fact]
        public void CloneAndOnCopyOwnIndependentBuffers()
        {
            using var source = new NativeList<int>(8, Allocator.Persistent);
            source.Add(10);
            source.Add(20);
            using var clone = source.Clone();
            Assert.Equal(source.Capacity, clone.Capacity);
            Assert.Equal(new[] { 10, 20 }, clone.AsReadOnlySpan().ToArray());

            var copied = default(NativeList<int>);
            copied.OnCopy(source, ref copied);
            Assert.Equal(new[] { 10, 20 }, copied.AsReadOnlySpan().ToArray());
            source.Add(30);
            Assert.Equal(2, clone.Length);
            Assert.Equal(2, copied.Length);
            clone.Dispose();
            Assert.Equal(new[] { 10, 20, 30 }, source.AsReadOnlySpan().ToArray());
            Assert.Equal(new[] { 10, 20 }, copied.AsReadOnlySpan().ToArray());
            copied.Dispose();
            Assert.Equal(new[] { 10, 20, 30 }, source.AsReadOnlySpan().ToArray());

            var empty = default(NativeList<int>);
            var unused = empty.Clone();
            Assert.False(unused.IsCreated);
            var staleCopy = default(NativeList<int>);
            empty.OnCopy(in empty, ref staleCopy);
            Assert.False(staleCopy.IsCreated);
        }

        [Fact]
        public void SnapshotRestoresLogicalElementsIntoIndependentList()
        {
            using var source = new NativeList<int>(16, Allocator.Persistent);
            source.Add(4);
            source.Add(8);
            source.Add(15);
            var buffer = new MemoryStream();
            using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                source.WriteSnapshot(writer);

            var bytes = buffer.ToArray();
            using var target = new NativeList<int>(64, Allocator.Persistent);
            target.Add(-1);
            var oldAlias = target;
            var oldView = target.AsArray();
            buffer.Position = 0;
            using (var reader = new BinaryReader(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                target.ReadSnapshot(reader);

            Assert.Equal(new[] { 4, 8, 15 }, target.AsReadOnlySpan().ToArray());
            Assert.Equal(3, target.Capacity);
            Assert.False(oldAlias.IsCreated);
            Assert.False(oldView.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => oldView.ToArray());
            Assert.Throws<ObjectDisposedException>(() => oldAlias.Add(1));
            var restoredBytes = Serialize(target);
            Assert.Equal(bytes, restoredBytes);
            target.Add(16);
            Assert.Equal(new[] { 4, 8, 15, 16 }, target.AsReadOnlySpan().ToArray());
            Assert.Equal(3, source.Length);
            source.Dispose();
            Assert.False(source.Clone().IsCreated);
            Assert.Equal(new[] { 4, 8, 15, 16 }, target.AsReadOnlySpan().ToArray());
        }

        [Fact]
        public void InvalidSnapshotLeavesTargetAndViewsUntouched()
        {
            using var source = new NativeList<int>(4, Allocator.Persistent);
            source.Add(7);
            source.Add(8);
            var writerBuffer = new MemoryStream();
            using (var writer = new BinaryWriter(writerBuffer, System.Text.Encoding.UTF8, leaveOpen: true))
                source.WriteSnapshot(writer);
            var full = writerBuffer.ToArray();

            using var target = new NativeList<int>(4, Allocator.Persistent);
            target.Add(42);
            var alias = target;
            var view = target.AsArray();
            using (var reader = new BinaryReader(new MemoryStream(full, 0, 4), System.Text.Encoding.UTF8))
            {
                Assert.Throws<EndOfStreamException>(() => target.ReadSnapshot(reader));
            }
            Assert.Equal(new[] { 42 }, target.AsReadOnlySpan().ToArray());
            Assert.True(alias.IsCreated);
            Assert.True(view.IsCreated);

            using (var reader = new BinaryReader(new MemoryStream(full, 0, full.Length - 2), System.Text.Encoding.UTF8))
            {
                Assert.Throws<EndOfStreamException>(() => target.ReadSnapshot(reader));
            }
            Assert.Equal(new[] { 42 }, target.AsReadOnlySpan().ToArray());
            Assert.True(view.IsCreated);

            var badLength = new MemoryStream();
            using (var bw = new BinaryWriter(badLength, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(unchecked((int)0xB24C534A));
                bw.Write(1);
                bw.Write(-1);
            }
            badLength.Position = 0;
            using (var reader = new BinaryReader(badLength, System.Text.Encoding.UTF8))
                Assert.Throws<InvalidDataException>(() => target.ReadSnapshot(reader));
            Assert.Equal(new[] { 42 }, target.AsReadOnlySpan().ToArray());
            Assert.True(view.IsCreated);
        }

        private static byte[] Serialize(NativeList<int> list)
        {
            var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                list.WriteSnapshot(writer);
            return stream.ToArray();
        }

        private static void RemoveAtSwapBack(List<int> list, int index)
        {
            int last = list.Count - 1;
            if (index != last) list[index] = list[last];
            list.RemoveAt(last);
        }

        private static void RemoveAtSwapBack(NativeList<int> list, int index)
        {
            list.RemoveAtSwapBack(index);
        }

    }
}
