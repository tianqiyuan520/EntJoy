using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>合并启用条件的位图；没有条件时返回全匹配位。</summary>
    public static unsafe class QueryEntityRange
    {
        internal static ulong EnabledWord(Chunk chunk, int[] componentColumns, int wordIndex)
        {
            if (componentColumns.Length == 0) return ulong.MaxValue;

            ulong result = ulong.MaxValue;
            bool found = false;
            foreach (int column in componentColumns)
            {
                // 缺列表示配置的 Enabled/Disabled 类型不在该原型：与 QueryFilterMask 一致，整块不匹配。
                if (column == -1) return 0;
                bool disabled = column < -1;
                int resolvedColumn = disabled ? -column - 2 : column;
                ulong* bitmap = chunk.GetEnableBitMapPointer(resolvedColumn);
                if (bitmap == null) continue;
                result &= disabled ? ~bitmap[wordIndex] : bitmap[wordIndex];
                found = true;
                if (result == 0) break;
            }
            // 没有任何位图 ⇒ 这些组件在该原型里不是 enableable ⇒ 全部实体都算启用。
            // 返回 0 会把整块跳过，与 QueryFilterMask 的"位图缺失当无此过滤"相反。
            return found ? result : ulong.MaxValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int End(ulong mask, int start, int count)
        {
            int offset = start & 63;
            int length = Math.Min(64 - offset, count - start);
            return start + Math.Min(length, BitOperations.TrailingZeroCount(~(mask >> offset)));
        }
    }
}
