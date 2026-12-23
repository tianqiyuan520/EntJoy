using System;
using System.IO;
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
        private const int SnapshotMagic = 0x324C534A;
        private const int SnapshotVersion = 1;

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

        /// <summary>创建独立拥有底层缓冲区的副本；未创建或已释放的源返回 default。</summary>
        public NativeList<T> Clone()
        {
            if (!IsCreated) return default;
            int length = _listData->Length;
            var copy = new NativeList<T>(_listData->Capacity, Allocator.Persistent);
            try
            {
                if (length > 0)
                    new ReadOnlySpan<T>(_listData->Ptr, length).CopyTo(new Span<T>(copy._listData->Ptr, length));
                copy._listData->Length = length;
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        /// <summary>独立复制生命周期钩子；dst 接管新缓冲区，源列表保持不变。</summary>
        public void OnCopy(in NativeList<T> src, ref NativeList<T> dst)
        {
            dst = default;
            if (!src.IsCreated) return;
            dst = src.Clone();
        }

        /// <summary>按逻辑元素顺序写原始字节；填充字节须稳定。头含 magic、version、length。</summary>
        public void WriteSnapshot(BinaryWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            UnsafeList<T>* data = EnsureCreated();
            SafetyHandleManager.CheckReadAndThrow(_safety);
            writer.Write(SnapshotMagic);
            writer.Write(SnapshotVersion);
            writer.Write(data->Length);
            for (int i = 0; i < data->Length; i++)
            {
                T value = data->Ptr[i];
                NativeSnapshotCodec.Write(writer, in value);
            }
        }

        /// <summary>
        /// 解码到独立 Persistent 列表后替换当前存储；头、截断或分配失败保持原目标不变。
        /// 成功替换会释放旧句柄，使旧别名与旧 AsArray 视图失效。
        /// </summary>
        public void ReadSnapshot(BinaryReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            if (reader.ReadInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotVersion)
                throw new InvalidDataException("Invalid NativeList snapshot header.");
            int length = reader.ReadInt32();
            long highest = int.MaxValue / Math.Max(1, Unsafe.SizeOf<T>());
            if (length < 0 || length > highest)
                throw new InvalidDataException("Invalid NativeList snapshot length.");
            var restored = new NativeList<T>(length, Allocator.Persistent);
            try
            {
                for (int i = 0; i < length; i++)
                {
                    T value = default;
                    NativeSnapshotCodec.Read(reader, ref value, "NativeList snapshot ended inside an item.");
                    restored._listData->Ptr[i] = value;
                }
                restored._listData->Length = length;
                try
                {
                    Dispose();
                }
                catch
                {
                    restored.Dispose();
                    throw;
                }
                this = restored;
                restored = default;
            }
            catch
            {
                restored.Dispose();
                throw;
            }
        }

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
