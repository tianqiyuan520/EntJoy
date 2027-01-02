using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.Collections
{
    /// <summary>
    /// 宿主单线程写的原生键值表；只读 Job 可并发查询。键按原始字节比较，快照按键字节排序并写原始键值；
    /// 键和值的填充字节必须稳定（优先 default 初始化或使用无填充类型）。
    /// <para>
    /// 键语义是**按位相等**：相等/哈希/快照排序都读取 <c>K</c> 的全部字节，不调用 <c>Equals</c>/<c>GetHashCode</c>。
    /// 因此 <c>-0.0</c> 与 <c>+0.0</c> 不相等、不同 payload 的 NaN 不相等；结构体的 padding 字节也参与比较。
    /// 键构造时必须让字段和 padding 都稳定（推荐 <c>default</c> 初始化后逐字段赋值，或使用无 padding 的类型）。
    /// </para>
    /// </summary>
    public struct NativeHashMap<K, V> : IDisposable
        where K : unmanaged
        where V : unmanaged
    {
        private const byte StateEmpty = 0;
        private const byte StateOccupied = 1;
        private const byte StateTombstone = 2;
        private const int SnapshotMagic = 0x314D484A;
        private const int SnapshotVersion = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct Entry
        {
            public K Key;
            public V Value;
            public uint Hash;
            public byte State;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Control
        {
            public NativeArray<Entry> Entries;
            public int Capacity;
            public int Count;
            public int Used;
        }

        // 结构体副本共享同一个控制块；长度、计数、容量和当前缓冲区都以控制块为准。
        private NativeArray<Control> _header;

        public NativeHashMap(int initialCapacity, Allocator allocator = Allocator.Persistent)
        {
            NativeHashKeyDiagnostics.WarnIfRisky<K>();
            int capacity = NormalizeCapacity(initialCapacity);
            _header = new NativeArray<Control>(1, allocator);
            NativeArray<Entry> entries = default;
            try
            {
                entries = new NativeArray<Entry>(capacity, allocator);
                _header[0] = new Control
                {
                    Entries = entries,
                    Capacity = capacity,
                    Count = 0,
                    Used = 0,
                };
            }
            catch
            {
                entries.Dispose();
                _header.Dispose();
                _header = default;
                throw;
            }
        }

        public bool IsCreated => _header.IsCreated;

        /// <summary>暴露条目缓冲区首地址给原生只读视图 ABI；调用方保证生命周期与无并发写。</summary>
        public unsafe void* GetUnsafeEntriesPtr()
        {
            Control control = GetReadControl();
            return control.Entries.GetUnsafePtr();
        }

        public int Capacity => _header.IsCreated ? _header[0].Capacity : 0;

        public int Count => _header.IsCreated ? _header[0].Count : 0;

        public bool TryAdd(K key, V value)
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            uint hash = HashKey(in key);
            if (TryFindSlot(control.Entries, hash, in key, out _, out _, out _))
                return false;

            if ((long)control.Used + 1 > Threshold(control.Capacity))
                Grow(ref control);

            if (TryFindSlot(control.Entries, hash, in key, out _, out int tombstone, out int empty))
                throw new InvalidOperationException("NativeHashMap insertion search failed after growth.");
            int target = tombstone >= 0 ? tombstone : empty;
            bool targetWasEmpty = control.Entries[target].State == StateEmpty;
            control.Entries[target] = new Entry
            {
                Key = key,
                Value = value,
                Hash = hash,
                State = StateOccupied,
            };
            control.Count++;
            if (targetWasEmpty)
                control.Used++;
            header[0] = control;
            return true;
        }

        public bool TryGetValue(K key, out V value)
        {
            Control control = GetReadControl();
            uint hash = HashKey(in key);
            if (TryFindSlot(control.Entries, hash, in key, out int match, out _, out _))
            {
                value = control.Entries[match].Value;
                return true;
            }
            value = default;
            return false;
        }

        public bool ContainsKey(K key) => TryGetValue(key, out _);

        public bool TrySetValue(K key, V value)
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            uint hash = HashKey(in key);
            if (!TryFindSlot(control.Entries, hash, in key, out int match, out _, out _))
                return false;
            Entry entry = control.Entries[match];
            entry.Value = value;
            control.Entries[match] = entry;
            return true;
        }

        public bool Remove(K key)
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            uint hash = HashKey(in key);
            if (!TryFindSlot(control.Entries, hash, in key, out int match, out _, out _))
                return false;
            control.Entries[match] = new Entry { State = StateTombstone };
            control.Count--;
            header[0] = control;
            return true;
        }

        public void Clear()
        {
            Span<Control> header = GetWriteHeader();
            Control control = header[0];
            NativeArray<Entry> entries = control.Entries;
            for (int i = 0; i < control.Capacity; i++)
            {
                if (entries[i].State != StateEmpty)
                    entries[i] = default;
            }
            control.Count = 0;
            control.Used = 0;
            header[0] = control;
        }

        public void Dispose()
        {
            if (!_header.IsCreated)
                return;
            Span<Control> header = _header.AsSpan();
            Control control = header[0];
            control.Entries.Dispose();
            _header.Dispose();
        }

        public void OnCopy(in NativeHashMap<K, V> src, ref NativeHashMap<K, V> dst)
        {
            dst = default;
            if (!src.IsCreated)
                return;
            Control source = src._header[0];
            // 独立拷贝恒用 Persistent：源可能是 Temp/TempJob 宿主，帧末会被 TempAllocator 回收。
            var copy = new NativeHashMap<K, V>(source.Capacity, Allocator.Persistent);
            try
            {
                NativeArray<Entry> entries = source.Entries;
                for (int i = 0; i < source.Capacity; i++)
                {
                    Entry entry = entries[i];
                    if (entry.State == StateOccupied && !copy.TryAdd(entry.Key, entry.Value))
                        throw new InvalidOperationException("NativeHashMap copy encountered a duplicate key.");
                }
            }
            catch
            {
                copy.Dispose();
                throw;
            }
            dst = copy;
        }

        public void WriteSnapshot(BinaryWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);
            Control control = GetReadControl();
            var items = new List<Entry>(control.Count);
            NativeArray<Entry> entries = control.Entries;
            for (int i = 0; i < control.Capacity; i++)
            {
                Entry entry = entries[i];
                if (entry.State == StateOccupied)
                    items.Add(entry);
            }
            items.Sort(CompareEntries);

            writer.Write(SnapshotMagic);
            writer.Write(SnapshotVersion);
            writer.Write(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                K key = items[i].Key;
                V value = items[i].Value;
                NativeSnapshotCodec.Write(writer, in key);
                NativeSnapshotCodec.Write(writer, in value);
            }
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            int magic = reader.ReadInt32();
            int version = reader.ReadInt32();
            int count = reader.ReadInt32();
            if (magic != SnapshotMagic || version != SnapshotVersion)
                throw new InvalidDataException("Unsupported NativeHashMap snapshot format.");
            if (count < 0 || count > HighestCapacity())
                throw new InvalidDataException("NativeHashMap snapshot count is invalid.");
            int allocatedCapacity = NormalizeCapacity(count);
            NativeSnapshotCodec.ValidateAllocation(reader, count,
                (long)Unsafe.SizeOf<K>() + Unsafe.SizeOf<V>(),
                (long)allocatedCapacity * Unsafe.SizeOf<Entry>(), "NativeHashMap snapshot");

            var restored = new NativeHashMap<K, V>(count, Allocator.Persistent);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    K key = default;
                    V value = default;
                    NativeSnapshotCodec.Read(reader, ref key);
                    NativeSnapshotCodec.Read(reader, ref value);
                    if (!restored.TryAdd(key, value))
                        throw new InvalidDataException("NativeHashMap snapshot contains duplicate keys.");
                }

                if (IsCreated)
                    Dispose();
                _header = restored._header;
                restored._header = default;
            }
            catch
            {
                restored.Dispose();
                throw;
            }
        }

        private Control GetReadControl()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeHashMap is not created or has been disposed.");
            return _header[0];
        }

        private Span<Control> GetWriteHeader()
        {
            if (!_header.IsCreated)
                throw new InvalidOperationException("NativeHashMap is not created or has been disposed.");
            return _header.AsSpan();
        }

        private static int NormalizeCapacity(int requested)
        {
            if (requested < 0)
                throw new ArgumentOutOfRangeException(nameof(requested));
            int highest = HighestCapacity();
            if (requested > highest)
                throw new OverflowException($"NativeHashMap capacity {requested} exceeds the supported size.");
            int capacity = 4;
            while (capacity < requested)
                capacity *= 2;
            return capacity;
        }

        private static int HighestCapacity()
        {
            long maxEntries = int.MaxValue / Math.Max(1, Unsafe.SizeOf<Entry>());
            long highest = 4;
            while (highest <= maxEntries / 2)
                highest *= 2;
            if (highest > maxEntries)
                throw new OverflowException("NativeHashMap entry size is too large.");
            return (int)highest;
        }

        private static int Threshold(int capacity) => (int)((long)capacity * 7 / 10);

        private static void Grow(ref Control control)
        {
            int oldCapacity = control.Capacity;
            if (oldCapacity >= HighestCapacity())
                throw new OverflowException("NativeHashMap has reached its maximum capacity.");
            int newCapacity = oldCapacity * 2;
            NativeArray<Entry> oldEntries = control.Entries;
            var newEntries = new NativeArray<Entry>(newCapacity, oldEntries.AllocatorKind);
            try
            {
                for (int i = 0; i < oldCapacity; i++)
                {
                    Entry entry = oldEntries[i];
                    if (entry.State != StateOccupied)
                        continue;
                    int mask = newCapacity - 1;
                    int target = (int)entry.Hash & mask;
                    while (newEntries[target].State == StateOccupied)
                        target = (target + 1) & mask;
                    newEntries[target] = entry;
                }
            }
            catch
            {
                newEntries.Dispose();
                throw;
            }

            control.Entries = newEntries;
            control.Capacity = newCapacity;
            control.Used = control.Count;
            oldEntries.Dispose();
        }

        private static bool TryFindSlot(NativeArray<Entry> entries, uint hash, in K key,
            out int match, out int firstTombstone, out int emptySlot)
        {
            int capacity = entries.Length;
            int mask = capacity - 1;
            int index = (int)hash & mask;
            match = -1;
            firstTombstone = -1;
            emptySlot = -1;
            for (int step = 0; step < capacity; step++)
            {
                Entry entry = entries[index];
                if (entry.State == StateEmpty)
                {
                    emptySlot = index;
                    return false;
                }
                if (entry.State == StateTombstone)
                {
                    if (firstTombstone < 0)
                        firstTombstone = index;
                }
                else if (entry.State == StateOccupied && entry.Hash == hash && KeysEqual(in entry.Key, in key))
                {
                    match = index;
                    return true;
                }
                index = (index + 1) & mask;
            }
            return false;
        }

        private static uint HashKey(in K key)
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in key), 1));
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash = unchecked(hash * 16777619u);
            }
            return hash;
        }

        private static bool KeysEqual(in K left, in K right)
        {
            ReadOnlySpan<byte> a = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in left), 1));
            ReadOnlySpan<byte> b = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in right), 1));
            return a.SequenceEqual(b);
        }

        private static int CompareEntries(Entry left, Entry right)
        {
            ReadOnlySpan<byte> a = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in left.Key), 1));
            ReadOnlySpan<byte> b = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in right.Key), 1));
            return a.SequenceCompareTo(b);
        }
    }
}
