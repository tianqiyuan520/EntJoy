using System;
using EntJoy.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 一批作业共用的上下文内存：整块一次分配，逐 Job 只做指针加法；
    /// 归还由 worker 侧的回收回调按块计数，最后一块归还时整块释放。
    /// 所有权全在托管侧，原生只持有指针。
    /// </summary>
    internal sealed unsafe class ContextSlab
    {
        private const int StartBlocks = 64;

        private readonly List<(IntPtr Slab, int Capacity, int Used)> _slabs = new();
        private int _stride;
        private int _alignment;
        private IntPtr _slab;
        private int _capacity;
        private int _used;

        internal static readonly IntPtr CleanupPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&Release;

        /// <summary>归还作业上下文，最后一块归还时释放整组内存。</summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Release(void* context) => ReleaseBlock((IntPtr)context);

        /// <summary>未提交即销毁时的回收入口，与 worker 侧回调同一套记账。</summary>
        internal static void ReleaseBlock(IntPtr context)
        {
            if (context == IntPtr.Zero) return;
            // 与池化路径一致：job 完整结束点才释放本 ctx 的读写声明，早于此会清空兄弟 tile 的读者计数。
            SafetyHandleManager.ReleaseJobDeclarations(context);
            byte* slab = *((byte**)context - 1);
            if (Interlocked.Decrement(ref *(int*)slab) == 0)
                NativeMemory.AlignedFree(slab);
        }

        internal IntPtr Alloc<T>(ref T job) where T : struct
        {
            int size = Unsafe.SizeOf<T>();
            int alignment = Math.Max(Math.Max(_alignment, IntPtr.Size), ValueAlignment<T>.Bytes);
            int needed = checked((alignment + size + alignment - 1) & -alignment);
            if (_slab == IntPtr.Zero || _used == _capacity || needed > _stride || alignment != _alignment)
                Grow(needed, alignment);

            byte* payload = (byte*)_slab + 2 * _alignment + (long)_used * _stride;
            *((byte**)payload - 1) = (byte*)_slab;
            Unsafe.CopyBlockUnaligned(ref *payload, ref Unsafe.As<T, byte>(ref job), (uint)size);
            _used++;
            return (IntPtr)payload;
        }

        private void Grow(int needed, int alignment)
        {
            int stride = checked((Math.Max(needed, _stride) + alignment - 1) & -alignment);
            int capacity = _capacity == 0 ? StartBlocks : checked(_capacity * 2);
            long bytes = checked((long)alignment + (long)capacity * stride);
            if (bytes > (long)nint.MaxValue)
                throw new OverflowException("Job context slab is too large.");
            _slabs.EnsureCapacity(checked(_slabs.Count + 1));
            IntPtr slab = (IntPtr)NativeMemory.AlignedAlloc(checked((nuint)bytes), (nuint)alignment);
            // 计数器按容量预置：分配路径不再需要原子自增，释放路径按块递减。
            *(int*)slab = capacity;
            // 旧块换字宽时可能远未满：先把已用数记下，供 Dispose 结算尾部
            if (_slab != IntPtr.Zero && _slabs.Count > 0)
                _slabs[_slabs.Count - 1] = ((IntPtr Slab, int Capacity, int Used))(_slabs[_slabs.Count - 1].Slab, _slabs[_slabs.Count - 1].Capacity, _used);
            _slabs.Add((slab, capacity, 0));
            _slab = slab;
            _stride = stride;
            _alignment = alignment;
            _capacity = capacity;
            _used = 0;
        }

        /// <summary>释放未分配出去的块；已提交的块由 worker 侧回调递减，归零时整块释放。</summary>
        internal void Dispose()
        {
            for (int i = 0; i < _slabs.Count; i++)
            {
                var entry = _slabs[i];
                bool last = i == _slabs.Count - 1;
                int used = last ? _used : entry.Used;
                int unused = entry.Capacity - used;
                if (unused <= 0) continue;
                int* remaining = (int*)entry.Slab;
                if (Interlocked.Add(ref *remaining, -unused) == 0)
                    NativeMemory.AlignedFree((void*)entry.Slab);
            }
            _slabs.Clear();
            _slab = IntPtr.Zero;
            _capacity = 0;
            _used = 0;
            _stride = 0;
            _alignment = 0;
        }
    }
}
