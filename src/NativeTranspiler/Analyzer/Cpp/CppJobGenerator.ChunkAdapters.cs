using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {


        /// <summary>
        /// 构造 chunk 体翻译器。必需组件列与 shared 列在这里统一收集：每个适配器各自收集会重复遍历同一批符号，
        /// 且四处构造点必须保持一致。
        /// </summary>
        private static CppChunkStatementTranslator CreateChunkTranslator(SemanticModel semanticModel,
            INamedTypeSymbol jobStruct, Compilation compilation, bool useFastMath)
            => new CppChunkStatementTranslator(semanticModel, jobStruct,
                CollectChunkNativeArrayTypes(jobStruct, compilation),
                CollectSharedComponentTypes(jobStruct, compilation),
                useFastMath);

        /// <summary>
        /// chunk 上下文的头部解算：跳过 header、全启用类型表、必需类型表，得到 job 字段起点。
        /// 布局由 __EntJoyChunkContextHeader 决定，C++ 与 ISPC 两个后端必须用同一段解码。
        /// </summary>
        internal static void AppendChunkContextPrologue(StringBuilder sb)
        {
            AppendAt(sb, 1, "auto* __header = (__EntJoyChunkContextHeader*)context;");
            AppendAt(sb, 1, "char* __jobContext = __EntJoyJobContext(context);");
        }
        // 作业以可写方式访问的列在进入块体时置位，粒度为整块。
        internal static void AppendColumnChangeMarks(StringBuilder sb, HashSet<int> writableRequiredIndices, int indent)
        {
            if (writableRequiredIndices.Count == 0) return;
            AppendAt(sb, indent, "if (__chunkData->changedColumnMask != nullptr)");
            AppendAt(sb, indent, "{");
            foreach (int index in writableRequiredIndices.OrderBy(i => i))
            {
                AppendAt(sb, indent + 1, $"const int __changedCol{index} = __chunkData->requiredColumnIndices[{index}];");
                AppendAt(sb, indent + 1, $"if (__changedCol{index} >= 0) entjoy_atomic::or_value(&__chunkData->changedColumnMask[__changedCol{index} >> 6], 1ull << (__changedCol{index} & 63));");
            }
            AppendAt(sb, indent, "}");
        }

        private static void AppendChunkAdapters(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool usesSendEvent)
        {
            bool isEntity = IsEntityJob(jobStruct);
            var adapterSlots = BuildFieldLayout(jobStruct);
            string ctxType = "__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name);
            if (adapterSlots.Count != 0)
                AppendContextStruct(ctxType, adapterSlots, sb, atFileScope: true);

            string adapterName = GetAdapterFunctionName(jobStruct);
            string rangeName = GetRangeAdapterFunctionName(jobStruct);
            string kernelName = GetMatchedChunkFunctionName(jobStruct);
            var writableColumns = new HashSet<int>();
            var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation, writableColumns);

            string fieldArgs = BuildFieldArguments(adapterSlots);
            string kernelArguments = BuildChunkCallArguments(isEntity ? "&__chunkDataLite" : "__chunkData", fieldArgs, isEntity, !isEntity && usesSendEvent);

            void AppendContext(bool mutableLengths = false)
            {
                AppendChunkContextPrologue(sb);
                if (!isEntity)
                    AppendAt(sb, 1, "const int* __requiredComponentTypeIds = (const int*)__header->requiredComponentTypeIds;");
                if (adapterSlots.Count != 0)
                    AppendAdapterFieldAddresses(sb, adapterSlots, ctxType, "__jobContext", mutableLengths);
            }

            void AppendExecute(int indent)
            {
                AppendColumnChangeMarks(sb, writableColumns, indent);
                if (isEntity)
                    AppendAt(sb, indent, "ChunkData __chunkDataLite = __EntJoyMakeChunkLite(*__chunkData);");
                AppendAt(sb, indent, $"{kernelName}(__queryMask, {kernelArguments});");
            }

            string rangeDeclaration = $"GENERATED_API void CALLINGCONVENTION {rangeName}(void* context, const ChunkJobData* __chunks, int __startIndex, int __count)";
            if (isEntity) sb.AppendLine(rangeDeclaration + ";");
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {adapterName}(void* context, const ChunkJobData* __chunkData)");
            sb.AppendLine("{");
            if (isEntity)
                AppendAt(sb, 1, $"{rangeName}(context, __chunkData, 0, 1);");
            else
            {
                AppendChunkMatchGuard(sb, 1, "return");
                AppendContext(mutableLengths: true);
                AppendExecute(1);
            }
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine();

            sb.AppendLine(rangeDeclaration);
            sb.AppendLine("{");
            AppendContext();
            AppendAt(sb, 1, "const int __endIndex = __startIndex + __count;");
            AppendAt(sb, 1, "for (int __chunkIndex = __startIndex; __chunkIndex < __endIndex; ++__chunkIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "auto* __chunkData = &__chunks[__chunkIndex];");
            AppendChunkMatchGuard(sb, 2, "continue");
            AppendExecute(2);
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
            if (isEntity || CollectSharedComponentTypes(jobStruct, compilation).Count != 0) return;

            // Compact batches use the same execution and change tracking as chunk ranges.
            string batchName = GetEntityBatchAdapterFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {batchName}(void* context, const EntityBatchData* batches, int startIndex, int count)");
            sb.AppendLine("{");
            AppendAt(sb, 1, "const int endIndex = startIndex + count;");
            AppendAt(sb, 1, "for (int index = startIndex; index < endIndex; ++index)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "const auto& batch = batches[index];");
            AppendAt(sb, 2, "ChunkJobData chunk{};");
            AppendAt(sb, 2, "chunk.entityCount = batch.entityCount;");
            AppendAt(sb, 2, "chunk.requiredComponentArrays = batch.componentArrays;");
            AppendAt(sb, 2, $"chunk.requiredComponentCount = {requiredTypes.Count};");
            AppendAt(sb, 2, "chunk.requiredEnableBitMaps = batch.enableBitMaps;");
            if (writableColumns.Count != 0)
            {
                AppendAt(sb, 2, "chunk.requiredColumnIndices = batch.requiredColumnIndices;");
                AppendAt(sb, 2, "chunk.changedColumnMask = batch.changedColumnMask;");
            }
            AppendAt(sb, 2, "chunk.filter = batch.filter;");
            AppendAt(sb, 2, $"{rangeName}(context, &chunk, 0, 1);");
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }
}
