using System;
using System.Runtime.CompilerServices;

namespace EntJoy.Collections
{
    internal enum NativeArrayState : byte
    {
        Disposed = 0,
        Owner = 1,
        View = 2,
        External = 3,
        BorrowedRead = 4,
        BorrowedWrite = 5,
        LegacyView = 6,
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public unsafe partial struct NativeArray<T> : IDisposable where T : unmanaged
    {
        private void* _buffer;
        private int _length;
        private Allocator _allocator;
        private AtomicSafetyHandle _safety;
        private NativeArrayState _state;
        private uint _bufferVersion;

        public int Length => _length;
        public bool IsCreated
        {
            get
            {
                if (_state == NativeArrayState.External) return true;
                if (_state == NativeArrayState.Disposed) return false;
                if (_bufferVersion != 0)
                    return SafetyHandleManager.IsBufferVersionCurrent(_safety, _bufferVersion);
                return SafetyHandleManager.IsLive(_safety);
            }
        }
        public bool IsOwner => _state == NativeArrayState.Owner;
        internal Allocator AllocatorKind => _allocator;
        public bool IsTracked => _state is NativeArrayState.Owner or NativeArrayState.View
            or NativeArrayState.BorrowedRead or NativeArrayState.BorrowedWrite;
        public NativeArrayAccess Access => _state switch
        {
            NativeArrayState.Owner or NativeArrayState.View or NativeArrayState.BorrowedWrite
                or NativeArrayState.LegacyView => NativeArrayAccess.ReadWrite,
            NativeArrayState.BorrowedRead => NativeArrayAccess.Read,
            NativeArrayState.External => NativeArrayAccess.PointerOnly,
            _ => NativeArrayAccess.None,
        };

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
            get
            {
                unchecked
                {
                    // 句柄检查在 SafetyHandleManager 方法体内按 ENTJOY_SAFETY 裁剪
                    CheckRead();
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                    if (index < 0 || index >= _length)
                        throw new IndexOutOfRangeException();
#endif
                    return UnsafeUtility.ReadArrayElement<T>(_buffer, index);
                }
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
            set
            {
                unchecked
                {
                    CheckWrite();
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                    if (index < 0 || index >= _length)
                        throw new IndexOutOfRangeException();
#endif
                    UnsafeUtility.WriteArrayElement(_buffer, index, value);
                }
            }
        }

        // 构造函数（拥有者）
        public NativeArray(int length, Allocator allocator = Allocator.Persistent)
        : this(length, allocator, NativeArrayOptions.ClearMemory) { }

        public NativeArray(int length, Allocator allocator, NativeArrayOptions options = NativeArrayOptions.ClearMemory)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            long sizeL = (long)length * sizeof(T);
            if (sizeL > int.MaxValue)
                throw new OverflowException($"NativeArray<{typeof(T).Name}> total byte size {sizeL} exceeds int.MaxValue.");
            int size = (int)sizeL;
            _length = length;
            _allocator = allocator;
            _safety = SafetyHandleManager.Allocate();
            try
            {
                _buffer = UnsafeUtility.MallocOwned<T>(size, allocator, _safety);
            }
            catch
            {
                SafetyHandleManager.Release(ref _safety);
                throw;
            }

            if ((options & NativeArrayOptions.ClearMemory) == NativeArrayOptions.ClearMemory)
            {
                UnsafeUtility.MemClear(_buffer, size); // 如果需要，清零内存
            }

            _state = NativeArrayState.Owner;
#if DEBUG
            DisposeSentinel.Register(_safety.Index, Environment.StackTrace ?? "");
#endif
        }

        public NativeArray(T[] array, Allocator allocator = Allocator.Persistent)
            : this((array ?? throw new ArgumentNullException(nameof(array))).Length, allocator)
        {
            fixed (void* src = array)
                UnsafeUtility.MemCpy(_buffer, src, array.Length * sizeof(T));
        }

        // 内部构造函数（视图，不拥有内存）
        private NativeArray(void* buffer, int length, Allocator allocator, AtomicSafetyHandle safety, NativeArrayState state, uint bufferVersion = 0)
        {
            _buffer = buffer;
            _length = length;
            _allocator = allocator;
            _safety = safety;
            _state = state;
            _bufferVersion = bufferVersion;
        }


