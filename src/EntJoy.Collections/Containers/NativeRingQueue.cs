using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 固定容量的有界 FIFO，支持单生产者线程与单消费者线程并发操作。
    /// 多生产者、多消费者、Clear/Dispose/Clone/快照与读写并发均不支持；这些管理操作要求队列静止。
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
                return ((Control*)_header.GetUnsafePtr())->Buffer.Length;
            }
        }

        public unsafe int Count
        {
            get
            {
                if (!_header.IsCreated) return 0;
                Control* control = (Control*)_header.GetUnsafePtr();
                long tail = Volatile.Read(ref control->Tail);
                long head = Volatile.Read(ref control->Head);
                long count = tail - head;
                return count <= 0 ? 0 : (int)Math.Min(count, control->Buffer.Length);
            }
        }

        public unsafe bool IsEmpty
        {
            get
            {
                if (!_header.IsCreated) return true;
                Control* control = (Control*)_header.GetUnsafePtr();
                return Volatile.Read(ref control->Tail) == Volatile.Read(ref control->Head);
            }
        }

        public bool IsFull => Count == Capacity && Capacity > 0;

        public unsafe bool TryEnqueue(T item)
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

        public void Enqueue(T item)
        {
            if (!TryEnqueue(item))
                throw new InvalidOperationException("NativeRingQueue is full.");
        }

        public unsafe bool TryDequeue(out T item)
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

        public T Dequeue()
        {
            if (!TryDequeue(out T item))
                throw new InvalidOperationException("NativeRingQueue is empty.");
            return item;
        }

        public unsafe bool TryPeek(out T item)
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

        public T Peek()
        {
            if (!TryPeek(out T item))
                throw new InvalidOperationException("NativeRingQueue is empty.");
            return item;
        }

        public void Clear()
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            for (int i = 0; i < control.Buffer.Length; i++)
                control.Buffer[i] = default;
            control.Head = 0;
            control.Tail = 0;
            header[0] = control;
        }

        public void Dispose()
        {
            if (!_header.IsCreated) return;
            Span<Control> header = _header.AsSpan();
            Control control = header[0];
            control.Buffer.Dispose();
            _header.Dispose();
        }

        public void OnCopy(in NativeRingQueue<T> src, ref NativeRingQueue<T> dst)
        {
            dst = default;
            if (!src._header.IsCreated) return;
            Control source = src.GetReadControl();
            var copy = new NativeRingQueue<T>(source.Buffer.Length, source.Buffer.AllocatorKind);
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

        public void WriteSnapshot(BinaryWriter writer)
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

        public void ReadSnapshot(BinaryReader reader)
        {
            if (reader.ReadInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotVersion)
                throw new InvalidDataException("Invalid NativeRingQueue snapshot header.");
            int capacity = reader.ReadInt32();
            int count = reader.ReadInt32();
            if (capacity <= 0 || capacity > HighestCapacity() || count < 0 || count > capacity)
                throw new InvalidDataException("Invalid NativeRingQueue snapshot dimensions.");
            var restored = new NativeRingQueue<T>(capacity, Allocator.Persistent);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    T value = default;
                    NativeSnapshotCodec.Read(reader, ref value, "NativeRingQueue snapshot ended inside an item.");
                    restored.Enqueue(value);
                }
                try
                {
                    Dispose();
                }
                catch
                {
                    restored.Dispose();
                    throw;
                }
                _header = restored._header;
                restored._header = default;
            }
            catch
            {
                restored.Dispose();
                throw;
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
