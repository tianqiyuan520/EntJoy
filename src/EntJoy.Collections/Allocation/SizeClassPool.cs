using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.Collections
{
    /// <summary>大小类池的共享底层：索引换算与惰性建栈，供常驻分配器与临时分配器共用。</summary>
    internal static class SizeClassPool
    {
        /// <summary>ceil(log2(size)) → 2 的幂 size-class 索引。</summary>
        public static int Index(int size)
        {
            if (size <= 1) return 0;
            return (int)BitOperations.Log2((uint)(size - 1)) + 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConcurrentStack<IntPtr> GetOrCreate(ConcurrentStack<IntPtr>[] classes, int idx)
        {
            var cls = classes[idx];
            if (cls != null) return cls;
            var fresh = new ConcurrentStack<IntPtr>();
            return Interlocked.CompareExchange(ref classes[idx], fresh, null) ?? fresh;
        }
    }
}
