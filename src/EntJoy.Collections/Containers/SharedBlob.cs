using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>
    /// 共享非托管数据（不可变值）。所有访问都在锁内完成并按值返回，调用方不再借出可能逃出生命周期的引用。
    /// <para>
    /// 所有权：<see cref="Clone"/> 创建独立持有者（新 owner 标识，共享底层数据，各自 Dispose）；
    /// <see cref="Retain"/> / <see cref="AddRef"/> 为当前持有者的副本增加一次释放额度。
    /// 普通结构体赋值（<c>var alias = blob;</c>）只复制 owner 标识、不增加释放额度：别名与原持有者共享一次释放，
    /// 任一别名 <see cref="Dispose"/> 后其余别名即失效（IsCreated=false，读取抛 ObjectDisposedException，
    /// 再次 Dispose 抛 InvalidOperationException）。这是无 GC 值类型能提供的最小安全语义：不会释放仍在使用的数据，
    /// 但要求多持有者场景显式用 <see cref="Clone"/> 或 <see cref="Retain"/>。
    /// </para>
    /// </summary>
    public unsafe struct SharedBlob<T> : IDisposable where T : unmanaged
    {
        private sealed class Storage(T* data, ulong allocationToken)
        {
            public readonly T* Data = data;
            public readonly ulong AllocationToken = allocationToken;
            public int RefCount = 1;
        }

        private readonly record struct Owner(Storage Storage, int Retains = 1);
        private static readonly object Gate = new();
        private static readonly Dictionary<nint, Owner> Owners = new();
        private static nint s_lastOwner;
        private static long s_allocationSerial;
        private nint _owner;

        public bool IsCreated
        {
            get { lock (Gate) return Owners.ContainsKey(_owner); }
        }

        public int RefCount
        {
            get { lock (Gate) return Owners.TryGetValue(_owner, out var owner) ? owner.Storage.RefCount : 0; }
        }

        /// <summary>在锁内拷贝数据并按值返回。副本与共享存储解耦；要修改共享值请用 <see cref="GetUnsafePtr"/>。</summary>
        public T Value
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { lock (Gate) return *GetOwner().Storage.Data; }
        }

        /// <summary>无异常读取：已释放/未创建返回 false。值在锁内拷贝。</summary>
        public bool TryGetValue(out T value)
        {
            lock (Gate)
            {
                if (Owners.TryGetValue(_owner, out var owner))
                {
                    value = *owner.Storage.Data;
                    return true;
                }
                value = default;
                return false;
            }
        }

        /// <summary>
        /// 借用共享数据的地址（在锁内取出）。指针只在仍有持有者存活且未发生 <see cref="Dispose"/> 时有效；
        /// 调用方须保证使用期间至少持有一个未被释放的持有者（必要时 <see cref="AddRef"/>），不得跨释放使用。
        /// </summary>
        public T* GetUnsafePtr()
        {
            lock (Gate) return GetOwner().Storage.Data;
        }

        /// <summary>
        /// 为当前持有者的副本增加一次释放额度（Retains+1、RefCount+1）。独立持有者请用 <see cref="Clone"/>。
        /// 返回自身，便于写成 <c>var alias = blob.Retain();</c> 后再分别 Dispose。
        /// </summary>
        public SharedBlob<T> Retain()
        {
            AddRef();
            return this;
        }

        /// <inheritdoc cref="Retain"/>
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

        /// <summary>创建共享同一数据、但拥有独立 owner 标识与释放额度（Retains=1）的新持有者。</summary>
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

        /// <summary>
        /// 释放当前持有者的一份释放额度；最后一个持有者释放时归还原生内存。
        /// 未创建/已 Dispose 的同一结构体副本再次调用是 no-op；共享同一 owner 标识且额度已用尽的别名再调用会抛
        /// <see cref="InvalidOperationException"/>（不触碰已归还内存）。需要各副本独立释放请事先 Retain/Clone。
        /// </summary>
        public void Dispose()
        {
            if (_owner == 0) return;
            T* data = null;
            ulong allocationToken = 0;
            lock (Gate)
            {
                if (!Owners.TryGetValue(_owner, out var owner))
                    throw new InvalidOperationException("This SharedBlob owner has already been released.");
                if (owner.Retains == 1) Owners.Remove(_owner);
                else Owners[_owner] = owner with { Retains = owner.Retains - 1 };
                if (--owner.Storage.RefCount == 0)
                {
                    data = owner.Storage.Data;
                    allocationToken = owner.Storage.AllocationToken;
                }
                _owner = 0;
            }
            if (data != null) PersistentAllocator.FreeOwned(data, allocationToken);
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
            ulong allocationToken = (ulong)Interlocked.Increment(ref s_allocationSerial);
            T* data = (T*)PersistentAllocator.AllocOwned(sizeof(T), ValueAlignment<T>.Bytes, allocationToken);
            try
            {
                *data = value;
                lock (Gate) return AddOwner(new Storage(data, allocationToken));
            }
            catch
            {
                PersistentAllocator.FreeOwned(data, allocationToken);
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
