using System;
using System.IO;

namespace EntJoy.Collections
{
    /// <summary>
    /// 宿主单线程写的原生集合；只读 Job 可并发查询。元素按原始字节哈希和比较，
    /// 填充字节必须稳定；实现复用 NativeHashMap&lt;T, byte&gt; 的开放寻址表与生命周期。
    /// </summary>
    public struct NativeHashSet<T> : IDisposable
        where T : unmanaged
    {
        private NativeHashMap<T, byte> _map;

        public NativeHashSet() : this(0, Allocator.Persistent) { }

        public NativeHashSet(Allocator allocator) : this(0, allocator) { }

        public NativeHashSet(int initialCapacity, Allocator allocator = Allocator.Persistent)
        {
            _map = new NativeHashMap<T, byte>(initialCapacity, allocator);
        }

        private NativeHashSet(NativeHashMap<T, byte> map)
        {
            _map = map;
        }

        public bool IsCreated => _map.IsCreated;

        public int Capacity => _map.Capacity;

        public int Count => _map.Count;

        public bool Add(T item) => _map.TryAdd(item, 0);

        public bool Contains(T item) => _map.ContainsKey(item);

        public bool Remove(T item) => _map.Remove(item);

        public void Clear() => _map.Clear();

        public void Dispose() => _map.Dispose();

        /// <summary>暴露底层条目缓冲区首地址给原生只读视图 ABI；调用方保证生命周期与无并发写。</summary>
        public unsafe void* GetUnsafeEntriesPtr() => _map.GetUnsafeEntriesPtr();

        public void OnCopy(in NativeHashSet<T> src, ref NativeHashSet<T> dst)
        {
            dst = default;
            var copy = default(NativeHashMap<T, byte>);
            copy.OnCopy(in src._map, ref copy);
            dst = new NativeHashSet<T>(copy);
        }

        public void WriteSnapshot(BinaryWriter writer)
        {
            _map.WriteSnapshot(writer);
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            _map.ReadSnapshot(reader);
        }
    }
}
