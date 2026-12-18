using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>Job 导出名、接口判别和 C++ 元素类型名。</summary>
    public static partial class CppJobGenerator
    {
        public static string GetCppJobFunctionName(INamedTypeSymbol jobStruct)
        {
            var safeNamespace = SymbolHelper.NamespaceToken(jobStruct.ContainingNamespace);
            var safeTypePath = SymbolHelper.Sanitize(SymbolHelper.BuildFullTypePath(jobStruct));
            return SymbolHelper.CollapseUnderscores($"SharpNative_Job_{safeNamespace}_{safeTypePath}_Execute");
        }

        public static bool IsParallelForJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelFor));

        /// <summary>
        /// IJobParallelForBatch：`Execute(int startIndex, int count)`，每批一次调用（不再逐 index 循环）。
        /// 使用批形态 adapter；调度器保留显式批次边界，逐索引 Job 的连续区间可合并。
        /// </summary>
        public static bool IsParallelForBatchJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch));

        /// <summary>所有"批调度"（range/batch）job：绑定层与代码生成层都按同一形态处理。</summary>
        public static bool IsRangeScheduledJob(INamedTypeSymbol jobStruct) =>
            IsParallelForJob(jobStruct) || IsForJob(jobStruct) || IsParallelForBatchJob(jobStruct);
        public static bool IsForJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobFor));
        public static bool IsIJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJob));
        public static bool IsChunkJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk));
        public static bool IsEntityJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity));
        public static bool IsChunkScheduledJob(INamedTypeSymbol jobStruct) =>
            IsChunkJob(jobStruct) || IsEntityJob(jobStruct);

        /// <summary>
        /// 获取容器类型的元素类型的 C++ 表示
        /// </summary>
        private static string GetCppElementType(ITypeSymbol containerType)
        {
            if (containerType is INamedTypeSymbol named && named.IsGenericType)
            {
                var elemType = NativeTranspiler.GetContainerElementType(named);
                return (NativeTranspiler.IsReadOnlyNativeArray(named) ? "const " : "") + NativeTranspiler.MapCSharpTypeToCpp(elemType);
            }
            return "void";
        }

        public static string GetEntityBatchAdapterFunctionName(INamedTypeSymbol jobStruct)
        {
            return GetCppJobFunctionName(jobStruct) + "_EntityBatchAdapter";
        }

    }
}
