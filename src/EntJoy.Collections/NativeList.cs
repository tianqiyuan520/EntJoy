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

#if DEBUG
        private int _sentinelRegistered;   // 0 = 未注册，1 = 已注册
#endif

        public int Length => _listData != null ? _listData->Length : 0;
        public int Capacity => _listData != null ? _listData->Capacity : 0;
        public bool IsCreated => _listData != null && _listData->Ptr != null;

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
                _listData = (UnsafeList<T>*)UnsafeUtility.Malloc(sizeof(UnsafeList<T>), allocator, _safety.Index);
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
            _sentinelRegistered = 1;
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
                //return _listData->Ptr[index];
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
                //_listData->Ptr[index] = value;
                UnsafeUtility.WriteArrayElement(_listData->Ptr, index, value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public UnsafeList<T>* GetListData()
        {
            return _listData;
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
            if (_listData == null) return;
            if (_listData->Length == 0)
            {
                // F-07：空列表必须真的把容量归零。
                //   若只调 `Resize(0)`（只把 Length 置 0，缓冲区仍持有）⇒ 与"容量缩减到 0"的注释不符，
                //   一个曾经长到很大的列表会一直占着内存直到 Dispose。
                _listData->Dispose();          // 释放内部缓冲区并置 Ptr=null
                _listData->Length = 0;
                _listData->Capacity = 0;
                return;
            }

            if (_listData->Length < _listData->Capacity)
            {
                var newList = new UnsafeList<T>(_listData->Length, _listData->Allocator);
                UnsafeUtility.MemCpy(newList.Ptr, _listData->Ptr, _listData->Length * sizeof(T));
                _listData->Dispose();
                *_listData = newList;
            }
        }

        /// <summary>未创建（default 构造或已 Dispose）的列表没有缓冲区可读，统一在这里报同一个错误。</summary>
        private UnsafeList<T>* EnsureCreated()
        {
            if (_listData == null)
                throw new InvalidOperationException("NativeList is not created (default constructed or already disposed).");
            return _listData;
        }

        /// <summary>
        /// 返回不拥有所有权的视图。空列表返回长度 0 的合法视图，
        /// 而不是 default —— 调用方才能区分"空"与"未创建"。
        /// </summary>
        public NativeArray<T> AsArray()
        {
            UnsafeList<T>* data = EnsureCreated();
            return NativeArray<T>.CreateView(data->Ptr, data->Length, _safety, _listData->Allocator);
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

#if DEBUG
            int safetyIndex = _safety.Index;   // 先保存：Release 后 _safety.Index 变 -1，否则 Unregister 注销不到原 index
#endif
            // 释放前把关：仍被活动 Job 持有时拒绝释放（否则 Job 的写入会落到复用后的新容器内存上）
            SafetyHandleManager.CheckDeallocateAndThrow(_safety);
            // 同 NativeArray —— 陈旧容器（已释放的副本、或 Temp 已由帧末回收）再 Dispose 必须是幂等空操作，
            //   不得重复入队 index（可能已复用给新容器）或按地址释放已归属他人的块。
            //   对全部 allocator 一视同仁：Persistent 的句柄只有自己会释放，正常路径仍然活着。
            if (!SafetyHandleManager.IsLive(_safety))
            {
                _listData = null;
                return;
            }
            SafetyHandleManager.Release(ref _safety);
            _listData->Dispose();               // 释放内部缓冲区
            UnsafeUtility.Free(_listData, _listData->Allocator); // 释放 UnsafeList 结构体本身
            _listData = null;

#if DEBUG
            if (_sentinelRegistered == 1)
            {
                DisposeSentinel.Unregister(safetyIndex);
                _sentinelRegistered = 0;
            }
#endif
        }

        //        public JobHandle Dispose(JobHandle deps)
        //        {
        //            if (_listData == null) return deps;

        //            // 直接释放内存，而不是使用Job
        //            SafetyHandleManager.Release(ref _safety);
        //            _listData->Dispose();               // 释放内部缓冲区
        //            UnsafeUtility.Free(_listData, _listData->Allocator); // 释放 UnsafeList 结构体本身
        //#if DEBUG
        //            _sentinel?.Dispose();
        //#endif
        //            _listData = null;
        //            _safety = default;
        //#if DEBUG
        //            _sentinel = null;
        //#endif
        //            return deps;
        //        }


        // 释放作业的内部结构
        //        internal unsafe struct NativeListDisposeJob : IJob
        //        {
        //            public UnsafeList<T>* ListData;   // 注意：这里无法使用泛型，因为 IJob 需要具体类型，可能需要改为 UntypedUnsafeList
        //            public Allocator Allocator;
        //            public AtomicSafetyHandle Safety;
        //#if DEBUG
        //            public DisposeSentinel Sentinel;
        //#endif

        //            public void Execute()
        //            {
        //                SafetyHandleManager.Release(ref Safety);
        //                ListData->Dispose();
        //                UnsafeUtility.Free(ListData, Allocator);
        //#if DEBUG
        //                Sentinel?.Dispose();
        //#endif
        //            }
        //        }
    }





}
