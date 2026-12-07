using Microsoft.CodeAnalysis;

namespace EntJoy.Analyzer
{
    internal static class JobIdentifier
    {
        /// <summary>跨程序集生成时稳定的 job 成员名片段，避免同名类型在不同命名空间冲突。</summary>
        internal static string Token(INamedTypeSymbol job)
        {
            string fullName = job.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            ulong hash = 14695981039346656037UL;
            foreach (char c in fullName)
                hash = unchecked((hash ^ c) * 1099511628211UL);
            return $"{job.Name}_{hash:X16}";
        }
    }
}
