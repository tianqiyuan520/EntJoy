using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// Collections 层三条 P2 加固（独立验收 F-05 / F-06 / F-07）：
    ///
    /// **F-05**：`NativeArray&lt;T&gt;.ReadOnly.ToArray()` 此前不做安全句柄检查 —— 视图在容器 Dispose
    /// 或帧末 Temp Reset 之后仍能**静默**拷贝已释放内存（索引器与拥有者的 ToArray 都检查，只有这条漏了）。
    ///
    /// **F-06**：容器分配与复用时保留元素类型所需的对齐。
    ///
    /// **F-07**：`NativeList.TrimExcess()` 在空列表上只 `Resize(0)`（只把 Length 置 0，缓冲区仍持有），
    /// 与"容量缩减到 0"的语义不符 —— 曾经很大的列表会一直占着内存。
    /// </summary>
    public class CollectionsHardeningTests
    {
        [Fact]
        public void ReadOnlyToArray_AfterDispose_MustThrow()
        {
            var arr = new NativeArray<int>(4, Allocator.Persistent);
            arr[0] = 42;
            var readOnly = arr.AsReadOnly();
            Assert.Equal(42, readOnly.ToArray()[0]);   // 存活时正常

            arr.Dispose();                             // 视图不延长生命周期

            // 修复前：静默拷贝已释放内存（不抛异常）
            Assert.Throws<ObjectDisposedException>(() => readOnly.ToArray());
        }

        [Fact]
        public void ReadOnlyCopyTo_AllowsLargerDestination()
        {
            var source = new NativeArray<int>(2, Allocator.Persistent);
            source[0] = 7;
            source[1] = 9;
            var readOnly = source.AsReadOnly();
            var array = new int[4];
            var nativeDest = new NativeArray<int>(3, Allocator.Persistent);
            try
            {
                readOnly.CopyTo(array);
                readOnly.CopyTo(nativeDest);

                Assert.Equal(new[] { 7, 9, 0, 0 }, array);
                Assert.Equal(7, nativeDest[0]);
                Assert.Equal(9, nativeDest[1]);
                Assert.Equal(0, nativeDest[2]);
                Assert.Throws<ArgumentException>(() => readOnly.CopyTo(new int[1]));
                var tooSmall = new NativeArray<int>(1, Allocator.Persistent);
                try
                {
                    Assert.Throws<ArgumentException>(() => readOnly.CopyTo(tooSmall));
                }
                finally
                {
                    tooSmall.Dispose();
                }
            }
            finally
            {
                nativeDest.Dispose();
                source.Dispose();
            }
        }

        [Fact]
        public unsafe void SubViewsOfDisposedNativeArray_AreNotCreatedAndUnsafePointersThrow()
        {
            var arr = new NativeArray<int>(4, Allocator.Persistent);
            arr[0] = 7;
            var sub = arr.GetSubArray(0, 2);
            var alias = sub.Reinterpret<uint>();
            var readOnly = arr.AsReadOnly();
            Assert.True(sub.IsCreated);
            Assert.True(alias.IsCreated);

            arr.Dispose();

            Assert.False(sub.IsCreated);
            Assert.False(alias.IsCreated);
            Assert.True(arr.GetUnsafePtr() == null);
            Assert.Throws<ObjectDisposedException>(() => sub.GetUnsafePtr());
            Assert.Throws<ObjectDisposedException>(() => alias.GetUnsafePtr());
            Assert.Throws<ObjectDisposedException>(() => readOnly.GetUnsafeReadOnlyPtr());
            Assert.Throws<ObjectDisposedException>(() => sub.GetSubArray(0, 1));
            Assert.Throws<ObjectDisposedException>(() => alias.Reinterpret<int>());
        }

        [Fact]
        public unsafe void ExternalNativeArrayViews_RemainCreatedAndExposePointer()
        {
            int value = 0;
            var external = NativeArray<int>.FromExternalPtr(&value, 1);
            Assert.True(external.IsCreated);
            Assert.True(external.GetUnsafePtr() == &value);

            var view = NativeArray<int>.CreateView(&value, 1);
            Assert.True(view.IsCreated);
            Assert.True(view.GetUnsafePtr() == &value);
        }

        [Fact]
        public unsafe void ZeroLengthViews_CopyAndToArrayDoNotTouchNullPointers()
        {
            var src = NativeArray<int>.CreateView(null, 0);
            var dst = NativeArray<int>.CreateView(null, 0);
            var array = new int[0];
            src.CopyTo(array);
            src.CopyTo(dst);
            Assert.Empty(src.ToArray());
            src.AsReadOnly().CopyTo(array);
            src.AsReadOnly().CopyTo(dst);
        }

        [Fact]
        public unsafe void ZeroLengthExternalPointerView_IsCreated()
        {
            var external = NativeArray<int>.FromExternalPtr(null, 0);
            Assert.True(external.IsCreated);

            external.Dispose();
            Assert.False(external.IsCreated);
        }

        [Fact]
        public void ZeroLengthOwner_DisposeReleasesAndClearsOwnerState()
        {
            var array = new NativeArray<int>(0, Allocator.Persistent);
            Assert.True(array.IsCreated);
            Assert.True(array.IsOwner);

            array.Dispose();

            Assert.False(array.IsCreated);
            Assert.False(array.IsOwner);
            array.Dispose();
        }

        [Fact]
        public void ArrayCopyArguments_NullThrowsArgumentNullException()
        {
            var source = new NativeArray<int>(2, Allocator.Persistent);
            try
            {
                Assert.Throws<ArgumentNullException>(() => source.CopyTo(null));
                Assert.Throws<ArgumentNullException>(() => source.CopyFrom(null));
                Assert.Throws<ArgumentNullException>(() => NativeArray<int>.Copy(source, (int[])null));
                Assert.Throws<ArgumentNullException>(() => NativeArray<int>.Copy((int[])null, source));
                Assert.Throws<ArgumentNullException>(() => source.AsReadOnly().CopyTo((int[])null));
            }
            finally
            {
                source.Dispose();
            }
        }

        [Fact]
        public void EmptyNativeListAsArray_AfterTrimExcess_RemainsCreated()
        {
            var list = new NativeList<int>(4, Allocator.Persistent);
            try
            {
                list.TrimExcess();
                var view = list.AsArray();
                Assert.True(view.IsCreated);
                Assert.Equal(0, view.Length);
            }
            finally { list.Dispose(); }
        }

        [Fact]
        public unsafe void DisposingViews_InvalidatesOnlyThatViewCopy()
        {
            var arr = new NativeArray<int>(4, Allocator.Persistent);
            var sub = arr.GetSubArray(0, 2);
            var keep = sub;
            sub.Dispose();
            Assert.False(sub.IsCreated);
            Assert.True(keep.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => sub.ToArray());
            Assert.Equal(new[] { 0, 0 }, keep.ToArray());

            int value = 0;
            var external = NativeArray<int>.CreateView(&value, 1);
            external.Dispose();
            Assert.False(external.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => external.ToArray());

            var list = new NativeList<int>(2, Allocator.Persistent);
            try
            {
                var view = list.AsArray();
                view.Dispose();
                Assert.False(view.IsCreated);
                Assert.True(list.IsCreated);
            }
            finally
            {
                list.Dispose();
                arr.Dispose();
            }
        }

        [Fact]
        public unsafe void TempAllocator_Payload_MustBeAtLeast16ByteAligned()
        {
            // 取一个 Temp 容器，检查其 payload 地址对齐（SIMD 元素需要 16/32 字节对齐）
            using var t = new NativeArray<int>(8, Allocator.Temp);
            long addr = (long)t.GetUnsafePtr();
            Assert.Equal(0, addr % 16);
        }

        [Fact]
        public void ExitFrame_WithoutMatchingEnter_ThrowsAndLeavesFrameGateUsable()
        {
            TempAllocator.Reset();
            Assert.Throws<InvalidOperationException>(TempAllocator.ExitFrame);
            TempAllocator.EnterFrame();
            TempAllocator.ExitFrame();
        }

        [Fact]
        public unsafe void OwningStoragePreservesElementAlignmentAcrossGrowthAndReuse()
        {
            const int length = 2048;
            int alignment = ValueAlignment<Vector512<int>>.Bytes;
            var value = Vector512.Create(123);
            for (int pass = 0; pass < 2; pass++)
            {
                using var persistent = new NativeArray<Vector512<int>>(length);
                using var temporary = new NativeArray<Vector512<int>>(length, Allocator.Temp);
                Assert.Equal(0L, (long)persistent.GetUnsafePtr() % alignment);
                Assert.Equal(0L, (long)temporary.GetUnsafePtr() % alignment);
            }

            using var list = new NativeList<Vector512<int>>(1);
            var writableList = list;
            writableList.Add(value);
            writableList.Add(value);
            Assert.Equal(0L, (long)writableList.GetListData()->Ptr % alignment);
            Assert.Equal(123, writableList[1].GetElement(15));

            using var blob = SharedBlobBuilder.Create(value);
            Assert.Equal(0L, (long)Unsafe.AsPointer(ref blob.Value) % alignment);
            Assert.Equal(123, blob.Value.GetElement(15));
        }

        [Fact]
        public void NativeList_TrimExcess_OnEmptyList_MustFreeCapacity()
        {
            var list = new NativeList<int>(16, Allocator.Persistent);
            try
            {
                for (int i = 0; i < 100; i++) list.Add(i);
                Assert.True(list.Capacity >= 100);

                list.Clear();
                Assert.Equal(0, list.Length);

                list.TrimExcess();

                // 修复前：Capacity 仍 ≥100（Resize(0) 不释放缓冲区）
                Assert.Equal(0, list.Capacity);
                Assert.True(list.IsCreated);
                list.Add(7);
                Assert.Equal(7, list[0]);
            }
            finally
            {
                list.Dispose();
            }
        }

        [Fact]
        public void NativeList_OverlappingMovesMatchManagedList()
        {
            using var list = new NativeList<long>(1);
            var alias = list;
            var expected = new System.Collections.Generic.List<long>();
            var random = new Random(42);
            for (int i = 0; i < 1024; i++)
            {
                int index = random.Next(expected.Count + 1);
                alias.Insert(index, i);
                expected.Insert(index, i);
                if (i % 3 == 0)
                {
                    index = random.Next(expected.Count);
                    alias.RemoveAt(index);
                    expected.RemoveAt(index);
                }
            }
            Assert.Equal(expected, list.AsReadOnlySpan().ToArray());
        }
        // TrimExcess 收缩非空列表时必须保留长度：否则数据还在缓冲区里却"消失"（Length=0）。
        [Fact]
        public void NativeList_TrimExcess_OnNonEmptyList_KeepsElements()
        {
            var list = new NativeList<int>(16, Allocator.Persistent);
            try
            {
                for (int i = 0; i < 3; i++) list.Add(i * 10);
                for (int i = 0; i < 40; i++) list.Add(i);   // 撑大容量
                for (int i = 0; i < 40; i++) list.RemoveAt(list.Length - 1);

                list.TrimExcess();

                Assert.Equal(3, list.Length);
                var array = list.AsArray();
                for (int i = 0; i < 3; i++) Assert.Equal(i * 10, array[i]);
            }
            finally
            {
                list.Dispose();
            }
        }

        // 过度释放共享 blob：必须在动计数之前拒绝，不能先对一个已释放的头做原子递减。
        [Fact]
        public void SharedBlob_OverRelease_ThrowsWithoutTouchingFreedHeader()
        {
            var blob = SharedBlob<int>.Create(7);
            var copy = blob;
            blob.Dispose();

            Assert.Throws<InvalidOperationException>(() => copy.Dispose());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void NativeList_BufferReplacementInvalidatesEveryView(int operation)
        {
            using var list = new NativeList<int>(operation == 4 ? 8 : 1);
            // 使用结构体别名扩容，拥有者和数组视图共享同一份状态。
            var alias = list;
            alias.Add(41);
            using var view = alias.AsArray();
            using var slice = view.GetSubArray(0, 1).Reinterpret<uint>();
            var readOnly = view.AsReadOnly();
            Assert.Equal(41, readOnly[0]);
            alias.EnsureCapacity(1);
            Assert.Equal(41, view[0]);
            switch (operation)
            {
                case 0: alias.Add(42); break;
                case 1: alias.Insert(1, 42); break;
                case 2: alias.EnsureCapacity(32); break;
                case 3: alias.Resize(32); break;
                default: alias.TrimExcess(); break;
            }
            Assert.False(view.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => view.ToArray());
            Assert.Throws<ObjectDisposedException>(() => slice.ToArray());
            Assert.Throws<ObjectDisposedException>(() => readOnly.ToArray());
            Assert.Equal(41, list.AsArray()[0]);
        }

        [Fact]
        public void SharedBlob_CloneHasAnIndependentLifetime()
        {
            var first = SharedBlobBuilder.Create(41);
            var alias = first;
            using var clone = first.Clone();
            Assert.Equal(2, clone.RefCount);
            first.Dispose();
            first.Dispose();

            Assert.False(first.IsCreated);
            Assert.False(alias.IsCreated);
            Assert.Throws<ObjectDisposedException>(() => { _ = alias.Value; });
            Assert.Throws<InvalidOperationException>(() => alias.Dispose());
            Assert.Equal(41, clone.Value);
            Assert.Equal(1, clone.RefCount);
        }
    }
}
