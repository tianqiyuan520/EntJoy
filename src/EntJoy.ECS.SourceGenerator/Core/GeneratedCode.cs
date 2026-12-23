using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>HintName/类名片段：非法字符换成下划线，再追加全限定名的稳定哈希，避免 A_B.C 与 A.B.C 归一后碰撞。</summary>
    internal static class HintNames
    {
        public static string Sanitize(string fullName)
        {
            var sb = new System.Text.StringBuilder(fullName.Length + 17);
            foreach (char c in fullName)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            ulong hash = 14695981039346656037UL;
            foreach (char c in fullName)
                hash = unchecked((hash ^ c) * 1099511628211UL);
            sb.Append('_').Append(hash.ToString("X16"));
            return sb.ToString();
        }
    }

    /// <summary>一次生成结果。按值相等，增量管线据此在内容未变时跳过下游重新发射。</summary>
    internal sealed class GeneratedCode : IEquatable<GeneratedCode>
    {
        public string? HintName;
        public string? Source;
        public List<Diagnostic> Diagnostics = new();

        public bool Equals(GeneratedCode? other)
        {
            if (other is null) return false;
            if (Diagnostics.Count != other.Diagnostics.Count) return false;
            if (!string.Equals(HintName, other.HintName, StringComparison.Ordinal)) return false;
            if (!string.Equals(Source, other.Source, StringComparison.Ordinal)) return false;
            for (int i = 0; i < Diagnostics.Count; i++)
            {
                if (Diagnostics[i].Id != other.Diagnostics[i].Id) return false;
                if (Diagnostics[i].GetMessage() != other.Diagnostics[i].GetMessage()) return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as GeneratedCode);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = HintName?.GetHashCode() ?? 0;
                hash = (hash * 397) ^ (Source?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ Diagnostics.Count;
                return hash;
            }
        }
    }
}
