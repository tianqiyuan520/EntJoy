using System;
using System.Runtime.CompilerServices;

namespace EntJoy
{
    public unsafe ref struct BitMask
    {
        private readonly ulong* _bits;      // 指向 ulong 位图数组的指针
        private readonly int _length;        // 实体数量
        private readonly int _start;         // 视图在底层位图中的起始实体

        // 公开构造：生成代码（ChunkResult<T0..Tn> 等编译进调用方程序集）需要从 chunk
        // 位图指针构造 BitMask；原 internal 仅 EntJoy.ECS 可访问，放宽为 public 无行为变化。
        public BitMask(ulong* bits, int length)
            : this(bits, length, 0)
        {
        }

        public BitMask(ulong* bits, int length, int start)
        {
            // 位图区间必须落在 int 可表示的范围里：_start 溢出会让下标算到相邻块。
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
            if ((long)start + length > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(length));
            _bits = bits;
            _length = length;
            _start = start;
        }

        public int Length => _length;

        public bool this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (_bits == null) throw new InvalidOperationException("BitMask is not initialized.");
                if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException();
                long absoluteIndex = (long)_start + index;
                int ulongIndex = (int)(absoluteIndex >> 6);
                int bitOffset = (int)(absoluteIndex & 63);
                return (_bits[ulongIndex] & (1UL << bitOffset)) != 0;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (_bits == null) throw new InvalidOperationException("BitMask is not initialized.");
                if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException();
                long absoluteIndex = (long)_start + index;
                int ulongIndex = (int)(absoluteIndex >> 6);
                int bitOffset = (int)(absoluteIndex & 63);
                if (value)
                    _bits[ulongIndex] |= 1UL << bitOffset;
                else
                    _bits[ulongIndex] &= ~(1UL << bitOffset);
            }
        }

        public ulong* UnsafePtr => _bits;
    }
}
