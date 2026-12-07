using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// 一个 job 的派生事实：调度形态、后端、shared 组件。
    /// </summary>
    /// <remarks>
    /// 这些事实在每个发射器里都要用到，过去是各自重复推导（同一个集合采集两次、同一个后端判断写四遍）。
    /// 现在统一从 <see cref="For"/> 取一次，发射器只读字段，不自己再算。
    /// 新增事实时加在这里一处，所有发射器同一时刻看到同一个答案。
    /// </remarks>
    internal sealed class JobFacts
    {
        private JobFacts(bool isChunk, bool isEntity, bool isRange, bool isFor, bool isIspc, bool usesIspcMT,
            List<INamedTypeSymbol> sharedTypes)
        {
            IsChunk = isChunk;
            IsEntity = isEntity;
            IsRange = isRange;
            IsFor = isFor;
            IsIspc = isIspc;
            UsesIspcMT = usesIspcMT;
            SharedTypes = sharedTypes;
            HasShared = sharedTypes.Count > 0;
        }

        /// <summary>IJobChunk 形态（含 IJobEntity，二者都走 chunk 调度）。</summary>
        internal bool IsChunk { get; }

        /// <summary>IJobEntity 形态。</summary>
        internal bool IsEntity { get; }

        /// <summary>IJobParallelFor 形态。</summary>
        internal bool IsRange { get; }

        /// <summary>IJobFor 形态（单线程串行语义）。</summary>
        internal bool IsFor { get; }

        /// <summary>后端为 ISPC。</summary>
        internal bool IsIspc { get; }

        /// <summary>该 job 自己调度（task 内部再并行），托管侧保留 delegate。</summary>
        internal bool UsesIspcMT { get; }

        /// <summary>带 shared 组件。shared 值是 per-chunk 的，EntityBatch adapter 因此不存在。</summary>
        internal bool HasShared { get; }

        /// <summary>shared 组件类型列表（<see cref="HasShared"/> 为 false 时为空集合）。</summary>
        internal List<INamedTypeSymbol> SharedTypes { get; }

        /// <summary>只算形态（不需要 Compilation）：签名里拿不到编译上下文的发射器用这个。</summary>
        internal static JobFacts ForShape(INamedTypeSymbol jobStruct)
            => new JobFacts(
                CppJobGenerator.IsChunkScheduledJob(jobStruct),
                CppJobGenerator.IsEntityJob(jobStruct),
                CppJobGenerator.IsRangeScheduledJob(jobStruct),
                CppJobGenerator.IsForJob(jobStruct),
                isIspc: false,
                usesIspcMT: false,
                sharedTypes: new List<INamedTypeSymbol>());
        /// <summary>算一次，供该 job 的全部发射器读取。</summary>
        internal static JobFacts For(INamedTypeSymbol jobStruct, Compilation compilation, INamedTypeSymbol? attrSymbol)
            => new JobFacts(
                CppJobGenerator.IsChunkScheduledJob(jobStruct),
                CppJobGenerator.IsEntityJob(jobStruct),
                CppJobGenerator.IsRangeScheduledJob(jobStruct),
                CppJobGenerator.IsForJob(jobStruct),
                AttributeHelper.IsIspcBackend(jobStruct, attrSymbol),
                AttributeHelper.HasUseISPC_MT(jobStruct, attrSymbol),
                CppJobGenerator.CollectSharedComponentTypes(jobStruct, compilation));
    }
}