        /// <summary>
        /// 从裸指针创建 PointerOnly 视图：只能通过 <see cref="GetUnsafePtr"/> 访问，索引与拷贝操作
        /// 会因无效安全句柄失败。内存生命周期与同步由调用方负责。
        /// </summary>
        public static NativeArray<T> FromRawPointer(T* ptr, int length)
        {
            ValidateExternalBuffer(ptr, length);
            return new NativeArray<T>(ptr, length, Allocator.None, new AtomicSafetyHandle(-1, 1, isReadOnly: false), NativeArrayState.External);
        }

        /// <summary>兼容别名；新代码使用 <see cref="FromRawPointer"/>。</summary>
        public static NativeArray<T> FromExternalPtr(T* ptr, int length) => FromRawPointer(ptr, length);

        /// <summary>用于 <see cref="CreateView"/> 的共享安全句柄（写跟踪豁免）。
        /// 非拥有视图的内存由调用方负责，且典型用途是"把外部内存（如 ECS chunk 的组件列）
        /// 交给并行 job 读写"，调度器的写跟踪对这种并发写会误报。</summary>
        private static readonly AtomicSafetyHandle s_sharedViewSafety = CreateSharedViewSafety();

        private static AtomicSafetyHandle CreateSharedViewSafety()
        {
            var h = SafetyHandleManager.Allocate();
            SafetyHandleManager.ExemptWriteTracking(h);
            return h;
        }

        /// <summary>
        /// 兼容旧入口：返回可索引但不追踪生命周期与作业冲突的 LegacyView。
        /// 新代码应先用 <see cref="NativeViewToken.Create"/> 建立凭证，再用 <see cref="Borrow"/>。
        /// </summary>
        public static NativeArray<T> CreateView(void* buffer, int length)
        {
            ValidateExternalBuffer(buffer, length);
            return new NativeArray<T>(buffer, length, Allocator.None, s_sharedViewSafety, NativeArrayState.LegacyView);
        }

        public static NativeArray<T> Borrow(void* buffer, int length, in NativeViewToken token,
            NativeArrayAccess access = NativeArrayAccess.ReadWrite)
        {
            if (access is not (NativeArrayAccess.Read or NativeArrayAccess.ReadWrite))
                throw new ArgumentOutOfRangeException(nameof(access), "Borrow requires Read or ReadWrite access.");
            ValidateExternalBuffer(buffer, length);
            var handle = token.Handle;
            if (!SafetyHandleManager.IsLive(handle))
                throw new ObjectDisposedException(nameof(NativeViewToken));
            if (access == NativeArrayAccess.Read)
                handle = new AtomicSafetyHandle(handle.Index, handle.Version, isReadOnly: true);
            return new NativeArray<T>(buffer, length, Allocator.None, handle,
                access == NativeArrayAccess.Read ? NativeArrayState.BorrowedRead : NativeArrayState.BorrowedWrite);
        }

