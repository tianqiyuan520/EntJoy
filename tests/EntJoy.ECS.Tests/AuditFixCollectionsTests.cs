using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>审计修复回归：快照分配上限、任务安全检查的残余入口、借用状态、参数校验、SharedBlob 值语义、按位键。</summary>
    public class AuditFixCollectionsTests
    {
        private const int ListMagic = 0x324C534A;
        private const int QueueMagic = 0x31514E4A;
        private const int MapMagic = 0x314D484A;
        private const int RingMagic = 0x31524E4A;

        // ---------- CN-8：Borrow(Read) 的子视图/重解释保持只读 ----------
        [Fact]
        public unsafe void BorrowedRead_SubViewAndReinterpret_KeepReadOnlyAccess()
        {
            const int length = 4;
            int* buffer = stackalloc int[length];
            for (int i = 0; i < length; i++) buffer[i] = 7 + i;

            using var token = NativeViewToken.Create();
            var read = NativeArray<int>.Borrow(buffer, length, in token, NativeArrayAccess.Read);
            Assert.Equal(NativeArrayAccess.Read, read.Access);

            var sub = read.GetSubArray(1, 2);
            var bits = sub.Reinterpret<uint>();
            Assert.Equal(NativeArrayAccess.Read, sub.Access);
            Assert.Equal(NativeArrayAccess.Read, bits.Access);
            Assert.Equal(8, sub[0]);
            Assert.Equal(8u, bits[0]);
            Assert.Throws<InvalidOperationException>(() => { sub[0] = 1; });
            Assert.Throws<InvalidOperationException>(() => { bits[0] = 1u; });

            var write = NativeArray<int>.Borrow(buffer, length, in token, NativeArrayAccess.ReadWrite);
            Assert.Equal(NativeArrayAccess.ReadWrite, write.Access);
            Assert.Equal(NativeArrayAccess.ReadWrite, write.GetSubArray(0, 1).Access);
            var writeSlice = write.GetSubArray(0, 1);
            writeSlice[0] = 11;
            Assert.Equal(11, buffer[0]);
        }

        // ---------- CN-9：队列快照写入参数校验 ----------
        [Fact]
        public void QueueSnapshotWriters_RejectNullWriter()
        {
            using var queue = new NativeQueue<int>(4, Allocator.Persistent);
            using var ring = new NativeRingQueue<int>(4, Allocator.Persistent);
            Assert.Throws<ArgumentNullException>(() => queue.WriteSnapshot(null));
            Assert.Throws<ArgumentNullException>(() => ring.WriteSnapshot(null));
        }

        [Fact]
        public void NativeQueueReadSnapshot_RejectsNullReader()
        {
            var empty = default(NativeQueue<int>);
            Assert.Throws<ArgumentNullException>(() => empty.ReadSnapshot(null));
            using var queue = new NativeQueue<int>(4, Allocator.Persistent);
            Assert.Throws<ArgumentNullException>(() => queue.ReadSnapshot(null));
            Assert.True(queue.IsCreated);
        }

        // ---------- CN-2：按头长度分配前先校验剩余载荷与分配上限 ----------
        [Fact]
        public void ListSnapshot_HeaderLargerThanRemainingPayload_IsRejectedBeforeAllocation()
        {
            using var target = new NativeList<int>(4, Allocator.Persistent);
            target.Add(5);
            using var stream = new MemoryStream(Header(ListMagic, 1, 10_000_000), writable: false);
            using var reader = new BinaryReader(stream);
            var error = Assert.Throws<EndOfStreamException>(() => target.ReadSnapshot(reader));
            Assert.Contains("payload", error.Message);
            Assert.Equal(1, target.Length);
            Assert.Equal(5, target[0]);
        }

        [Fact]
        public void SnapshotHeaders_OverAllocationLimit_AreRejectedBeforeAllocation()
        {
            // 十几字节的头声明按字节体积超限（>256MiB 默认上限）；断言都不应真正分配 GB 级缓冲。
            using (var stream = new MemoryStream(Header(ListMagic, 1, 300_000_000), writable: false))
            using (var reader = new BinaryReader(stream))
            {
                var list = default(NativeList<byte>);
                var error = Assert.Throws<InvalidDataException>(() => list.ReadSnapshot(reader));
                Assert.Contains("allocation limit", error.Message);
                Assert.False(list.IsCreated);
            }
            using (var stream = new MemoryStream(Header(MapMagic, 1, 20_000_000), writable: false))
            using (var reader = new BinaryReader(stream))
            {
                var map = default(NativeHashMap<int, int>);
                var error = Assert.Throws<InvalidDataException>(() => map.ReadSnapshot(reader));
                Assert.Contains("allocation limit", error.Message);
                Assert.False(map.IsCreated);
            }
            using (var stream = new MemoryStream(Header(QueueMagic, 1, 100_000_000), writable: false))
            using (var reader = new BinaryReader(stream))
            {
                var queue = default(NativeQueue<int>);
                var error = Assert.Throws<InvalidDataException>(() => queue.ReadSnapshot(reader));
                Assert.Contains("allocation limit", error.Message);
                Assert.False(queue.IsCreated);
            }
            using (var stream = new MemoryStream(Header(RingMagic, 1, 100_000_000, 0), writable: false))
            using (var reader = new BinaryReader(stream))
            {
                var ring = default(NativeRingQueue<int>);
                var error = Assert.Throws<InvalidDataException>(() => ring.ReadSnapshot(reader));
                Assert.Contains("allocation limit", error.Message);
                Assert.False(ring.IsCreated);
            }
        }

        [Fact]
        public void SnapshotWithValidHeaderAndTruncatedPayload_IsRejectedBeforeAllocation()
        {
            // 头声明 4 个 int 但流里没有任何载荷：即使 16 字节分配远低于上限，也必须先被剩余字节校验拦下。
            using var stream = new MemoryStream(Header(RingMagic, 1, 8, 4), writable: false);
            using var reader = new BinaryReader(stream);
            var ring = default(NativeRingQueue<int>);
            var error = Assert.Throws<EndOfStreamException>(() => ring.ReadSnapshot(reader));
            Assert.Contains("payload", error.Message);
            Assert.False(ring.IsCreated);

            // 合法快照仍可往返（剩余字节恰好覆盖载荷）。
            using var source = new NativeList<int>(4, Allocator.Persistent);
            source.Add(1);
            source.Add(2);
            source.Add(3);
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) source.WriteSnapshot(writer);
                bytes = ms.ToArray();
            }
            var restored = default(NativeList<int>);
            using (var rs = new MemoryStream(bytes, writable: false))
            using (var r = new BinaryReader(rs)) restored.ReadSnapshot(r);
            try
            {
                Assert.Equal(3, restored.Length);
                Assert.Equal(new[] { 1, 2, 3 }, restored.AsReadOnlySpan().ToArray());
            }
            finally { restored.Dispose(); }
        }

        [Fact]
        public void NonSeekableSnapshotStream_AppliesAllocationLimit()
        {
            using var stream = new NonSeekableStream(Header(ListMagic, 1, 300_000_000));
            using var reader = new BinaryReader(stream);
            var list = default(NativeList<byte>);
            var error = Assert.Throws<InvalidDataException>(() => list.ReadSnapshot(reader));
            Assert.Contains("allocation limit", error.Message);
            Assert.False(list.IsCreated);
        }

        // ---------- CA-12：原始字节键语义（padding / -0.0 / NaN payload） ----------
        [StructLayout(LayoutKind.Sequential)]
        private struct PaddedKey
        {
            public byte Tag;
            public int Value;
        }

        [Fact]
        public unsafe void NativeHashMap_PaddedKey_BitwiseKeyIncludesPaddingBytes()
        {
            int valueOffset = (int)Marshal.OffsetOf(typeof(PaddedKey), nameof(PaddedKey.Value));
            Assert.True(valueOffset > 1, "expected padding between Tag and Value");
            Assert.Equal(8, Unsafe.SizeOf<PaddedKey>());

            PaddedKey zeroPadding = default;
            zeroPadding.Tag = 1;
            zeroPadding.Value = 42;
            PaddedKey dirtyPadding = zeroPadding;
            byte* raw = (byte*)&dirtyPadding;
            for (int i = 1; i < valueOffset; i++) raw[i] = 0xAB;

            using var map = new NativeHashMap<PaddedKey, int>(4, Allocator.Persistent);
            Assert.True(map.TryAdd(zeroPadding, 10));
            Assert.False(map.TryGetValue(dirtyPadding, out _));
            Assert.True(map.TryAdd(dirtyPadding, 20));
            Assert.Equal(2, map.Count);
            Assert.True(map.TryGetValue(zeroPadding, out int first));
            Assert.Equal(10, first);
        }

        [Fact]
        public void NativeHashMapAndSet_FloatingPointKeys_CompareBitPatterns()
        {
            using var map = new NativeHashMap<float, int>(4, Allocator.Persistent);
            Assert.True(map.TryAdd(-0.0f, 1));
            Assert.False(map.TryGetValue(0.0f, out _));
            Assert.True(map.TryAdd(0.0f, 2));
            Assert.Equal(2, map.Count);

            float nanA = BitConverter.Int32BitsToSingle(0x7FC00001);
            float nanB = BitConverter.Int32BitsToSingle(0x7FC00002);
            using var nanMap = new NativeHashMap<float, int>(4, Allocator.Persistent);
            Assert.True(nanMap.TryAdd(nanA, 1));
            Assert.False(nanMap.TryGetValue(nanB, out _));

            using var set = new NativeHashSet<float>(4, Allocator.Persistent);
            Assert.True(set.Add(-0.0f));
            Assert.False(set.Contains(0.0f));
            Assert.True(set.Add(0.0f));
            Assert.Equal(2, set.Count);
        }

        // ---------- CA-9：SharedBlob 值语义与释放凭据 ----------
        [Fact]
        public void SharedBlob_ValueIsCopy_AndRetainGivesEachCopyItsOwnRelease()
        {
            var original = SharedBlobBuilder.Create(41);
            var alias = original.Retain();
            Assert.Equal(2, original.RefCount);
            Assert.Equal(2, alias.RefCount);

            int copy = original.Value;
            copy = 99;
            Assert.Equal(41, original.Value);

            original.Dispose();
            Assert.False(original.IsCreated);
            Assert.True(alias.IsCreated);
            Assert.Equal(41, alias.Value);
            Assert.True(alias.TryGetValue(out int value));
            Assert.Equal(41, value);

            alias.Dispose();
            Assert.False(alias.IsCreated);
            Assert.False(alias.TryGetValue(out _));
            Assert.Throws<ObjectDisposedException>(() => { _ = alias.Value; });
        }

        private static byte[] Header(int magic, int version, params int[] values)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(magic);
                writer.Write(version);
                foreach (int value in values) writer.Write(value);
            }
            return stream.ToArray();
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly byte[] _data;
            private int _position;

            public NonSeekableStream(byte[] data) => _data = data;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int available = Math.Min(count, _data.Length - _position);
                if (available <= 0) return 0;
                Buffer.BlockCopy(_data, _position, buffer, offset, available);
                _position += available;
                return available;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [CollectionDefinition(nameof(AuditFixCollectionsIsolatedCollection), DisableParallelization = true)]
    public class AuditFixCollectionsIsolatedCollection
    {
    }

    /// <summary>需要独占进程级状态（Temp 回收、分配器池预算、作业声明表、环形队列角色）的回归。</summary>
    [Collection(nameof(AuditFixCollectionsIsolatedCollection))]
    public class AuditFixCollectionsIsolatedTests
    {
        [Fact]
        public unsafe void PersistentAllocator_OwnedFree_RejectsStaleOwnerToken()
        {
            var before = PersistentAllocator.GetStats();
            void* old = PersistentAllocator.AllocOwned(64, 0xA11CEUL);
            Assert.NotEqual(IntPtr.Zero, (IntPtr)old);
            Assert.True(PersistentAllocator.FreeOwned(old, 0xA11CEUL));
            void* current = PersistentAllocator.AllocOwned(64, 0xB0BUL);
            Assert.NotEqual(IntPtr.Zero, (IntPtr)current);
            Assert.False(PersistentAllocator.FreeOwned(current, 0xA11CEUL));
            Assert.True(PersistentAllocator.GetStats().Stale > before.Stale);
            Assert.True(PersistentAllocator.FreeOwned(current, 0xB0BUL));
            PersistentAllocator.TrimPooledMemory();
        }

        [Fact]
        public unsafe void UnsafeList_HeaderLayoutCarriesAllocationToken()
        {
            Assert.Equal(32, sizeof(UnsafeList<int>));
            var list = new UnsafeList<int>(4, Allocator.Persistent);
            try
            {
                Assert.NotEqual(0UL, list.AllocationToken);
            }
            finally
            {
                list.Dispose();
            }
            Assert.Equal(0UL, list.AllocationToken);
            PersistentAllocator.TrimPooledMemory();
        }

        // ---------- CN-1：资源容器 OnCopy 恒为 Persistent，克隆不随 Temp 帧末失效 ----------
        [Fact]
        public void ResourceContainerOnCopy_FromTempHostedSources_AllocatesPersistentCopies()
        {
            TempAllocator.Reset();
            try
            {
                var mapSource = new NativeHashMap<int, int>(4, Allocator.Temp);
                Assert.True(mapSource.TryAdd(1, 10));
                var mapCopy = default(NativeHashMap<int, int>);
                mapCopy.OnCopy(in mapSource, ref mapCopy);

                var setSource = new NativeHashSet<int>(4, Allocator.Temp);
                Assert.True(setSource.Add(5));
                var setCopy = default(NativeHashSet<int>);
                setCopy.OnCopy(in setSource, ref setCopy);

                var queueSource = new NativeQueue<int>(4, Allocator.Temp);
                queueSource.Enqueue(7);
                var queueCopy = default(NativeQueue<int>);
                queueCopy.OnCopy(in queueSource, ref queueCopy);

                var ringSource = new NativeRingQueue<int>(4, Allocator.Temp);
                Assert.True(ringSource.TryEnqueue(8));
                var ringCopy = default(NativeRingQueue<int>);
                ringCopy.OnCopy(in ringSource, ref ringCopy);

                var referenceSource = new NativeReference<int>(9, Allocator.Temp);
                var referenceCopy = default(NativeReference<int>);
                referenceCopy.OnCopy(in referenceSource, ref referenceCopy);

                // 帧末：回收全部 Temp（源随之失效）。
                TempAllocator.Reset();
                Assert.False(mapSource.IsCreated);
                Assert.False(queueSource.IsCreated);
                Assert.False(ringSource.IsCreated);
                Assert.False(referenceSource.IsCreated);

                Assert.True(mapCopy.IsCreated);
                Assert.True(mapCopy.TryGetValue(1, out int mapValue));
                Assert.Equal(10, mapValue);
                Assert.True(setCopy.IsCreated && setCopy.Contains(5));
                Assert.True(queueCopy.IsCreated && queueCopy.Count == 1);
                Assert.Equal(7, queueCopy.Dequeue());
                Assert.True(ringCopy.IsCreated && ringCopy.Count == 1);
                Assert.Equal(8, ringCopy.Dequeue());
                Assert.True(referenceCopy.IsCreated);
                Assert.Equal(9, referenceCopy.Value);

                mapCopy.Dispose();
                setCopy.Dispose();
                queueCopy.Dispose();
                ringCopy.Dispose();
                referenceCopy.Dispose();
            }
            finally
            {
                TempAllocator.Reset();
            }
        }

        // ---------- CA-5：带代次的凭据拒绝陈旧释放，不误释放新拥有者 ----------
        [Fact]
        public unsafe void PersistentAllocator_TrackedFree_RejectsStaleGeneration()
        {
            PersistentAllocator.TrimPooledMemory();
            var first = PersistentAllocator.AllocTracked(64);
            Assert.True(first.IsCreated);
            Assert.True(PersistentAllocator.FreeTracked(first));

            var second = PersistentAllocator.AllocTracked(64);
            try
            {
                Assert.True(second.IsCreated);
                // 同 class 池 LIFO：新分配应复用同一基址/载荷，从而让陈旧凭据与当前拥有者地址相同。
                Assert.Equal((nint)first.Pointer, (nint)second.Pointer);
                var before = PersistentAllocator.GetStats();
                Assert.False(PersistentAllocator.FreeTracked(first));
                var after = PersistentAllocator.GetStats();
                Assert.True(after.Stale > before.Stale);
                Assert.Equal(before.Frees + 1, after.Frees);

                // 当前拥有者仍可读/写且未被释放。
                byte* pointer = (byte*)second.Pointer;
                pointer[0] = 0x5A;
                pointer[63] = 0xA5;
                Assert.Equal(0x5A, pointer[0]);
                Assert.Equal(0xA5, pointer[63]);
            }
            finally
            {
                Assert.True(PersistentAllocator.FreeTracked(second));
            }

            // 已释放凭据再次释放：按未知指针拒绝（不触碰已归还内存）。
            var beforeSecondFree = PersistentAllocator.GetStats();
            Assert.False(PersistentAllocator.FreeTracked(second));
            Assert.True(PersistentAllocator.GetStats().Foreign > beforeSecondFree.Foreign);
        }

        // ---------- CA-8：池化总字节预算与 TrimPooledMemory ----------
        [Fact]
        public unsafe void PersistentAllocator_PoolBudgetAndTrim_BoundResidentMemory()
        {
            long savedBudget = PersistentAllocator.PoolBudgetBytes;
            try
            {
                PersistentAllocator.TrimPooledMemory();
                Assert.Equal(0L, PersistentAllocator.PooledBytes);

                PersistentAllocator.PoolBudgetBytes = 1L << 20; // 1 MiB
                void* first = PersistentAllocator.Alloc(1 << 20);
                void* second = PersistentAllocator.Alloc(1 << 20);
                Assert.NotEqual(IntPtr.Zero, (IntPtr)first);
                Assert.NotEqual(IntPtr.Zero, (IntPtr)second);

                var before = PersistentAllocator.GetStats();
                PersistentAllocator.Free(first);
                PersistentAllocator.Free(second);
                var after = PersistentAllocator.GetStats();

                Assert.True(PersistentAllocator.PooledBytes <= (1L << 20), "pooled bytes must stay within the configured budget");
                Assert.True(after.ToOS > before.ToOS, "excess block must be returned to the OS");
                Assert.Equal(1L << 20, PersistentAllocator.PooledBytes);

                long freed = PersistentAllocator.TrimPooledMemory();
                Assert.True(freed >= (1L << 20));
                Assert.Equal(0L, PersistentAllocator.PooledBytes);
            }
            finally
            {
                PersistentAllocator.PoolBudgetBytes = savedBudget;
                PersistentAllocator.TrimPooledMemory();
            }
        }

        // ---------- CA-8（复审）：每类上限为原子预留的硬上限 ----------
        [Fact]
        public unsafe void PersistentAllocator_MaxPerClass_IsHardCap()
        {
            long savedBudget = PersistentAllocator.PoolBudgetBytes;
            try
            {
                PersistentAllocator.TrimPooledMemory();
                Assert.Equal(0L, PersistentAllocator.PooledBytes);
                PersistentAllocator.PoolBudgetBytes = 64L * 1024 * 1024;

                const int blockSize = 48; // MinimumBufferAlignment=16 时 class 6 = 64 字节
                const int total = 80;
                var blocks = new IntPtr[total];
                for (int i = 0; i < total; i++)
                {
                    blocks[i] = (IntPtr)PersistentAllocator.Alloc(blockSize);
                    Assert.NotEqual(IntPtr.Zero, blocks[i]);
                }

                var beforeFree = PersistentAllocator.GetStats();
                for (int i = 0; i < total; i++) PersistentAllocator.Free((void*)blocks[i]);
                var afterFree = PersistentAllocator.GetStats();
                Assert.Equal(64L * 64, PersistentAllocator.PooledBytes);
                Assert.True(afterFree.ToOS - beforeFree.ToOS >= total - 64,
                    "blocks beyond the per-class cap must be returned to the OS");

                var beforeReuse = PersistentAllocator.GetStats();
                var reused = new IntPtr[64];
                for (int i = 0; i < reused.Length; i++)
                {
                    reused[i] = (IntPtr)PersistentAllocator.Alloc(blockSize);
                    Assert.NotEqual(IntPtr.Zero, reused[i]);
                }
                var afterReuse = PersistentAllocator.GetStats();
                Assert.Equal(64, afterReuse.Hits - beforeReuse.Hits);
                Assert.Equal(0L, PersistentAllocator.PooledBytes);

                var extra = (IntPtr)PersistentAllocator.Alloc(blockSize);
                Assert.NotEqual(IntPtr.Zero, extra);
                Assert.Equal(afterReuse.Misses + 1, PersistentAllocator.GetStats().Misses);

                PersistentAllocator.Free((void*)extra);
                for (int i = 0; i < reused.Length; i++) PersistentAllocator.Free((void*)reused[i]);
            }
            finally
            {
                PersistentAllocator.PoolBudgetBytes = savedBudget;
                PersistentAllocator.TrimPooledMemory();
            }
        }

        [Fact]
        public unsafe void PersistentAllocator_ConcurrentFree_RespectsMaxPerClass()
        {
            const int threads = 8;
            const int perThread = 32;
            const int total = threads * perThread;
            const int blockSize = 48;
            long savedBudget = PersistentAllocator.PoolBudgetBytes;
            try
            {
                PersistentAllocator.TrimPooledMemory();
                Assert.Equal(0L, PersistentAllocator.PooledBytes);
                PersistentAllocator.PoolBudgetBytes = 64L * 1024 * 1024;

                var blocks = new IntPtr[total];
                for (int i = 0; i < total; i++)
                {
                    blocks[i] = (IntPtr)PersistentAllocator.Alloc(blockSize);
                    Assert.NotEqual(IntPtr.Zero, blocks[i]);
                }

                var before = PersistentAllocator.GetStats();
                using var start = new ManualResetEventSlim(false);
                var errors = new Exception[threads];
                var tasks = new Task[threads];
                for (int t = 0; t < threads; t++)
                {
                    int worker = t;
                    tasks[t] = Task.Factory.StartNew(() =>
                    {
                        try
                        {
                            start.Wait();
                            for (int i = 0; i < perThread; i++)
                                PersistentAllocator.Free((void*)blocks[worker * perThread + i]);
                        }
                        catch (Exception error)
                        {
                            errors[worker] = error;
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                start.Set();
                Assert.True(Task.WaitAll(tasks, TimeSpan.FromSeconds(10)), "concurrent frees did not finish");
                Assert.All(errors, error => Assert.Null(error));

                var after = PersistentAllocator.GetStats();
                Assert.Equal(64L * 64, PersistentAllocator.PooledBytes);
                Assert.Equal(total - 64, after.ToOS - before.ToOS);
                Assert.Equal(64L * 64, PersistentAllocator.TrimPooledMemory());
                Assert.Equal(0L, PersistentAllocator.PooledBytes);
            }
            finally
            {
                PersistentAllocator.PoolBudgetBytes = savedBudget;
                PersistentAllocator.TrimPooledMemory();
            }
        }

        // ---------- CN-6：Length/Capacity 参与作业冲突检查；GetListData/GetUnsafePtr 是文档化的调度期豁免 ----------
        [Fact]
        public unsafe void NativeList_LengthAndCapacity_RejectActiveJobWriter_ButBindingAccessorsStayExempt()
        {
            const nint fakeJob = 0x6B6B6B6B;
            using var list = new NativeList<int>(4, Allocator.Persistent);
            list.Add(7);
            AtomicSafetyHandle handle = GetListSafety(list);

            JobIdentity.SetCurrentContext(fakeJob);
            try { SafetyHandleManager.CheckWriteAndThrow(handle); }
            finally { JobIdentity.SetCurrentContext(default); }

            try
            {
                var lengthError = Assert.Throws<InvalidOperationException>(() => { _ = list.Length; });
                Assert.Contains("active job", lengthError.Message);
                var capacityError = Assert.Throws<InvalidOperationException>(() => { _ = list.Capacity; });
                Assert.Contains("active job", capacityError.Message);

                // 调度绑定在依赖作业仍写入时就需要取地址：这两个入口故意不做冲突检查。
                Assert.NotEqual(IntPtr.Zero, (IntPtr)list.GetUnsafePtr());
                Assert.True(list.GetListData() != null);
            }
            finally
            {
                JobIdentity.SetCurrentContext(fakeJob);
                try { SafetyHandleManager.ReleaseJobDeclarations(fakeJob); }
                finally { JobIdentity.SetCurrentContext(default); }
            }

            Assert.Equal(1, list.Length);
            Assert.True(list.Capacity >= 4);
        }

        // ---------- CA-11：SPSC 角色断言与静止检查 ----------
        [Fact]
        public void NativeRingQueue_SingleProducerAndConsumerRoles_AreAsserted()
        {
            var queue = new NativeRingQueue<int>(4, Allocator.Persistent);
            AtomicSafetyHandle handle = GetRingQueueSafety(queue);
            var ready = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);

            var producerError = default(Exception);
            var producer = new Thread(() =>
            {
                try
                {
                    SafetyHandleManager.EnterRingProducer(handle);
                    ready.Set();
                    release.Wait();
                    SafetyHandleManager.ExitRingProducer(handle);
                }
                catch (Exception error)
                {
                    producerError = error;
                    ready.Set();
                }
            }) { IsBackground = true };
            producer.Start();
            try
            {
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
                Assert.Null(producerError);
                var enqueueError = Assert.Throws<InvalidOperationException>(() => queue.TryEnqueue(1));
                Assert.Contains("single producer", enqueueError.Message);
                Assert.Throws<InvalidOperationException>(() => queue.Clear());
                Assert.Throws<InvalidOperationException>(() => queue.Dispose());
            }
            finally
            {
                release.Set();
                producer.Join(5000);
            }

            Assert.True(queue.IsCreated);
            Assert.True(queue.TryEnqueue(5));
            Assert.Equal(1, queue.Count);

            ready.Reset();
            release.Reset();
            var consumerError = default(Exception);
            var consumer = new Thread(() =>
            {
                try
                {
                    SafetyHandleManager.EnterRingConsumer(handle);
                    ready.Set();
                    release.Wait();
                    SafetyHandleManager.ExitRingConsumer(handle);
                }
                catch (Exception error)
                {
                    consumerError = error;
                    ready.Set();
                }
            }) { IsBackground = true };
            consumer.Start();
            try
            {
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
                Assert.Null(consumerError);
                var dequeueError = Assert.Throws<InvalidOperationException>(() => queue.TryDequeue(out _));
                Assert.Contains("single consumer", dequeueError.Message);
                Assert.Throws<InvalidOperationException>(() => queue.TryPeek(out _));
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                Assert.Throws<InvalidOperationException>(() => queue.WriteSnapshot(writer));
                Assert.Throws<InvalidOperationException>(() => queue.Dispose());
            }
            finally
            {
                release.Set();
                consumer.Join(5000);
            }

            Assert.True(queue.IsCreated);
            Assert.Equal(5, queue.Dequeue());
            queue.Dispose();
        }

        // ---------- CA-11（复审）：管理操作与 SPSC 角色共用状态字，关闭期间拒绝进入 ----------
        [Fact]
        public void NativeRingQueue_ManagementGate_RejectsRoleEntryAndNestedManagement()
        {
            var queue = new NativeRingQueue<int>(4, Allocator.Persistent);
            AtomicSafetyHandle handle = GetRingQueueSafety(queue);
            var gateHeld = new ManualResetEventSlim(false);
            var releaseGate = new ManualResetEventSlim(false);
            var managerError = default(Exception);
            var manager = new Thread(() =>
            {
                try
                {
                    SafetyHandleManager.EnterRingManagement(handle);
                    gateHeld.Set();
                    releaseGate.Wait();
                    SafetyHandleManager.ExitRingManagement(handle);
                }
                catch (Exception error)
                {
                    managerError = error;
                    gateHeld.Set();
                }
            }) { IsBackground = true };
            manager.Start();
            try
            {
                Assert.True(gateHeld.Wait(TimeSpan.FromSeconds(5)));
                Assert.Null(managerError);

                var enqueueError = Assert.Throws<InvalidOperationException>(() => queue.TryEnqueue(1));
                Assert.Contains("management", enqueueError.Message);
                var dequeueError = Assert.Throws<InvalidOperationException>(() => queue.TryDequeue(out _));
                Assert.Contains("management", dequeueError.Message);
                var peekError = Assert.Throws<InvalidOperationException>(() => queue.TryPeek(out _));
                Assert.Contains("management", peekError.Message);
                Assert.Contains("management", Assert.Throws<InvalidOperationException>(() => _ = queue.Count).Message);
                Assert.Contains("management", Assert.Throws<InvalidOperationException>(() => _ = queue.Capacity).Message);
                Assert.Contains("management", Assert.Throws<InvalidOperationException>(() => _ = queue.IsEmpty).Message);
                Assert.Contains("management", Assert.Throws<InvalidOperationException>(() => _ = queue.IsFull).Message);
                var clearError = Assert.Throws<InvalidOperationException>(() => queue.Clear());
                Assert.Contains("management", clearError.Message);
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    Assert.Throws<InvalidOperationException>(() => queue.WriteSnapshot(writer));
                using (var empty = new MemoryStream())
                using (var reader = new BinaryReader(empty))
                    Assert.Throws<InvalidOperationException>(() => queue.ReadSnapshot(reader));
                Assert.Throws<InvalidOperationException>(() => queue.Dispose());
            }
            finally
            {
                releaseGate.Set();
                manager.Join(5000);
            }

            Assert.Null(managerError);
            Assert.True(queue.IsCreated);

            // 关闭标志释放后角色可正常进入；同线程重入只拒绝该次调用且不残留角色状态。
            SafetyHandleManager.EnterRingProducer(handle);
            try
            {
                var reentry = Assert.Throws<InvalidOperationException>(() => queue.TryEnqueue(5));
                Assert.Contains("re-entered", reentry.Message);
            }
            finally
            {
                SafetyHandleManager.ExitRingProducer(handle);
            }
            Assert.True(queue.TryEnqueue(6));
            Assert.Equal(1, queue.Count);
            Assert.Equal(6, queue.Dequeue());

            // 管理操作（Clear/快照/释放）在角色空闲后恢复可用。
            queue.Clear();
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                queue.WriteSnapshot(writer);

            // 管理操作内部解码抛异常也必须释放关闭标志并保留原队列。
            Assert.True(queue.TryEnqueue(9));
            using (var badStream = new MemoryStream(new byte[] { 1, 2, 3 }, writable: false))
            using (var badReader = new BinaryReader(badStream))
                Assert.Throws<EndOfStreamException>(() => queue.ReadSnapshot(badReader));
            Assert.True(queue.IsCreated);
            Assert.Equal(1, queue.Count);
            Assert.Equal(9, queue.Dequeue());

            queue.Dispose();
            Assert.False(queue.IsCreated);
        }

        // 状态查询只与独占的管理操作互斥；生产者/消费者角色进行中允许读取（近似快照）。
        [Fact]
        public void NativeRingQueue_StatusReads_AreAllowedDuringProducerAndConsumerRoles()
        {
            var queue = new NativeRingQueue<int>(4, Allocator.Persistent);
            AtomicSafetyHandle handle = GetRingQueueSafety(queue);
            for (int i = 0; i < 4; i++) Assert.True(queue.TryEnqueue(i));

            void AssertStatus()
            {
                Assert.Equal(4, queue.Count);
                Assert.Equal(4, queue.Capacity);
                Assert.False(queue.IsEmpty);
                Assert.True(queue.IsFull);
            }

            void RunRole(string name, Action<AtomicSafetyHandle> enter, Action<AtomicSafetyHandle> exit)
            {
                var ready = new ManualResetEventSlim(false);
                var release = new ManualResetEventSlim(false);
                var error = default(Exception);
                var thread = new Thread(() =>
                {
                    try
                    {
                        enter(handle);
                        ready.Set();
                        release.Wait();
                        exit(handle);
                    }
                    catch (Exception caught)
                    {
                        error = caught;
                        ready.Set();
                    }
                }) { IsBackground = true };
                thread.Start();
                try
                {
                    Assert.True(ready.Wait(TimeSpan.FromSeconds(5)), name + " role did not start");
                    Assert.Null(error);
                    AssertStatus();
                }
                finally
                {
                    release.Set();
                    thread.Join(5000);
                }
                Assert.Null(error);
            }

            RunRole("producer", SafetyHandleManager.EnterRingProducer, SafetyHandleManager.ExitRingProducer);
            RunRole("consumer", SafetyHandleManager.EnterRingConsumer, SafetyHandleManager.ExitRingConsumer);
            AssertStatus();
            Assert.Equal(0, queue.Dequeue());
            queue.Dispose();
        }

        [Fact]
        public void NativeRingQueue_StatusReadGate_BlocksManagementUntilReaderExits()
        {
            var queue = new NativeRingQueue<int>(4, Allocator.Persistent);
            AtomicSafetyHandle handle = GetRingQueueSafety(queue);
            Assert.True(queue.TryEnqueue(1));
            SafetyHandleManager.EnterRingStatusRead(handle);
            try
            {
                Assert.Throws<InvalidOperationException>(() => queue.Clear());
                Assert.Throws<InvalidOperationException>(() => queue.Dispose());
                Assert.True(queue.IsCreated);
            }
            finally
            {
                SafetyHandleManager.ExitRingStatusRead(handle);
            }
            Assert.Equal(1, queue.Count);
            queue.Clear();
            queue.Dispose();
        }

        private static AtomicSafetyHandle GetListSafety<T>(NativeList<T> list) where T : unmanaged
        {
            var field = typeof(NativeList<T>).GetField("_safety", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            object boxed = list;
            return (AtomicSafetyHandle)field!.GetValue(boxed)!;
        }

        private static AtomicSafetyHandle GetRingQueueSafety<T>(NativeRingQueue<T> queue) where T : unmanaged
        {
            var headerField = typeof(NativeRingQueue<T>).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(headerField);
            object boxed = queue;
            object header = headerField!.GetValue(boxed)!;
            var getter = header.GetType().GetMethod("GetAtomicSafetyHandle", BindingFlags.Instance | BindingFlags.Public);
            Assert.NotNull(getter);
            return (AtomicSafetyHandle)getter!.Invoke(header, null)!;
        }
    }
}
