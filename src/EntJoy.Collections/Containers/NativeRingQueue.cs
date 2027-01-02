using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 固定容量的有界 FIFO，支持单生产者线程与单消费者线程并发操作。
    /// 多生产者、多消费者、Clear/Dispose/Clone/快照与读写并发均不支持；这些管理操作要求队列静止。
    /// <para>
    /// SPSC 的 <see cref="TryEnqueue"/> / <see cref="TryDequeue"/> / <see cref="TryPeek"/> 不登记作业读写声明
    /// （生产者与消费者本就要并发，登记会互相冲突）。安全构建下改为按线程断言：同一时刻只允许一个生产者
    /// 和一个消费者，重入或第二个并发线程会抛 <see cref="InvalidOperationException"/>；
    /// Clear/Dispose/WriteSnapshot/ReadSnapshot/OnCopy 独占队列：正在进行的 SPSC 调用会被它们拒绝，
    /// 管理操作执行期间 SPSC 调用也会被拒绝（角色与管理状态在同一个原子状态字上切换）。
    /// 无安全定义的基准构建不做这些检查。
    /// </para>
    /// <para>
    /// <see cref="Capacity"/>、<see cref="Count"/>、<see cref="IsEmpty"/>、<see cref="IsFull"/> 是只读状态查询：
    /// 生产者/消费者角色进行中也可调用，结果是原子读的近似快照；只有管理操作（Clear/Dispose/快照/复制）进行中才抛异常。
    /// </para>
    /// </summary>
    public struct NativeRingQueue<T> : IDisposable
        where T : unmanaged
    {
        private const int SnapshotMagic = 0x31524E4A;
        private const int SnapshotVersion = 1;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Control
        {
            public NativeArray<T> Buffer;
            public long Head;
            public long Tail;
        }

        private NativeArray<Control> _header;

        public NativeRingQueue() : this(4, Allocator.Persistent) { }

        public NativeRingQueue(int capacity, Allocator allocator = Allocator.Persistent)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (capacity > HighestCapacity())
                throw new OverflowException("NativeRingQueue capacity is too large.");
            var header = new NativeArray<Control>(1, allocator);
            try
            {
                var buffer = new NativeArray<T>(capacity, allocator);
                header[0] = new Control { Buffer = buffer, Head = 0, Tail = 0 };
                _header = header;
            }
            catch
            {
                header.Dispose();
                throw;
            }
        }

        public bool IsCreated => _header.IsCreated;

        public unsafe int Capacity
        {
            get
            {
                if (!_header.IsCreated) return 0;
                AtomicSafetyHandle handle = _header.GetAtomicSafetyHandle();
                SafetyHandleManager.EnterRingStatusRead(handle);
                try { return ((Control*)_header.GetUnsafePtr())->Buffer.Length; }
                finally { SafetyHandleManager.ExitRingStatusRead(handle); }
            }
        }

        public unsafe int Count
        {
            get
            {
                if (!_header.IsCreated) return 0;
                AtomicSafetyHandle handle = _header.GetAtomicSafetyHandle();
                SafetyHandleManager.EnterRingStatusRead(handle);
                try { return CountCore((Control*)_header.GetUnsafePtr()); }
                finally { SafetyHandleManager.ExitRingStatusRead(handle); }
            }
        }

        private static unsafe int CountCore(Control* control)
        {
            long tail = Volatile.Read(ref control->Tail);
            long head = Volatile.Read(ref control->Head);
            long count = tail - head;
            return count <= 0 ? 0 : (int)Math.Min(count, control->Buffer.Length);
        }

        public unsafe bool IsEmpty
        {
            get
            {
                if (!_header.IsCreated) return true;
                AtomicSafetyHandle handle = _header.GetAtomicSafetyHandle();
                SafetyHandleManager.EnterRingStatusRead(handle);
                try
                {
                    Control* control = (Control*)_header.GetUnsafePtr();
                    return Volatile.Read(ref control->Tail) == Volatile.Read(ref control->Head);
                }
                finally { SafetyHandleManager.ExitRingStatusRead(handle); }
            }
        }

        public unsafe bool IsFull
        {
            get
            {
                if (!_header.IsCreated) return false;
                AtomicSafetyHandle handle = _header.GetAtomicSafetyHandle();
                SafetyHandleManager.EnterRingStatusRead(handle);
                try
                {
                    Control* control = (Control*)_header.GetUnsafePtr();
                    int capacity = control->Buffer.Length;
                    return capacity > 0 && CountCore(control) == capacity;
                }
                finally { SafetyHandleManager.ExitRingStatusRead(handle); }
            }
        }

        public unsafe bool TryEnqueue(T item)
        {
            EnterProducerRole();
            try
            {
                Control* control = GetControlPointer();
                long tail = Volatile.Read(ref control->Tail);
                long head = Volatile.Read(ref control->Head);
                int capacity = control->Buffer.Length;
                if (tail - head >= capacity) return false;
                T* buffer = (T*)control->Buffer.GetUnsafePtr();
                buffer[(ulong)tail % (ulong)capacity] = item;
                Volatile.Write(ref control->Tail, tail + 1);
                return true;
            }
            finally { ExitProducerRole(); }
        }

        public void Enqueue(T item)
        {
            if (!TryEnqueue(item))
                throw new InvalidOperationException("NativeRingQueue is full.");
        }

        public unsafe bool TryDequeue(out T item)
        {
            EnterConsumerRole();
            try
            {
                Control* control = GetControlPointer();
                long head = Volatile.Read(ref control->Head);
                long tail = Volatile.Read(ref control->Tail);
                if (head == tail)
                {
                    item = default;
                    return false;
                }
                int capacity = control->Buffer.Length;
                T* buffer = (T*)control->Buffer.GetUnsafePtr();
                long index = (long)((ulong)head % (ulong)capacity);
                item = buffer[index];
                buffer[index] = default;
                Volatile.Write(ref control->Head, head + 1);
                return true;
            }
            finally { ExitConsumerRole(); }
        }

        public T Dequeue()
        {
            if (!TryDequeue(out T item))
                throw new InvalidOperationException("NativeRingQueue is empty.");
            return item;
        }

        public unsafe bool TryPeek(out T item)
        {
            EnterConsumerRole();
            try
            {
                Control* control = GetControlPointer();
                long head = Volatile.Read(ref control->Head);
                long tail = Volatile.Read(ref control->Tail);
                if (head == tail)
                {
                    item = default;
                    return false;
                }
                int capacity = control->Buffer.Length;
                T* buffer = (T*)control->Buffer.GetUnsafePtr();
                item = buffer[(ulong)head % (ulong)capacity];
                return true;
            }
            finally { ExitConsumerRole(); }
        }

        public T Peek()
        {
            if (!TryPeek(out T item))
                throw new InvalidOperationException("NativeRingQueue is empty.");
            return item;
        }

        public void Clear()
        {
            AtomicSafetyHandle handle = EnterManagement();
            try
            {
                Span<Control> header = GetWriteHeader();
                Control control = header[0];
                for (int i = 0; i < control.Buffer.Length; i++)
                    control.Buffer[i] = default;
                control.Head = 0;
                control.Tail = 0;
                header[0] = control;
            }
            finally { ExitManagement(handle); }
        }

        public void Dispose()
        {
            if (!_header.IsCreated) return;
            AtomicSafetyHandle handle = EnterManagement();
            try { DisposeCore(); }
            finally { ExitManagement(handle); }
        }

        // 已取得管理权后调用；ReadSnapshot 在替换目标时复用，避免在持有管理状态时再次进入。
        private void DisposeCore()
        {
            Span<Control> header = _header.AsSpan();
            Control control = header[0];
            control.Buffer.Dispose();
            _header.Dispose();
        }

        public void OnCopy(in NativeRingQueue<T> src, ref NativeRingQueue<T> dst)
        {
            dst = default;
            if (!src._header.IsCreated) return;
            AtomicSafetyHandle srcHandle = src.EnterManagement();
            try
            {
                Control source = src.GetReadControl();
                // 独立拷贝恒用 Persistent：源可能是 Temp/TempJob 宿主，帧末会被 TempAllocator 回收。
                var copy = new NativeRingQueue<T>(source.Buffer.Length, Allocator.Persistent);
                try
                {
                    long count = source.Tail - source.Head;
                    int capacity = source.Buffer.Length;
                    for (long i = 0; i < count; i++)
                    {
                        if (!copy.TryEnqueue(source.Buffer[(int)((ulong)(source.Head + i) % (ulong)capacity)]))
                            throw new InvalidOperationException("NativeRingQueue clone failed.");
                    }
                    dst = copy;
                }
                catch
                {
                    copy.Dispose();
                    throw;
                }
            }
            finally { ExitManagement(srcHandle); }
        }

        public void WriteSnapshot(BinaryWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);
            AtomicSafetyHandle handle = EnterManagement();
            try
            {
                Control source = GetReadControl();
                int capacity = source.Buffer.Length;
                long count = source.Tail - source.Head;
                if (count < 0 || count > capacity)
                    throw new InvalidOperationException("NativeRingQueue state is invalid.");
                writer.Write(SnapshotMagic);
                writer.Write(SnapshotVersion);
                writer.Write(capacity);
                writer.Write((int)count);
                for (long i = 0; i < count; i++)
                {
                    T value = source.Buffer[(int)((ulong)(source.Head + i) % (ulong)capacity)];
                    NativeSnapshotCodec.Write(writer, in value);
                }
            }
            finally { ExitManagement(handle); }
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            bool hadExisting = _header.IsCreated;
            AtomicSafetyHandle handle = default;
            if (hadExisting) handle = EnterManagement();
            try
            {
                if (reader.ReadInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotVersion)
                    throw new InvalidDataException("Invalid NativeRingQueue snapshot header.");
                int capacity = reader.ReadInt32();
                int count = reader.ReadInt32();
                if (capacity <= 0 || capacity > HighestCapacity() || count < 0 || count > capacity)
                    throw new InvalidDataException("Invalid NativeRingQueue snapshot dimensions.");
                NativeSnapshotCodec.ValidateAllocation(reader, count, Unsafe.SizeOf<T>(),
                    (long)capacity * Unsafe.SizeOf<T>(), "NativeRingQueue snapshot");
                var restored = new NativeRingQueue<T>(capacity, Allocator.Persistent);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        T value = default;
                        NativeSnapshotCodec.Read(reader, ref value, "NativeRingQueue snapshot ended inside an item.");
                        restored.Enqueue(value);
                    }
                    if (hadExisting) DisposeCore();
                    _header = restored._header;
                    restored._header = default;
                }
                catch
                {
                    if (restored._header.IsCreated) restored.Dispose();
                    throw;
                }
            }
            finally
            {
                if (hadExisting) ExitManagement(handle);
            }
        }

        private static int HighestCapacity()
        {
            long maxEntries = int.MaxValue / Math.Max(1, Unsafe.SizeOf<T>());
            return (int)Math.Min(int.MaxValue, maxEntries);
        }

        private unsafe Control* GetControlPointer()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            return (Control*)_header.GetUnsafePtr();
        }

        private void EnterProducerRole()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            SafetyHandleManager.EnterRingProducer(_header.GetAtomicSafetyHandle());
        }

        private void ExitProducerRole()
        {
            if (_header.IsCreated)
                SafetyHandleManager.ExitRingProducer(_header.GetAtomicSafetyHandle());
        }

        private void EnterConsumerRole()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            SafetyHandleManager.EnterRingConsumer(_header.GetAtomicSafetyHandle());
        }

        private void ExitConsumerRole()
        {
            if (_header.IsCreated)
                SafetyHandleManager.ExitRingConsumer(_header.GetAtomicSafetyHandle());
        }

        private AtomicSafetyHandle EnterManagement()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            AtomicSafetyHandle handle = _header.GetAtomicSafetyHandle();
            SafetyHandleManager.EnterRingManagement(handle);
            return handle;
        }

        private static void ExitManagement(AtomicSafetyHandle handle)
            => SafetyHandleManager.ExitRingManagement(handle);

        private Span<Control> GetWriteHeader()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            return _header.AsSpan();
        }

        private Control GetReadControl()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeRingQueue has not been created or has been disposed.");
            return _header[0];
        }
    }
}