        private static void ValidateExternalBuffer(void* buffer, int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if ((long)length * sizeof(T) > int.MaxValue)
                throw new OverflowException($"NativeArray<{typeof(T).Name}> view exceeds the supported byte size.");
            if (length != 0 && buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (length != 0 && ((nuint)buffer & (nuint)(ValueAlignment<T>.Bytes - 1)) != 0)
                throw new ArgumentException($"The buffer must be aligned to {ValueAlignment<T>.Bytes} bytes for {typeof(T)}.", nameof(buffer));
        }

        // 释放
        public void Dispose()
        {
            if (_state == NativeArrayState.Owner)
            {
                var safety = _safety;
                if (SafetyHandleManager.Release(ref _safety))
                {
                    if (_buffer != null)
                    {
                        if (_allocator is Allocator.Temp or Allocator.TempJob)
                            TempAllocator.Free((IntPtr)_buffer, safety);
                        else
                            UnsafeUtility.FreeOwned(_buffer, _allocator, safety);
                    }
                }
                _state = NativeArrayState.Disposed;
                _buffer = null;
                _length = 0;
                return;
            }
            if (_state != NativeArrayState.Disposed)
            {
                // 视图不释放共享句柄，只让当前副本失效。
                _safety = SafetyHandleManager.DisposedHandle;
                _state = NativeArrayState.Disposed;
                _buffer = null;
                _length = 0;
            }
        }

        // 复制方法
        public void CopyTo(T[] array)
        {
            ArgumentNullException.ThrowIfNull(array);
            CheckRead();
            if (array.Length < _length) throw new ArgumentException("目标数组太小");
            fixed (void* dst = array)
                UnsafeUtility.MemCpy(dst, _buffer, _length * sizeof(T));
        }

        public void CopyFrom(T[] array)
        {
            ArgumentNullException.ThrowIfNull(array);
            CheckWrite();
            if (array.Length < _length) throw new ArgumentException("源数组太小");
            fixed (void* src = array)
                UnsafeUtility.MemCpy(_buffer, src, _length * sizeof(T));
        }

        public T[] ToArray()
        {
            CheckRead();
            var arr = new T[_length];
            fixed (void* dst = arr)
                UnsafeUtility.MemCpy(dst, _buffer, _length * sizeof(T));
            return arr;
        }

        public void* GetUnsafePtr()
        {
            if (_buffer == null) return null;
            if (_bufferVersion != 0)
                CheckBufferVersion(_safety, _bufferVersion);
            else if (_safety.Index >= 0 && !SafetyHandleManager.IsLive(_safety))
                throw new ObjectDisposedException("NativeArray has been disposed.");
            return _buffer;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CheckBufferVersion(AtomicSafetyHandle safety, uint version)
        {
            if (version != 0 && !SafetyHandleManager.IsBufferVersionCurrent(safety, version))
                throw new ObjectDisposedException("NativeList array view");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly void CheckRead()
            => SafetyHandleManager.CheckReadAndThrow(_safety, _bufferVersion);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly void CheckWrite()
            => SafetyHandleManager.CheckWriteAndThrow(_safety, _bufferVersion);

        // 子数组（视图）
        public NativeArray<T> GetSubArray(int start, int length)
        {
            CheckRead();
            ValidateRange(start, length, _length);
            void* subBuffer = (byte*)_buffer + start * sizeof(T);
            return new NativeArray<T>(subBuffer, length, _allocator, _safety, ChildViewState(), _bufferVersion);
        }

        /// <summary>将具有相同元素大小且符合目标类型对齐要求的缓冲区借用为另一类型的视图。</summary>
        public NativeArray<U> Reinterpret<U>() where U : unmanaged
        {
            CheckRead();
            if (sizeof(T) != sizeof(U))
                throw new InvalidOperationException("类型大小不匹配");
            NativeArray<U>.ValidateExternalBuffer(_buffer, _length);
            return new NativeArray<U>(_buffer, _length, _allocator, _safety, ChildViewState(), _bufferVersion);
        }

        // 子视图继承借用能力：BorrowedRead 的切片/重解释仍是只读借用（Access 不再退化成 View/ReadWrite）。
        private NativeArrayState ChildViewState()
            => _state switch
            {
                NativeArrayState.BorrowedRead => NativeArrayState.BorrowedRead,
                NativeArrayState.BorrowedWrite => NativeArrayState.BorrowedWrite,
                _ => NativeArrayState.View,
            };

        // Span 互操作
        /// <summary>
        /// 返回可写 Span 并登记写声明：Span 本身可写，所以按写入对待，跨 job 的写冲突会被检测到。
        /// 只读用途用 <see cref="AsReadOnlySpan"/>——两个只读方用本方法会互相报冲突。
        /// </summary>
        public Span<T> AsSpan()
        {
            CheckWrite();
            return new Span<T>(_buffer, _length);
        }

        /// <summary>返回只读 Span 并登记读声明：可与其它读者并行。</summary>
        public ReadOnlySpan<T> AsReadOnlySpan()
        {
            CheckRead();
            return new ReadOnlySpan<T>(_buffer, _length);
        }

        public static implicit operator Span<T>(NativeArray<T> arr) => arr.AsSpan();
        public static implicit operator ReadOnlySpan<T>(NativeArray<T> arr) => arr.AsReadOnlySpan();

        // 只读视图
        public ReadOnly AsReadOnly()
        {
            return new ReadOnly(_buffer, _length, _safety, _bufferVersion);
        }

        public readonly struct ReadOnly
        {
            internal readonly unsafe void* _bufferRO;
            internal readonly int _length;
            internal readonly AtomicSafetyHandle _safety;
            private readonly uint _bufferVersion;

            internal unsafe ReadOnly(void* buffer, int length, AtomicSafetyHandle safety, uint bufferVersion = 0)
            {
                _bufferRO = buffer;
                _length = length;
                _safety = SafetyHandleManager.ToReadOnly(safety);
                _bufferVersion = bufferVersion;
            }

            public int Length => _length;

            /// <summary>借用原始地址；调用方保证拥有者存活、访问同步并遵守只读约定。</summary>
            public void* GetUnsafeReadOnlyPtr()
            {
                if (_bufferRO == null) return null;
                if (_bufferVersion != 0)
                    CheckBufferVersion(_safety, _bufferVersion);
                else if (_safety.Index >= 0 && !SafetyHandleManager.IsLive(_safety))
                    throw new ObjectDisposedException("NativeArray has been disposed.");
                return _bufferRO;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void CheckRead()
                => SafetyHandleManager.CheckReadAndThrow(_safety, _bufferVersion);

            public T this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get
                {
                    CheckRead();
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                    if ((uint)index >= (uint)_length)
                        throw new IndexOutOfRangeException();
#endif
                    return ((T*)_bufferRO)[index];
                }
            }

            public void CopyTo(T[] array)
            {
                ArgumentNullException.ThrowIfNull(array);
                CheckRead();
                if (array.Length < _length) throw new ArgumentException("目标数组太小");
                fixed (void* dst = array)
                    UnsafeUtility.MemCpy(dst, _bufferRO, _length * sizeof(T));
            }

            public void CopyTo(NativeArray<T> array)
            {
                CheckRead();
                array.CheckWrite();
                if (array.Length < _length) throw new ArgumentException("Destination array is too small.");
                UnsafeUtility.MemCpy(array._buffer, _bufferRO, _length * sizeof(T));
            }
            public T[] ToArray()
            {
                // F-05：与索引器/ToArray（拥有者）保持一致——必须做安全句柄检查，
                // 否则 Disposed/帧末 Reset 之后的 ReadOnly 视图会静默拷贝已释放内存。
                CheckRead();
                var arr = new T[_length];
                fixed (void* dst = arr)
                    UnsafeUtility.MemCpy(dst, _bufferRO, _length * sizeof(T));
                return arr;
            }
        }

    }

    // 静态
    public unsafe partial struct NativeArray<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ValidateRange(int index, int length, int total)
        {
            if (index < 0 || index > total || length < 0 || length > total - index)
                throw new ArgumentOutOfRangeException();
        }

        // 从 NativeArray 到 NativeArray
        public static void Copy(NativeArray<T> src, NativeArray<T> dst)
        {
            src.CheckRead();
            dst.CheckWrite();
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            UnsafeUtility.MemCpy(dst._buffer, src._buffer, src.Length * sizeof(T));
        }

        public static void Copy(NativeArray<T> src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            src.CheckRead();
            dst.CheckWrite();
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            byte* srcPtr = (byte*)src._buffer + srcIndex * sizeof(T);
            byte* dstPtr = (byte*)dst._buffer + dstIndex * sizeof(T);
            UnsafeUtility.MemCpy(dstPtr, srcPtr, length * sizeof(T));
        }

        // 从 NativeArray 到 T[]
        public static void Copy(NativeArray<T> src, T[] dst)
        {
            src.CheckRead();
            ArgumentNullException.ThrowIfNull(dst);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* dstPtr = dst)
                UnsafeUtility.MemCpy(dstPtr, src._buffer, src.Length * sizeof(T));
        }

        public static void Copy(NativeArray<T> src, int srcIndex, T[] dst, int dstIndex, int length)
        {
            src.CheckRead();
            ArgumentNullException.ThrowIfNull(dst);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            fixed (void* dstPtr = dst)
            {
                byte* srcPtr = (byte*)src._buffer + srcIndex * sizeof(T);
                byte* dstPtr2 = (byte*)dstPtr + dstIndex * sizeof(T);
                UnsafeUtility.MemCpy(dstPtr2, srcPtr, length * sizeof(T));
            }
        }

        // 从 T[] 到 NativeArray
        public static void Copy(T[] src, NativeArray<T> dst)
        {
            dst.CheckWrite();
            ArgumentNullException.ThrowIfNull(src);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* srcPtr = src)
                UnsafeUtility.MemCpy(dst._buffer, srcPtr, src.Length * sizeof(T));
        }

