using System;

namespace EntJoy.ECS
{
    /// <summary>可选组件值快照；缺失与存在的 default(T) 由 HasValue 区分。</summary>
    public readonly struct Optional<T> where T : struct
    {
        private readonly T _value;
        public bool HasValue { get; }
        public T Value => HasValue ? _value : throw new InvalidOperationException("Optional component value is missing.");

        private Optional(T value, bool hasValue)
        {
            _value = value;
            HasValue = hasValue;
        }

        public static Optional<T> Some(T value) => new(value, true);
        public static Optional<T> None => default;
        public bool TryGet(out T value)
        {
            value = _value;
            return HasValue;
        }
        public T GetValueOrDefault() => HasValue ? _value : default;
        public T GetValueOrDefault(T fallback) => HasValue ? _value : fallback;
        public static implicit operator Optional<T>(T value) => Some(value);
    }

    /// <summary>查询块中可选组件列的只读范围；组件缺失时 HasValue 为 false、Span 为默认。</summary>
    public readonly ref struct OptionalSpan<T> where T : struct
    {
        private readonly ReadOnlySpan<T> _span;
        public bool HasValue { get; }
        public ReadOnlySpan<T> Span => HasValue ? _span : throw new InvalidOperationException("Optional component column is missing in this chunk.");
        public int Length => HasValue ? _span.Length : 0;
        public bool IsEmpty => Length == 0;
        internal OptionalSpan(ReadOnlySpan<T> span, bool hasValue)
        {
            _span = span;
            HasValue = hasValue;
        }
        public static OptionalSpan<T> Some(ReadOnlySpan<T> span) => new(span, true);
        public static OptionalSpan<T> None => default;
        public bool TryGetSpan(out ReadOnlySpan<T> span)
        {
            span = HasValue ? _span : default;
            return HasValue;
        }
    }
}
