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
        // slab 头部与块区分离：计数器占 slab 前 16 字节，否则会覆盖第 0 块的块头。
        private const int SlabHeaderSize = 16;
        private const int StartBlocks = 64;

        private readonly List<(IntPtr Slab, int Capacity, int Used)> _slabs = new();
        private int _stride;
        private IntPtr _slab;
        private int _capacity;
        private int _used;

        internal static readonly IntPtr CleanupPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void*, void>)&Release;

        /// <summary>块归还：计数减到 0 时释放整块。worker 线程调用，不得再进托管锁。</summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Release(void* context) => ReleaseBlock((IntPtr)context);

        /// <summary>未提交即销毁时的回收入口，与 worker 侧回调同一套记账。</summary>
        internal static void ReleaseBlock(IntPtr context)
        {
            if (context == IntPtr.Zero) return;
            // 与池化路径一致：job 完整结束点才释放本 ctx 的读写声明，早于此会清空兄弟 tile 的读者计数。
            SafetyHandleManager.ReleaseWritesForContext(context);
            SafetyHandleManager.ReleaseReadsForContext(context);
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

            byte* block = (byte*)_slab + SlabHeaderSize + (long)_used * _stride;
            *(byte**)block = (byte*)_slab;
            *(int*)(block + 8) = size;
            Unsafe.CopyBlockUnaligned(block + HeaderSize, Unsafe.AsPointer(ref job), (uint)size);
            _used++;
            return (IntPtr)(block + HeaderSize);
        }

        private void Grow(int stride)
        {
            if (stride > _stride) _stride = stride;
            int capacity = _capacity == 0 ? StartBlocks : _capacity * 2;
            IntPtr slab = Marshal.AllocHGlobal(SlabHeaderSize + capacity * _stride);
            // 计数器按容量预置：分配路径不再需要原子自增，释放路径按块递减。
            *(int*)slab = capacity;
            // 旧块换字宽时可能远未满：先把已用数记下，供 Dispose 结算尾部
            if (_slab != IntPtr.Zero && _slabs.Count > 0)
                _slabs[_slabs.Count - 1] = ((IntPtr Slab, int Capacity, int Used))(_slabs[_slabs.Count - 1].Slab, _slabs[_slabs.Count - 1].Capacity, _used);
            _slabs.Add((slab, capacity, 0));
            _slab = slab;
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
                    Marshal.FreeHGlobal(entry.Slab);
            }
            _slabs.Clear();
            _slab = IntPtr.Zero;
            _capacity = 0;
            _used = 0;
            _stride = 0;
        }
    }
}