        public static void Copy(T[] src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            dst.CheckWrite();
            ArgumentNullException.ThrowIfNull(src);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            fixed (void* srcPtr = src)
            {
                byte* srcPtr2 = (byte*)srcPtr + srcIndex * sizeof(T);
                byte* dstPtr = (byte*)dst._buffer + dstIndex * sizeof(T);
                UnsafeUtility.MemCpy(dstPtr, srcPtr2, length * sizeof(T));
            }
        }

        // 从 ReadOnly 到 NativeArray
        public static void Copy(ReadOnly src, NativeArray<T> dst)
        {
            src.CheckRead();
            dst.CheckWrite();
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            UnsafeUtility.MemCpy(dst._buffer, src._bufferRO, src.Length * sizeof(T));
        }

        public static void Copy(ReadOnly src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            src.CheckRead();
            dst.CheckWrite();
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            byte* srcPtr = (byte*)src._bufferRO + srcIndex * sizeof(T);
            byte* dstPtr = (byte*)dst._buffer + dstIndex * sizeof(T);
            UnsafeUtility.MemCpy(dstPtr, srcPtr, length * sizeof(T));
        }

        // 从 ReadOnly 到 T[]
        public static void Copy(ReadOnly src, T[] dst)
        {
            src.CheckRead();
            ArgumentNullException.ThrowIfNull(dst);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* dstPtr = dst)
                UnsafeUtility.MemCpy(dstPtr, src._bufferRO, src.Length * sizeof(T));
        }

