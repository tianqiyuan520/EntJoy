using System;
using System.Collections.Generic;

namespace EntJoy.Collections
{
    /// <summary>共享非托管数据。Clone 创建独立持有者，直接复制结构体共享原持有者的生命周期。</summary>
    public unsafe struct SharedBlob<T> : IDisposable where T : unmanaged
    {
        private sealed class Storage(T* data)
        {
            public readonly T* Data = data;
            public int RefCount = 1;
        }

        private readonly record struct Owner(Storage Storage, int Retains = 1);
        private static readonly object Gate = new();
        private static readonly Dictionary<nint, Owner> Owners = new();
        private static nint s_lastOwner;
        private nint _owner;

        public bool IsCreated
        {
            get { lock (Gate) return Owners.ContainsKey(_owner); }
        }

        public int RefCount
        {
            get { lock (Gate) return Owners.TryGetValue(_owner, out var owner) ? owner.Storage.RefCount : 0; }
        }

        /// <summary>借用数据引用。使用引用期间须保留一个持有者。</summary>
        public ref T Value
        {
            get
            {
                lock (Gate) return ref *GetOwner().Storage.Data;
            }
        }

        /// <summary>为当前持有者的副本增加一次释放额度。独立持有者使用 Clone。</summary>
        public void AddRef()
        {
            if (_owner == 0) return;
            lock (Gate)
            {
                var owner = GetOwner();
                int count = checked(owner.Storage.RefCount + 1);
                Owners[_owner] = owner with { Retains = owner.Retains + 1 };
                owner.Storage.RefCount = count;
            }
        }

        public SharedBlob<T> Clone()
        {
            if (_owner == 0) return default;
            lock (Gate)
            {
                var storage = GetOwner().Storage;
                int count = checked(storage.RefCount + 1);
                var clone = AddOwner(storage);
                storage.RefCount = count;
                return clone;
            }
        }

        public void Dispose()
        {
            if (_owner == 0) return;
            T* data = null;
            lock (Gate)
            {
                if (!Owners.TryGetValue(_owner, out var owner))
                    throw new InvalidOperationException("This SharedBlob owner has already been released.");
                if (owner.Retains == 1) Owners.Remove(_owner);
                else Owners[_owner] = owner with { Retains = owner.Retains - 1 };
                if (--owner.Storage.RefCount == 0) data = owner.Storage.Data;
                _owner = 0;
            }
            if (data != null) UnsafeUtility.Free(data, Allocator.Persistent);
        }

        private Owner GetOwner()
            => Owners.TryGetValue(_owner, out var owner) ? owner : throw new ObjectDisposedException(nameof(SharedBlob<T>));

        private static SharedBlob<T> AddOwner(Storage storage)
        {
            nint key = checked(++s_lastOwner);
            Owners.Add(key, new Owner(storage));
            return new SharedBlob<T> { _owner = key };
        }

        internal static SharedBlob<T> Create(in T value)
        {
            T* data = UnsafeUtility.Malloc<T>(sizeof(T), Allocator.Persistent);
            try
            {
                *data = value;
                lock (Gate) return AddOwner(new Storage(data));
            }
            catch
            {
                UnsafeUtility.Free(data, Allocator.Persistent);
                throw;
            }
        }
    }

    /// <summary>创建 SharedBlob（不可变共享数据块）。</summary>
    public static class SharedBlobBuilder
    {
        public static SharedBlob<T> Create<T>(in T value) where T : unmanaged
            => SharedBlob<T>.Create(value);
    }
}
