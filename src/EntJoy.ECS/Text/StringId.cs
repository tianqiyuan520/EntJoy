using System;

namespace EntJoy.ECS
{
    /// <summary>World 字符串表内的文本身份。零值未解析；Job 中只比较整数。</summary>
    public readonly struct StringId : IEquatable<StringId>, IComparable<StringId>
    {
        public static readonly StringId None = default;

        public readonly int Value;

        internal StringId(int value) => Value = value;

        public bool IsNone => Value == 0;

        public bool Equals(StringId other) => Value == other.Value;

        public override bool Equals(object obj) => obj is StringId other && Equals(other);

        public override int GetHashCode() => Value;

        public int CompareTo(StringId other) => Value.CompareTo(other.Value);

        public override string ToString() => IsNone ? "StringId.None" : "StringId(" + Value + ")";

        public static bool operator ==(StringId left, StringId right) => left.Value == right.Value;

        public static bool operator !=(StringId left, StringId right) => left.Value != right.Value;

        public static bool operator <(StringId left, StringId right) => left.Value < right.Value;

        public static bool operator <=(StringId left, StringId right) => left.Value <= right.Value;

        public static bool operator >(StringId left, StringId right) => left.Value > right.Value;

        public static bool operator >=(StringId left, StringId right) => left.Value >= right.Value;
    }
}
