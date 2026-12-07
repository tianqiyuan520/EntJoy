using Microsoft.CodeAnalysis;
using EntJoy.Analyzer;

namespace NativeTranspiler.Analyzer.Common
{

    /// <summary>
    /// 生成代码里以 <c>s_&lt;job&gt;_…</c> / <c>Get_&lt;job&gt;_…</c> 形式存在的成员名。
    /// </summary>
    /// <remarks>
    /// 这些名字同时出现在"声明它的发射器"和"读它的发射器"里，过去是各写一遍字面量。
    /// 集中到这里之后，改名只改一处，且命名规则本身一眼可读。
    /// </remarks>
    internal static class BindingsNames
    {
        internal static string Token(INamedTypeSymbol job) => JobIdentifier.Token(job);
        internal static string ChunkFuncPtr(INamedTypeSymbol job) => $"s_{Token(job)}_ChunkFuncPtr";
        internal static string ChunkRangeFuncPtr(INamedTypeSymbol job) => $"s_{Token(job)}_ChunkRangeFuncPtr";
        internal static string ChunkEntityBatchFuncPtr(INamedTypeSymbol job) => $"s_{Token(job)}_ChunkEntityBatchFuncPtr";
        internal static string BatchFuncPtr(INamedTypeSymbol job) => $"s_{Token(job)}_BatchFuncPtr";
        internal static string JobFuncPtr(INamedTypeSymbol job) => $"s_{Token(job)}_JobFuncPtr";
        internal static string RequiredComponentTypeIds(INamedTypeSymbol job) => $"s_{Token(job)}_RequiredComponentTypeIds";
        internal static string RequiredSharedTypeIds(INamedTypeSymbol job) => $"s_{Token(job)}_RequiredSharedTypeIds";
        internal static string ContextSize(INamedTypeSymbol job) => $"ContextSize_{Token(job)}";
        internal static string WriteJobFields(INamedTypeSymbol job) => $"WriteJobFields_{Token(job)}";
        internal static string BatchFuncDelegate(INamedTypeSymbol job) => $"s_{Token(job)}_BatchFunc";
        internal static string ScheduledBatchFuncDelegate(INamedTypeSymbol job) => $"s_{Token(job)}_ScheduledBatchFunc";
        internal static string ExecuteMethod(INamedTypeSymbol job, string suffix = "")
            => $"{Token(job)}_Execute{suffix}";
        internal static string BatchExecuteMethod(INamedTypeSymbol job, string suffix = "")
            => $"{Token(job)}_Execute_Batch{suffix}";

        /// <summary>index 形适配器 getter 的 C# 方法名；与原生入口名成对，改动要两边一起。</summary>
        internal static string IndexAdapterGetter(INamedTypeSymbol job) => $"Get_{Token(job)}_IndexAdapterPtr";
    }
}
