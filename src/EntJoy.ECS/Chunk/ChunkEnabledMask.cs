using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// 单个 Chunk 的实体级筛选结果。两种状态必须能从类型上区分：
    /// <list type="bullet">
    /// <item><c>All(n)</c>：无过滤，整块 n 个实体都参与；</item>
    /// <item>带位图：有过滤，第 i 位表示块的槽位 i 是否参与。</item>
    /// </list>
    /// 不要用"长度为 0"判断有无过滤：空块的长度同样是 0，两种含义混在一起会让遍历写法与判定写法给出相反结果。
    /// </summary>
    public unsafe ref struct ChunkEnabledMask
    {
        private readonly Span<ulong> _bits;
        private readonly int _length;
        private readonly int _ulongCount;    // 位图占用的 ulong 数量
        private readonly bool _filtered;

        private ChunkEnabledMask(Span<ulong> bits, int length, bool filtered)
        {
            _bits = bits;
            _length = length;
            _ulongCount = filtered ? GetWordCount(length) : 0;
            _filtered = filtered;
        }

        internal static int GetWordCount(int entityCount) => (int)(((long)entityCount + 63) >> 6);

        internal ChunkEnabledMask(Span<ulong> bits, int length) : this(bits, length, filtered: true) { }

        /// <summary>无过滤：块内 <paramref name="entityCount"/> 个实体全部参与。</summary>
        internal static ChunkEnabledMask All(int entityCount) => new(default, entityCount, filtered: false);

        /// <summary>是否存在实体级过滤（Enabled 位图或关系目标）。</summary>
        public bool HasFilter => _filtered;

        /// <summary>位图覆盖的槽位数；无过滤时为 0（此时整块参与，用 <see cref="TryGetNextRange"/> 或 <see cref="IsEnabled"/> 遍历）。</summary>
        public int Length => _filtered ? _length : 0;

        /// <summary>位图占用的 ulong 数量（实体数按 64 向上取整）；无过滤时为 0。</summary>
        public int UlongCount => _ulongCount;

        internal bool HasMatches
        {
            get
            {
                if (_length == 0) return false;
                if (!_filtered) return true;
                for (int i = 0; i < _ulongCount - 1; i++)
                    if (_bits[i] != 0) return true;
                ulong last = _bits[_ulongCount - 1];
                int tail = _length & 63;
                return tail == 0 ? last != 0 : (last & ((1UL << tail) - 1)) != 0;
            }
        }

        /// <summary>
        /// 位图（每 bit 一个实体，位 0 = 实体 0）。无过滤时为空 span：
        /// 需要逐位时先看 <see cref="HasFilter"/>，否则用 <see cref="IsEnabled"/> 或 <see cref="TryGetNextRange"/>。
        /// </summary>
        public Span<ulong> Bits
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _bits;
        }

        /// <summary>按连续启用区间推进；无过滤时给出覆盖整块的一个区间。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetNextRange(ref int start, out int rangeStart, out int rangeEnd)
        {
            if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
            if (!_filtered)
            {
                if (start > 0 || _length == 0) { start = _length; rangeStart = rangeEnd = 0; return false; }
                rangeStart = 0;
                rangeEnd = _length;
                start = _length;
                return true;
            }
            if (start >= _length || !TryFindEnabledBit(start, out int pos))
            {
                start = Math.Min(start, _length);
                rangeStart = rangeEnd = 0;
                return false;
            }
            rangeStart = pos;
            int wordIndex = pos >> 6;
            long end = (long)pos + CountTrailingOnes(_bits[wordIndex] >> (pos & 63));
            while (end < _length && (end & 63) == 0)
            {
                int ones = CountTrailingOnes(_bits[++wordIndex]);
                end += ones;
                if (ones < 64) break;
            }
            start = rangeEnd = (int)Math.Min(_length, end);
            return true;
        }

        // 从 pos 起找第一个启用位；跨过整字为 0 的区间，找不到时返回 false。
        private bool TryFindEnabledBit(int pos, out int found)
        {
            int ulongIdx = pos >> 6;
            ulong current = _bits[ulongIdx] & (ulong.MaxValue << (pos & 63));
            while (current == 0 && ++ulongIdx < _ulongCount) current = _bits[ulongIdx];
            if (current == 0) { found = 0; return false; }
            found = (ulongIdx << 6) + BitOperations.TrailingZeroCount(current);
            return found < _length;
        }

        private static int CountTrailingOnes(ulong value)
            => BitOperations.TrailingZeroCount(~value);

        // 逐位访问
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEnabled(int index)
        {
            if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException();
            if (!_filtered) return true;
            int ulongIdx = index >> 6;
            int bit = index & 63;
            return (_bits[ulongIdx] & 1UL << bit) != 0;
        }
    }
}
