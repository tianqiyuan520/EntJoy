using System;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>文本协议/拼写层的字符扫描原语；语义分类应使用 Roslyn 符号或结构化值。</summary>
    internal static class TextScan
    {
        internal static bool HasPrefix(string text, string prefix, bool ignoreCase = false)
            => text.Length >= prefix.Length
                && string.Compare(text, 0, prefix, 0, prefix.Length,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;

        internal static bool HasSuffix(string text, string suffix, bool ignoreCase = false)
            => text.Length >= suffix.Length
                && string.Compare(text, text.Length - suffix.Length, suffix, 0, suffix.Length,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;

        internal static int FindSubstring(string text, string value, int start = 0, bool ignoreCase = false)
        {
            if (value.Length == 0) return Math.Min(start, text.Length);
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            for (int index = Math.Max(0, start); index <= text.Length - value.Length; index++)
                if (string.Compare(text, index, value, 0, value.Length, comparison) == 0)
                    return index;
            return -1;
        }

        internal static int FindLastChar(string text, char value)
        {
            for (int index = text.Length - 1; index >= 0; index--)
                if (text[index] == value) return index;
            return -1;
        }

        internal static int FindLastSubstring(string text, string value)
        {
            if (value.Length == 0) return text.Length;
            for (int index = text.Length - value.Length; index >= 0; index--)
                if (string.CompareOrdinal(text, index, value, 0, value.Length) == 0)
                    return index;
            return -1;
        }

        internal static bool ContainsChar(string text, char value)
        {
            for (int index = 0; index < text.Length; index++)
                if (text[index] == value) return true;
            return false;
        }
    }
}
