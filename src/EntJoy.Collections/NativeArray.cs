using System;
using System.Runtime.CompilerServices;

namespace EntJoy.Collections
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public unsafe partial struct NativeArray<T> : IDisposable where T : unmanaged
    {
        private void* _buffer;
        private int _length;
        private Allocator _allocator;
        private AtomicSafetyHandle _safety;
        private bool _isOwner;

#if DEBUG
        private int _sentinelRegistered;   // 0 = 未注册，1 = 已注册（仅 owner）
#endif

        public int Length => _length;
        public bool IsCreated => _buffer != null;
        public bool IsOwner => _isOwner;

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
            get
            {
                unchecked
                {
                    // 句柄检查在 SafetyHandleManager 方法体内按 ENTJOY_SAFETY 裁剪
                    SafetyHandleManager.CheckReadAndThrow(_safety);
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
                    SafetyHandleManager.CheckWriteAndThrow(_safety);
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
                _buffer = UnsafeUtility.Malloc(size, allocator, _safety.Index);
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

            _isOwner = true;
#if DEBUG
            if (_isOwner)
            {
                DisposeSentinel.Register(_safety.Index, Environment.StackTrace ?? "");
                _sentinelRegistered = 1;
            }
#endif
        }

        // 从数组构造的构造函数保持不变（已委托给 this(length, allocator)）
        public NativeArray(T[] array, Allocator allocator = Allocator.Persistent)
            : this(array.Length, allocator)
        {
            fixed (void* src = array)
                UnsafeUtility.MemCpy(_buffer, src, array.Length * sizeof(T));
        }

        // 内部构造函数（视图，不拥有内存）
        private NativeArray(void* buffer, int length, Allocator allocator, AtomicSafetyHandle safety, bool isOwner)
        {
            _buffer = buffer;
            _length = length;
            _allocator = allocator;
            _safety = safety;
            _isOwner = isOwner;
#if DEBUG
            // 视图不注册 sentinel（不拥有内存，无泄漏责任）
            _sentinelRegistered = 0;
#endif
        }


        /// <summary>
        /// 从外部内存创建非拥有视图（isOwner=false，Dispose 不释放外部内存）；页锁定内存（CUDA cuMemAllocHost
        /// 等 CPU 可直写、GPU 可直读）的生命周期由调用方负责。本方法用无效安全句柄 index=-1，因此索引器不可用：
        /// <c>arr[i]</c> 的 get/set 先走 <c>CheckReadAndThrow</c>，它对 <c>index &lt; 0</c> 抛
        /// <c>"Invalid handle index."</c>；该视图只能用 <see cref="GetUnsafePtr"/> 裸指针访问。
        /// 需要索引器的外部内存视图（如把 ECS chunk 组件列交给仿真代码）请用 <see cref="CreateView"/>。
        /// </summary>
        public static NativeArray<T> FromExternalPtr(T* ptr, int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            // 外部内存视图：不分配安全句柄（原实现会 Allocate 却因 isOwner=false 永不 Release → 每次泄漏一个句柄）。
            // 用无效句柄 index=-1 ⇒ 只可 GetUnsafePtr()，不可索引（见 <see cref="FromExternalPtr"/> 的说明）。
            return new NativeArray<T>(ptr, length, Allocator.None, new AtomicSafetyHandle(-1, 1, isReadOnly: false), isOwner: false);
        }

        /// <summary>用于 <see cref="CreateView"/> 的共享安全句柄（写跟踪豁免）。
        /// 非拥有视图的内存由调用方负责，且典型用途是"把外部内存（如 ECS chunk 的组件列）
        /// 交给并行 job 读写"，调度器的写跟踪对这种并发写会误报。</summary>
        private static readonly AtomicSafetyHandle s_sharedViewSafety = CreateSharedViewSafety();

        private static AtomicSafetyHandle CreateSharedViewSafety()
        {
            var h = SafetyHandleManager.Allocate();
            SafetyHandleManager.ExemptWriteTracking(h.Index);
            return h;
        }

        /// <summary>
        /// 从外部内存创建非拥有视图，带可用的共享安全句柄（写跟踪豁免）——与
        /// <c>ArchetypeChunk.GetComponentDataNativeArray</c> 读 chunk 组件列的做法同源。与
        /// <see cref="FromExternalPtr"/> 的区别：那个用无效句柄（-1），只能用 <c>GetUnsafePtr()</c>；本方法返回的
        /// 视图可以正常用索引器。生命周期：`Dispose()` 不释放外部内存（isOwner=false），外部内存必须先于视图失效。
        /// </summary>
        public static NativeArray<T> CreateView(void* buffer, int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            return new NativeArray<T>(buffer, length, Allocator.None, s_sharedViewSafety, isOwner: false);
        }

        // 释放
        public void Dispose()        {
            if (_buffer == null) return;
#if DEBUG
            // 先保存原始 index：Release 会把 _safety 置为 (-1, false)，此时再取 Index 得 -1，
            // 会导致 DisposeSentinel.Unregister(-1) 注销不到注册时的 index（sentinel 残留）。
            int safetyIndex = _safety.Index;
#endif
            if (_isOwner)
            {
                // 释放前把关：仍被活动 Job 持有时拒绝释放（否则 Job 的写入会落到复用后的新容器内存上）
                SafetyHandleManager.CheckDeallocateAndThrow(_safety);
                // 陈旧容器（已释放的副本、或 Temp 已由帧末回收）绝不能再 Release 或按地址 Free：
                //   index 可能已被新容器复用 ⇒ 重复入队；那块内存可能已属于别人 ⇒ 释放别人的块。
                //   陈旧判据 = 句柄不再"活着"（状态非 Active 或 version 已变）⇒ 幂等空操作。
                //   对全部 allocator 一视同仁：Persistent 的句柄只有自己会释放，正常路径仍然活着。
                if (!SafetyHandleManager.IsLive(_safety))
                {
                    _buffer = null;
                    _length = 0;
                    return;
                }
                SafetyHandleManager.Release(ref _safety);
                UnsafeUtility.Free(_buffer, _allocator);
            }
            _buffer = null;
            _length = 0;
            // 注意：不设置 _safety = default — Release() 已将其设为 (-1, false)
            // 避免索引 0 被回收后 use-after-free
#if DEBUG
            if (_sentinelRegistered == 1)
            {
                DisposeSentinel.Unregister(safetyIndex);
                _sentinelRegistered = 0;
            }
#endif
        }

        // 复制方法
        public void CopyTo(T[] array)
        {
            SafetyHandleManager.CheckReadAndThrow(_safety);
            if (array.Length < _length) throw new ArgumentException("目标数组太小");
            fixed (void* dst = array)
                UnsafeUtility.MemCpy(dst, _buffer, _length * sizeof(T));
        }

        public void CopyFrom(T[] array)
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            if (array.Length < _length) throw new ArgumentException("源数组太小");
            fixed (void* src = array)
                UnsafeUtility.MemCpy(_buffer, src, _length * sizeof(T));
        }

        public T[] ToArray()
        {
            SafetyHandleManager.CheckReadAndThrow(_safety);
            var arr = new T[_length];
            fixed (void* dst = arr)
                UnsafeUtility.MemCpy(dst, _buffer, _length * sizeof(T));
            return arr;
        }

        public void* GetUnsafePtr() => _buffer;

        // 子数组（视图）
        public NativeArray<T> GetSubArray(int start, int length)
        {
            ValidateRange(start, length, _length);
            void* subBuffer = (byte*)_buffer + start * sizeof(T);
            return new NativeArray<T>(subBuffer, length, _allocator, _safety, isOwner: false);
        }

        // 类型重新解释
        public NativeArray<U> Reinterpret<U>() where U : unmanaged
        {
            if (sizeof(T) != sizeof(U))
                throw new InvalidOperationException("类型大小不匹配");
            return new NativeArray<U>(_buffer, _length, _allocator, _safety, isOwner: false);
        }

        // Span 互操作
        /// <summary>
        /// 返回可写 Span 并登记写声明：Span 本身可写，所以按写入对待，跨 job 的写冲突会被检测到。
        /// 只读用途用 <see cref="AsReadOnlySpan"/>——两个只读方用本方法会互相报冲突。
        /// </summary>
        public Span<T> AsSpan()
        {
            SafetyHandleManager.CheckWriteAndThrow(_safety);
            return new Span<T>(_buffer, _length);
        }

        /// <summary>返回只读 Span 并登记读声明：可与其它读者并行。</summary>
        public ReadOnlySpan<T> AsReadOnlySpan()
        {
            SafetyHandleManager.CheckReadAndThrow(_safety);
            return new ReadOnlySpan<T>(_buffer, _length);
        }

        public static implicit operator Span<T>(NativeArray<T> arr) => arr.AsSpan();
        public static implicit operator ReadOnlySpan<T>(NativeArray<T> arr) => arr.AsReadOnlySpan();

        // 只读视图
        public ReadOnly AsReadOnly()
        {
            return new ReadOnly(_buffer, _length, _safety);
        }

        public readonly struct ReadOnly
        {
        internal readonly unsafe void* _bufferRO;
            internal readonly int _length;
            internal readonly AtomicSafetyHandle _safety;

            internal unsafe ReadOnly(void* buffer, int length, AtomicSafetyHandle safety)
            {
                _bufferRO = buffer;
                _length = length;
                _safety = SafetyHandleManager.ToReadOnly(safety);
            }

            public int Length => _length;

            /// <summary>借用原始地址；调用方保证拥有者存活、访问同步并遵守只读约定。</summary>
        /// <summary>
        /// 只读视图的裸指针逃生口：返回的地址可写，安全句柄不参与。
        /// 与 Unity 的 GetUnsafeReadOnlyPtr 同语义——只读约束靠类型系统与生成代码里的 const，
        /// 这里绕过去写属调用方责任；需要检测的场景请用索引器（走 CheckWriteAndThrow）。
        /// </summary>            public void* GetUnsafeReadOnlyPtr() => _bufferRO;

            public T this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get
                {
                    SafetyHandleManager.CheckReadAndThrow(_safety);
#if ENTJOY_SAFETY || ENTJOY_SAFETY_BOUNDS
                    if ((uint)index >= (uint)_length)
                        throw new IndexOutOfRangeException();
#endif
                    return ((T*)_bufferRO)[index];
                }
            }

            public void CopyTo(T[] array) => NativeArray<T>.Copy(this, array);
            public void CopyTo(NativeArray<T> array) => NativeArray<T>.Copy(this, array);
            public T[] ToArray()
            {
                // F-05：与索引器/ToArray（拥有者）保持一致——必须做安全句柄检查，
                // 否则 Disposed/帧末 Reset 之后的 ReadOnly 视图会静默拷贝已释放内存。
                SafetyHandleManager.CheckReadAndThrow(_safety);
                var arr = new T[_length];
                fixed (void* dst = arr)
                    UnsafeUtility.MemCpy(dst, _bufferRO, _length * sizeof(T));
                return arr;
            }
        }

        // 释放作业
        //        internal unsafe struct NativeArrayDisposeJob : IJob
        //        {
        //            public Allocator Allocator;
        //            public void* Buffer;
        //            public AtomicSafetyHandle Safety;
        //#if DEBUG
        //            public DisposeSentinel Sentinel;
        //#endif
        //            public void Execute()
        //            {
        //                SafetyHandleManager.Release(ref Safety);
        //                UnsafeUtility.Free(Buffer, Allocator);
        //#if DEBUG
        //                Sentinel?.Dispose();
        //#endif
        //            }
        //        }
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
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            UnsafeUtility.MemCpy(dst._buffer, src._buffer, src.Length * sizeof(T));
        }

        public static void Copy(NativeArray<T> src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            byte* srcPtr = (byte*)src._buffer + srcIndex * sizeof(T);
            byte* dstPtr = (byte*)dst._buffer + dstIndex * sizeof(T);
            UnsafeUtility.MemCpy(dstPtr, srcPtr, length * sizeof(T));
        }

        // 从 NativeArray 到 T[]
        public static void Copy(NativeArray<T> src, T[] dst)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* dstPtr = dst)
                UnsafeUtility.MemCpy(dstPtr, src._buffer, src.Length * sizeof(T));
        }

        public static void Copy(NativeArray<T> src, int srcIndex, T[] dst, int dstIndex, int length)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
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
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* srcPtr = src)
                UnsafeUtility.MemCpy(dst._buffer, srcPtr, src.Length * sizeof(T));
        }

        public static void Copy(T[] src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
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
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            UnsafeUtility.MemCpy(dst._buffer, src._bufferRO, src.Length * sizeof(T));
        }

        public static void Copy(ReadOnly src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            SafetyHandleManager.CheckWriteAndThrow(dst._safety);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            byte* srcPtr = (byte*)src._bufferRO + srcIndex * sizeof(T);
            byte* dstPtr = (byte*)dst._buffer + dstIndex * sizeof(T);
            UnsafeUtility.MemCpy(dstPtr, srcPtr, length * sizeof(T));
        }

        // 从 ReadOnly 到 T[]
        public static void Copy(ReadOnly src, T[] dst)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            if (src.Length != dst.Length)
                throw new ArgumentException("Source and destination lengths must be equal.");
            fixed (void* dstPtr = dst)
                UnsafeUtility.MemCpy(dstPtr, src._bufferRO, src.Length * sizeof(T));
        }

        public static void Copy(ReadOnly src, int srcIndex, T[] dst, int dstIndex, int length)
        {
            SafetyHandleManager.CheckReadAndThrow(src._safety);
            ValidateRange(srcIndex, length, src.Length);
            ValidateRange(dstIndex, length, dst.Length);
            fixed (void* dstPtr = dst)
            {
                byte* srcPtr = (byte*)src._bufferRO + srcIndex * sizeof(T);
                byte* dstPtr2 = (byte*)dstPtr + dstIndex * sizeof(T);
                UnsafeUtility.MemCpy(dstPtr2, srcPtr, length * sizeof(T));
            }
        }

        internal static NativeArray<T> CreateView(void* buffer, int length, AtomicSafetyHandle safety, Allocator allocator)
        {
            return new NativeArray<T>(buffer, length, allocator, safety, isOwner: false);
        }
    }

    public unsafe partial struct NativeArray<T>
    {
        /// <summary>复制此 NativeArray 的内容到目标 NativeArray。</summary>
        /// <param name="destination">目标 NativeArray，其长度必须至少与此数组相同。</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public void CopyTo(NativeArray<T> destination)
        {
            SafetyHandleManager.CheckReadAndThrow(_safety);
            SafetyHandleManager.CheckWriteAndThrow(destination._safety);
            if (destination.Length < _length)
                throw new ArgumentException("Destination array is too small.");
            UnsafeUtility.MemCpy(destination._buffer, _buffer, _length * sizeof(T));
        }

        public AtomicSafetyHandle GetAtomicSafetyHandle() => _safety;
    }
}