        public static void Copy(ReadOnly src, int srcIndex, T[] dst, int dstIndex, int length)
        {
            src.CheckRead();
            ArgumentNullException.ThrowIfNull(dst);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            fixed (void* dstPtr = dst)
            {
                byte* srcPtr = (byte*)src._bufferRO + srcIndex * sizeof(T);
                byte* dstPtr2 = (byte*)dstPtr + dstIndex * sizeof(T);
                UnsafeUtility.MemCpy(dstPtr2, srcPtr, length * sizeof(T));
            }
        }

        internal static NativeArray<T> CreateView(void* buffer, int length, AtomicSafetyHandle safety,
            Allocator allocator, uint bufferVersion = 0, bool tracked = true)
        {
            return new NativeArray<T>(buffer, length, allocator, safety,
                tracked ? NativeArrayState.View : NativeArrayState.LegacyView, bufferVersion);
        }
    }

    public unsafe partial struct NativeArray<T>
    {
        /// <summary>复制此 NativeArray 的内容到目标 NativeArray。</summary>
        /// <param name="destination">目标 NativeArray，其长度必须至少与此数组相同。</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public void CopyTo(NativeArray<T> destination)
        {
            CheckRead();
            destination.CheckWrite();
            if (destination.Length < _length)
                throw new ArgumentException("Destination array is too small.");
            UnsafeUtility.MemCpy(destination._buffer, _buffer, _length * sizeof(T));
        }

        public AtomicSafetyHandle GetAtomicSafetyHandle() => _safety;

        public Enumerator GetEnumerator()
        {
            CheckRead();
            return new Enumerator(this);
        }

        public struct Enumerator
        {
            private readonly NativeArray<T> _array;
            private int _index;

            internal Enumerator(NativeArray<T> array)
            {
                _array = array;
                _index = -1;
            }

            public T Current => _array[_index];

            public bool MoveNext()
            {
                _index++;
                return _index < _array.Length;
            }
        }
    }
}
