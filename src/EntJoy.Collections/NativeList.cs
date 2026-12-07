using System;
using System.Runtime.CompilerServices;

namespace EntJoy.Collections
{
    public enum NativeArrayOptions
    {
        ClearMemory,
        UninitializedMemory
    }



    public unsafe partial struct NativeList<T> : IDisposable where T : unmanaged
    {
        private UnsafeList<T>* _listData;   // 指向堆上数据的指针
        private AtomicSafetyHandle _safety;

        public int Length => HasLiveStorage ? _listData->Length : 0;
        public int Capacity => HasLiveStorage ? _listData->Capacity : 0;
        public bool IsCreated => HasLiveStorage;
        private bool HasLiveStorage => _listData != null && SafetyHandleManager.IsLive(_safety);

        public NativeList(Allocator allocator = Allocator.Persistent) : this(1, allocator) { }

        public NativeList(int initialCapacity, Allocator allocator = Allocator.Persistent)
        {
            if (initialCapacity < 0)
                throw new ArgumentOutOfRangeException(nameof(initialCapacity));
            if (allocator == Allocator.Temp || allocator == Allocator.TempJob)
                throw new NotSupportedException(
                    "NativeList does not support Temp/TempJob (UnsafeList has no safety handle). Use Persistent and Dispose explicitly.");

            _safety = SafetyHandleManager.Allocate();
            _listData = null;
            try
            {
                _listData = UnsafeUtility.Malloc<UnsafeList<T>>(sizeof(UnsafeList<T>), allocator, _safety.Index);
                *_listData = new UnsafeList<T>(initialCapacity, allocator);
            }
            catch
            {
                if (_listData != null) UnsafeUtility.Free(_listData, allocator);
                SafetyHandleManager.Release(ref _safety);
                throw;
            }

#if DEBUG
            DisposeSentinel.Register(_safety.Index, Environment.StackTrace ?? "");
#endif
        }

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
            get
            {
                // 句柄检查在 SafetyHandleManager 方法体内按 ENTJOY_SAFETY 裁剪
                SafetyHandleManager.CheckReadAndThrow(_safety);
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                if (index < 0 || (uint)index >= (uint)_listData->Length)
                    throw new IndexOutOfRangeException();
#endif
                return UnsafeUtility.ReadArrayElement<T>(_listData->Ptr, index);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
            set
            {
                SafetyHandleManager.CheckWriteAndThrow(_safety);
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                if (index < 0 || (uint)index >= (uint)_listData->Length)
                    throw new IndexOutOfRangeException();
#endif
                UnsafeUtility.WriteArrayElement(_listData->Ptr, index, value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public UnsafeList<T>* GetListData()
        {
            return EnsureCreated();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T item)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->Add(item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Insert(int index, T item)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->Insert(index, item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAt(int index)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->RemoveAt(index);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAtSwapBack(int index)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->RemoveAtSwapBack(index);
        }

        public void Clear()
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->Length = 0;
        }

        public void EnsureCapacity(int min)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->EnsureCapacity(min);
        }

        public void Resize(int newLength, NativeArrayOptions options = NativeArrayOptions.ClearMemory)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            _listData->Resize(newLength, options);
        }

        public void TrimExcess()
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            var data = EnsureCreated();
            if (data->Length < data->Capacity) data->SetCapacity(data->Length);
        }

        /// <summary>未创建（default 构造或已 Dispose）的列表没有缓冲区可读，统一在这里报同一个错误。</summary>
        private UnsafeList<T>* EnsureCreated()
        {
            if (_listData == null)
                throw new InvalidOperationException("NativeList is not created (default constructed or already disposed).");
            if (!SafetyHandleManager.IsLive(_safety)) throw new ObjectDisposedException(nameof(NativeList<T>));
            return _listData;
        }

        /// <summary>
        /// 返回当前缓冲区的视图。重新分配缓冲区或释放列表会使视图失效。
        /// </summary>
        public NativeArray<T> AsArray()
        {
            UnsafeList<T>* data = EnsureCreated();
            SafetyHandleManager.CheckReadAndThrow(_safety);
            SafetyHandleManager.TrackBufferVersion(_safety, &data->BufferVersion);
            return NativeArray<T>.CreateView(data->Ptr, data->Length, _safety, data->Allocator, data->BufferVersion);
        }

        public void* GetUnsafePtr() => EnsureCreated()->Ptr;

        /// <summary>返回可写 Span 并登记写声明（Span 可写，按写入对待）。只读用途用 <see cref="AsReadOnlySpan"/>。</summary>
        public Span<T> AsSpan()
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            UnsafeList<T>* data = EnsureCreated();
            return new Span<T>(data->Ptr, data->Length);
        }

        /// <summary>返回只读 Span 并登记读声明：可与其它读者并行。</summary>
        public ReadOnlySpan<T> AsReadOnlySpan()
        {
            SafetyHandleManager.CheckReadAndThrow(_safety);
            UnsafeList<T>* data = EnsureCreated();
            return new ReadOnlySpan<T>(data->Ptr, data->Length);
        }

        public static implicit operator Span<T>(NativeList<T> list) => list.AsSpan();
        public static implicit operator ReadOnlySpan<T>(NativeList<T> list) => list.AsReadOnlySpan();

        public void Dispose()
        {
            if (_listData == null) return;

            if (SafetyHandleManager.Release(ref _safety))
            {
                _listData->Dispose();
                UnsafeUtility.Free(_listData, _listData->Allocator);
            }
            _listData = null;
        }
    }
}
