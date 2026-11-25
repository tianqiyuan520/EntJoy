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
        // 块布局：[slab 基址 8B][job 字节数 4B][填充 4B][job 数据]
        private const int HeaderSize = 16;
        private const int StartBlocks = 64;

        private readonly List<IntPtr> _slabs = new();
        private int _stride;
        private IntPtr _slab;
        private int _capacity;
        private int _used;

        internal static readonly IntPtr CleanupPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&Release;

        /// <summary>块归还：计数减到 0 时释放整块。worker 线程调用，不得再进托管锁。</summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Release(void* context)
        {
            // 与池化路径一致：job 完整结束点才释放本 ctx 的读写声明，早于此会清空兄弟 tile 的读者计数。
            SafetyHandleManager.ReleaseWritesForContext((nint)context);
            SafetyHandleManager.ReleaseReadsForContext((nint)context);
            byte* block = (byte*)context - HeaderSize;
            byte* slab = *(byte**)block;
            if (Interlocked.Decrement(ref *(int*)slab) == 0)
                Marshal.FreeHGlobal((IntPtr)slab);
        }

        internal IntPtr Alloc<T>(ref T job) where T : struct
        {
            int size = Unsafe.SizeOf<T>();
            int needed = (HeaderSize + size + 15) & ~15;
            if (_slab == IntPtr.Zero || _used == _capacity || needed > _stride)
                Grow(needed);

            byte* block = (byte*)_slab + (long)_used * _stride;
            *(byte**)block = (byte*)_slab;
            *(int*)(block + 8) = size;
            Unsafe.CopyBlockUnaligned(block + HeaderSize, Unsafe.AsPointer(ref job), (uint)size);
            _used++;
            Interlocked.Increment(ref *(int*)_slab);
            return (IntPtr)(block + HeaderSize);
        }

        private void Grow(int stride)
        {
            if (stride > _stride) _stride = stride;
            int capacity = _capacity == 0 ? StartBlocks : _capacity * 2;
            IntPtr slab = Marshal.AllocHGlobal(capacity * _stride);
            *(int*)slab = 0;
            _slabs.Add(slab);
            _slab = slab;
            _capacity = capacity;
            _used = 0;
        }
    }
}
