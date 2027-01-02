using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace EntJoy.Collections
{
    /// <summary>
    /// 单线程使用的可增长 FIFO。多个结构体副本共享队列状态；并发访问、Clone 或快照时须由调用方保证外部同步。
    /// 元素按原始字节写入快照，填充字节须稳定。
    /// </summary>
    public struct NativeQueue<T> : IDisposable
        where T : unmanaged
    {
        private const int SnapshotMagic = 0x31514E4A;
        private const int SnapshotVersion = 1;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Control
        {
            public NativeArray<T> Buffer;
            public int Head;
            public int Tail;
            public int Count;
        }

        private NativeArray<Control> _header;

        public NativeQueue() : this(0, Allocator.Persistent) { }

        public NativeQueue(Allocator allocator) : this(0, allocator) { }

        public NativeQueue(int initialCapacity, Allocator allocator = Allocator.Persistent)
        {
            int capacity = NormalizeCapacity(initialCapacity);
            var header = new NativeArray<Control>(1, allocator);
            try
            {
                var buffer = new NativeArray<T>(capacity, allocator);
                var control = new Control { Buffer = buffer, Head = 0, Tail = 0, Count = 0 };
                header[0] = control;
                _header = header;
            }
            catch
            {
                header.Dispose();
                throw;
            }
        }

        public bool IsCreated => _header.IsCreated;

        public bool IsEmpty => Count == 0;

        public int Count => _header.IsCreated ? _header[0].Count : 0;

        public int Capacity => _header.IsCreated ? _header[0].Buffer.Length : 0;

        public void Enqueue(T item)
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            if (control.Count == control.Buffer.Length)
                Grow(ref control);
            int mask = control.Buffer.Length - 1;
            control.Buffer[control.Tail] = item;
            control.Tail = (control.Tail + 1) & mask;
            control.Count++;
            header[0] = control;
        }

        public T Dequeue()
        {
            if (!TryDequeue(out T item))
                throw new InvalidOperationException("NativeQueue is empty.");
            return item;
        }

        public bool TryDequeue(out T item)
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            if (control.Count == 0)
            {
                item = default;
                return false;
            }
            int mask = control.Buffer.Length - 1;
            item = control.Buffer[control.Head];
            control.Buffer[control.Head] = default;
            control.Head = (control.Head + 1) & mask;
            control.Count--;
            header[0] = control;
            return true;
        }

        public T Peek()
        {
            if (!TryPeek(out T item))
                throw new InvalidOperationException("NativeQueue is empty.");
            return item;
        }

        public bool TryPeek(out T item)
        {
            Control control = GetReadControl();
            if (control.Count == 0)
            {
                item = default;
                return false;
            }
            item = control.Buffer[control.Head];
            return true;
        }

        public void Clear()
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            for (int i = 0; i < control.Buffer.Length; i++)
                control.Buffer[i] = default;
            control.Head = 0;
            control.Tail = 0;
            control.Count = 0;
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

        public void OnCopy(in NativeQueue<T> src, ref NativeQueue<T> dst)
        {
            dst = default;
            if (!src._header.IsCreated) return;
            Control source = src.GetReadControl();
            // 独立拷贝恒用 Persistent：源可能是 Temp/TempJob 宿主，帧末会被 TempAllocator 回收；
            // 拷贝出的资源组件必须与源寿命解耦（与 NativeList.Clone 一致）。
            var copy = new NativeQueue<T>(source.Buffer.Length, Allocator.Persistent);
            try
            {
                int mask = source.Buffer.Length - 1;
                for (int i = 0; i < source.Count; i++)
                    copy.Enqueue(source.Buffer[(source.Head + i) & mask]);
                dst = copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        public unsafe void WriteSnapshot(BinaryWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);
            Control control = GetReadControl();
            writer.Write(SnapshotMagic);
            writer.Write(SnapshotVersion);
            writer.Write(control.Count);
            int mask = control.Buffer.Length - 1;
            for (int i = 0; i < control.Count; i++)
            {
                T value = control.Buffer[(control.Head + i) & mask];
                NativeSnapshotCodec.Write(writer, in value);
            }
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            if (reader.ReadInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotVersion)
                throw new InvalidDataException("Invalid NativeQueue snapshot header.");
            int count = reader.ReadInt32();
            if (count < 0 || count > HighestCapacity())
                throw new InvalidDataException("Invalid NativeQueue snapshot item count.");
            NativeSnapshotCodec.ValidateAllocation(reader, count, Unsafe.SizeOf<T>(),
                (long)NormalizeCapacity(count) * Unsafe.SizeOf<T>(), "NativeQueue snapshot");
            var restored = new NativeQueue<T>(count, Allocator.Persistent);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    T value = default;
                    NativeSnapshotCodec.Read(reader, ref value, "NativeQueue snapshot ended inside an item.");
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

        private void Grow(ref Control control)
        {
            long desired = (long)control.Buffer.Length * 2;
            if (desired > HighestCapacity())
                throw new OverflowException("NativeQueue capacity overflow.");
            var next = new NativeArray<T>((int)desired, control.Buffer.AllocatorKind);
            try
            {
                int mask = control.Buffer.Length - 1;
                for (int i = 0; i < control.Count; i++)
                    next[i] = control.Buffer[(control.Head + i) & mask];
            }
            catch
            {
                next.Dispose();
                throw;
            }
            control.Buffer.Dispose();
            control.Buffer = next;
            control.Head = 0;
            control.Tail = control.Count;
        }

        private static int NormalizeCapacity(int requested)
        {
            if (requested < 0)
                throw new ArgumentOutOfRangeException(nameof(requested));
            int highest = HighestCapacity();
            if (requested > highest)
                throw new OverflowException("NativeQueue capacity is too large.");
            int capacity = 4;
            while (capacity < requested)
                capacity <<= 1;
            return capacity;
        }

        private static int HighestCapacity()
        {
            long maxEntries = int.MaxValue / Math.Max(1, Unsafe.SizeOf<T>());
            if (maxEntries < 4)
                return 0;
            int capacity = 4;
            while ((long)capacity * 2 <= maxEntries && capacity <= int.MaxValue / 2)
                capacity <<= 1;
            return capacity;
        }

        private Span<Control> GetWriteHeader()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeQueue has not been created or has been disposed.");
            return _header.AsSpan();
        }

        private Control GetReadControl()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeQueue has not been created or has been disposed.");
            return _header[0];
        }
    }
}
