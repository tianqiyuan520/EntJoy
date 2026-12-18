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
        internal static void AppendChunkContextPrologue(StringBuilder sb, bool includeHeader = true)
        {
            if (includeHeader)
                AppendAt(sb, 1, "auto* __header = (__EntJoyChunkContextHeader*)context;");
            AppendAt(sb, 1, "char* __jobContext = __EntJoyJobContext(context);");
        }
        // 作业以可写方式访问的列在进入块体时置位，粒度为整块。
        internal static void AppendColumnChangeMarks(StringBuilder sb, HashSet<int> writableRequiredIndices, int indent,
            string chunkVariable = "__chunkData")
        {
            if (writableRequiredIndices.Count == 0) return;
            AppendAt(sb, indent, $"if ({chunkVariable}->changedColumnMask != nullptr)");
            AppendAt(sb, indent, "{");
            foreach (int index in writableRequiredIndices.OrderBy(i => i))
            {
                AppendAt(sb, indent + 1, $"const int __changedCol{index} = {chunkVariable}->requiredColumnIndices[{index}];");
                AppendAt(sb, indent + 1, $"if (__changedCol{index} >= 0) entjoy_atomic::or_value(&{chunkVariable}->changedColumnMask[__changedCol{index} >> 6], 1ull << (__changedCol{index} & 63));");
            }
            AppendAt(sb, indent, "}");
        }

        private static void AppendChunkAdapters(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool usesSendEvent,
            bool useFastMath, NativeTranspiler.AutoSIMD autoSimd, NativeTranspiler.SimdMathPrecision simdMathPrecision)
        {
            bool isEntity = IsEntityJob(jobStruct);
            var adapterSlots = BuildFieldLayout(jobStruct);
            string ctxType = "__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name);

            string rangeName = GetCppJobFunctionName(jobStruct);
            var writableColumns = new HashSet<int>();
            CollectChunkNativeArrayTypes(jobStruct, compilation, writableColumns);

            var bodyBuilder = new StringBuilder();
            if (isEntity)
                AppendEntityChunkBody(jobStruct, compilation, bodyBuilder, useFastMath);
            else if (autoSimd == NativeTranspiler.AutoSIMD.Enabled)
                AppendChunkBodySIMD(jobStruct, compilation, bodyBuilder, useFastMath, simdMathPrecision);
            else
                AppendChunkBodyStandard(jobStruct, compilation, bodyBuilder, useFastMath);
            string bodyCode = bodyBuilder.ToString();

            void AppendContext()
            {
                AppendChunkContextPrologue(sb, includeHeader: !isEntity || usesSendEvent);
                if (!isEntity)
                    AppendAt(sb, 1, "const int* __requiredComponentTypeIds = (const int*)__header->requiredComponentTypeIds;");
                if (adapterSlots.Count != 0)
                {
                    AppendContextStruct(ctxType, adapterSlots, sb);
                    AppendAdapterFieldAddresses(sb, adapterSlots, ctxType, "__jobContext", mutableLengths: false);
                }
            }

            void AppendChunkBody(int indent)
            {
                AppendColumnChangeMarks(sb, writableColumns, indent, "__chunkJobData");
                if (isEntity)
                {
                    AppendAt(sb, indent, "ChunkData __chunkDataLite = __EntJoyMakeChunkLite(*__chunkJobData);");
                    AppendAt(sb, indent, "const ChunkData* __chunkData = &__chunkDataLite;");
                }
                else
                {
                    AppendAt(sb, indent, "const ChunkJobData* __chunkData = __chunkJobData;");
                }
                bool hasReturn = bodyCode.Contains("return;");
                // 内联后 return 只结束当前 chunk，不退出整个范围入口。
                string chunkBody = hasReturn ? bodyCode.Replace("return;", "goto __entjoy_chunk_done;") : bodyCode;
                sb.Append(CodeIndent.Shift(chunkBody, indent - 1));
                if (hasReturn) AppendAt(sb, indent, "__entjoy_chunk_done: ;");
            }

            string rangeDeclaration = $"GENERATED_API void CALLINGCONVENTION {rangeName}(void* context, const ChunkJobData* __chunks, int __startIndex, int __count)";
            sb.AppendLine(rangeDeclaration);
            sb.AppendLine("{");
            AppendContext();
            AppendAt(sb, 1, "const int __endIndex = __startIndex + __count;");
            AppendAt(sb, 1, "for (int __chunkIndex = __startIndex; __chunkIndex < __endIndex; ++__chunkIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "auto* __chunkJobData = &__chunks[__chunkIndex];");
            AppendChunkMatchGuard(sb, 2, "continue", "__chunkJobData");
            AppendChunkBody(2);
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }
}
