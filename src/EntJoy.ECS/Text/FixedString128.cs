using System;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    /// <summary>UTF-8 内联短文本，最多 128 字节。长度与字均为公开字段，原生转译按相同布局读取。</summary>
    public struct FixedString128
    {
        public const int Capacity = 128;

        public ulong Word0, Word1, Word2, Word3, Word4, Word5, Word6, Word7;
        public ulong Word8, Word9, Word10, Word11, Word12, Word13, Word14, Word15;
        public int Length;

        public bool IsEmpty => Length == 0;

        /// <summary>写入 UTF-8 文本；超过 128 字节返回 false 且不修改当前值。</summary>
        public bool TrySet(string value)
        {
            Span<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Word0, 16));
            if (!FixedStringText.TrySet(value, bytes, out int length)) return false;
            Length = length;
            return true;
        }

        public static FixedString128 From(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var result = default(FixedString128);
            if (!result.TrySet(value))
                throw new ArgumentException("Text exceeds FixedString128's 128-byte capacity.", nameof(value));
            return result;
        }

        /// <summary>当前文本的 UTF-8 字节；长度字段超出容量或字节不是合法 UTF-8 时抛错。</summary>
        public ReadOnlySpan<byte> AsReadOnlySpan()
        {
            if ((uint)Length > Capacity)
                throw new InvalidOperationException("FixedString128 length exceeds its capacity.");
            return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Word0, 16)).Slice(0, Length);
        }

        public override string ToString() => FixedStringText.Decode(AsReadOnlySpan());
    }
}
