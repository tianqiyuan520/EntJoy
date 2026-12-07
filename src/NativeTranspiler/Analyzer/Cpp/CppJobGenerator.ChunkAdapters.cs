using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {


        // 批适配器里的置位：块体可能包在 lambda 里，置位因此放在 lambda 之后、同一批次内。
        private static void AppendBatchColumnChangeMarks(StringBuilder sb, HashSet<int> writableRequiredIndices)
        {
            foreach (int index in writableRequiredIndices.OrderBy(i => i))
            {
                AppendAt(sb, 2, "if (__batchData->changedColumnMask != nullptr)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, $"const int __changedCol{index} = __batchData->requiredColumnIndices[{index}];");
                AppendAt(sb, 3, $"if (__changedCol{index} >= 0) __batchData->changedColumnMask[__changedCol{index} >> 6] |= 1ull << (__changedCol{index} & 63);");
                AppendAt(sb, 2, "}");
            }
        }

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

        /// <summary>适配器入口指针的导出函数：按名字取址，运行期据此直连原生实现。</summary>
        /// <summary>
        /// chunk 上下文的头部解算：跳过 header、全启用类型表、必需类型表，得到 job 字段起点。
        /// 布局由 __EntJoyChunkContextHeader 决定，C++ 与 ISPC 两个后端必须用同一段解码。
        /// </summary>
        internal static void AppendChunkContextPrologue(StringBuilder sb)
        {
            AppendAt(sb, 1, "auto* __header = (__EntJoyChunkContextHeader*)context;");
            AppendAt(sb, 1, "int __headerSize = (int)sizeof(__EntJoyChunkContextHeader);");
            AppendAt(sb, 1, "int __typesDataSize = __header->allEnabledCount * (int)sizeof(int);");
            AppendAt(sb, 1, "int __requiredTypesDataSize = __header->requiredComponentTypeIdCount * (int)sizeof(int);");
            AppendAt(sb, 1, "char* __jobContext = (char*)context + ((__headerSize + __typesDataSize + __requiredTypesDataSize + 7) & ~7);");
        }
        private static void AppendAdapterPtrExport(StringBuilder sb, string adapterFuncName)
        {
            sb.AppendLine($"GENERATED_API void* CALLINGCONVENTION Get_{adapterFuncName}Ptr()");
            sb.AppendLine("{");
            AppendAt(sb, 1, $"return (void*){adapterFuncName};");
            sb.AppendLine("}");
        }

        // 块数组被赋值或自增才算写；只读访问不置位。
        private static HashSet<int> CollectChunkArrayWrites(SyntaxNode body,
            IEnumerable<(string name, string elemType, int compIdx)> chunkArrays)
        {
            var writable = new HashSet<int>();
            var byName = new Dictionary<string, int>();
            foreach (var (name, _, compIdx) in chunkArrays) byName[name] = compIdx;
            foreach (var node in body.DescendantNodes())
            {
                string target = null;
                if (node is AssignmentExpressionSyntax assignment)
                {
                    target = assignment.Left switch
                    {
                        ElementAccessExpressionSyntax element when element.Expression is IdentifierNameSyntax id => id.Identifier.Text,
                        MemberAccessExpressionSyntax member when member.Expression is ElementAccessExpressionSyntax element2
                            && element2.Expression is IdentifierNameSyntax id2 => id2.Identifier.Text,
                        _ => null,
                    };
                }
                else if (node is PrefixUnaryExpressionSyntax prefix
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                    && prefix.Operand is ElementAccessExpressionSyntax element3
                    && element3.Expression is IdentifierNameSyntax id3)
                {
                    target = id3.Identifier.Text;
                }
                if (target != null && byName.TryGetValue(target, out int compIdx)) writable.Add(compIdx);
            }
            return writable;
        }

        // 原生作业写入的列在进入块体时置位：块级语义，一次 OR 覆盖整块。
        private static void AppendColumnChangeMarks(StringBuilder sb, IEnumerable<int> writableRequiredIndices)
        {
            foreach (int index in writableRequiredIndices.OrderBy(i => i))
            {
                AppendAt(sb, 1, "if (__chunkData->changedColumnMask != nullptr)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"const int __changedCol{index} = __chunkData->requiredColumnIndices[{index}];");
                AppendAt(sb, 2, $"if (__changedCol{index} >= 0) __chunkData->changedColumnMask[__changedCol{index} >> 6] |= 1ull << (__changedCol{index} & 63);");
                AppendAt(sb, 1, "}");
            }
        }

        private static void AppendChunkAdapters(INamedTypeSymbol jobStruct, Compilation compilation,
            StringBuilder sb, List<string> discoveredEventTypes, List<Diagnostic> diagnostics)
        {
            var adapterFuncName = GetAdapterFunctionName(jobStruct);
            var attrSymbol = AttributeHelper.GetAttributeSymbol(compilation);
            var autoSIMD = attrSymbol != null ? AttributeHelper.GetAutoSIMD(jobStruct, attrSymbol) : NativeTranspiler.AutoSIMD.Disabled;
            bool isIspcJob = AttributeHelper.IsIspcBackend(jobStruct, attrSymbol);

            bool isEntityJob = IsEntityJob(jobStruct);
            bool useFastMath = AttributeHelper.HasFastCppMathLib(jobStruct, attrSymbol);
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            var scalarModel = !isEntityJob && !isIspcJob && autoSIMD == NativeTranspiler.AutoSIMD.Disabled && methodSyntax?.Body != null
                ? compilation.GetSemanticModel(methodSyntax.SyntaxTree) : null;
            var adapterMask = scalarModel != null ? FindZeroMaskField(jobStruct, scalarModel, methodSyntax!) : null;
            var adapterLoopUse = GetFieldLoopUse(jobStruct, TryGetSemanticModel(jobStruct, compilation));
            int contextSnapshotSize = scalarModel != null ? GetReadOnlyContextSize(jobStruct, scalarModel, methodSyntax!) : 0;

            // IJobEntity 和 IJobChunk 统一走 ChunkAdapter 路径
            {
            AppendMaskAdapterHeader(sb, adapterFuncName, "void* context, const ChunkJobData* __chunkData", adapterMask);
            sb.AppendLine("{");
            if (!isEntityJob || isIspcJob)
            {
                AppendAt(sb, 1, "EntityMatchMask __queryMask(__chunkData->filter, __chunkData->entityCount);");
                AppendAt(sb, 1, "if (!__queryMask.HasMatches()) return;");
            }
            AppendChunkContextPrologue(sb);
            AppendReadOnlyContextSnapshot(sb, contextSnapshotSize);
            AppendAt(sb, 1, "const int* __requiredComponentTypeIds = (const int*)__header->requiredComponentTypeIds;");

            // IJobEntity：轻量 ChunkData 路径（将 ChunkJobData 转换为 ChunkData，跳过冗余字段）
            if (isEntityJob)
            {
                AppendAt(sb, 1, "// 轻量 ChunkData：只保留 Execute 实际需要的字段");
                AppendAt(sb, 1, "ChunkData __chunkDataLite{};");
                AppendAt(sb, 1, "__chunkDataLite.filter = __chunkData->filter;");
                AppendAt(sb, 1, "__chunkDataLite.componentArrays = __chunkData->requiredComponentArrays;");
                AppendAt(sb, 1, "__chunkDataLite.entityCount = __chunkData->entityCount;");
                AppendAt(sb, 1, "__chunkDataLite.requiredComponentCount = __chunkData->requiredComponentCount;");
                AppendAt(sb, 1, "__chunkDataLite.enableBitMaps = __chunkData->requiredEnableBitMaps != nullptr ? __chunkData->requiredEnableBitMaps : __chunkData->enableBitMaps;   // 逐组件 enable 位图（优先与 componentArrays 同序的 required 版）");
                AppendAt(sb, 1, "__chunkDataLite.enableBitmapCount = __chunkData->requiredEnableBitMaps != nullptr ? __chunkData->requiredComponentCount : __chunkData->componentCount;");
                AppendAt(sb, 1, "// 位图下标与 componentArrays 同序（required 序）；读写原语见 src/NativeDll/NativeEnableMask.h");
                // 仅当 Execute 声明 Entity 参数时才传实体数组（没有就不传，避免无谓拷贝/解引用）
                if (executeMethod.Parameters.Any(p => NativeTranspiler.IsEntityType(p.Type)))
                    AppendAt(sb, 1, "__chunkDataLite.entityArray = __chunkData->entityArray;");

                // IJobEntity 的组件参数按声明序即 required 序；ref/out 才写回，in 只读。
                var entityWritableIndices = new List<int>();
                int componentOrdinal = 0;
                foreach (var parameter in executeMethod.Parameters)
                {
                    if (NativeTranspiler.IsEntityType(parameter.Type)) continue;
                    if (parameter.RefKind == RefKind.Ref || parameter.RefKind == RefKind.Out)
                        entityWritableIndices.Add(componentOrdinal);
                    componentOrdinal++;
                }
                AppendColumnChangeMarks(sb, entityWritableIndices);
            }

            AppendChunkAdapterFields(sb, jobStruct, adapterMask, adapterLoopUse, mutableLengths: true);

                // IJobEntity 或 Auto-SIMD: 调用独立函数而非内联
                // IJobEntity 使用轻量 ChunkData 路径（&__chunkDataLite）
                if (isEntityJob || autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                {
                    string funcName = GetCppJobFunctionName(jobStruct);
                    bool usesSendEvent = JobUsesSendEvent(jobStruct, compilation);
                    string callArgs = isEntityJob
                        ? BuildLiteChunkExecuteCallArgs(jobStruct, includeHeader: usesSendEvent)
                        : BuildChunkExecuteCallArgs(jobStruct, includeHeader: usesSendEvent);
                    AppendAt(sb, 1, $"{funcName}({callArgs});");
                }
                else
                {
                    // 内联 Execute 函数体（如同 IJobEntity 的做法）
                    if (methodSyntax?.Body != null)
                    {
                        var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                        var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation);
                        var sharedTypes = CollectSharedComponentTypes(jobStruct, compilation);
                        var translator = new CppChunkStatementTranslator(semanticModel, jobStruct, requiredTypes, sharedTypes, useFastMath);
                        var bodyCode = translator.Translate(methodSyntax.Body);

                        // 置位先于块体：块体里的 return 会跳过末尾语句。
                        AppendColumnChangeMarks(sb, translator.WritableRequiredIndices);

                        foreach (var line in bodyCode.Split(new[] { "\r\n", "\n" }, System.StringSplitOptions.None))
                        {
                            if (line.Length == 0) continue;
                            sb.Append("    ").AppendLine(line);
                        }

                        AppendSendEventDeclarations(sb, translator, discoveredEventTypes, diagnostics);
                    }
                }

            sb.AppendLine("}");
            sb.AppendLine();

            AppendMaskAdapterDispatch(sb, jobStruct, adapterMask, adapterFuncName,
                "void* context, const ChunkJobData* __chunkData", "context, __chunkData");
            AppendAdapterPtrExport(sb, adapterFuncName);
            sb.AppendLine();

            var rangeAdapterFuncName = GetRangeAdapterFunctionName(jobStruct);
            AppendMaskAdapterHeader(sb, rangeAdapterFuncName, "void* context, const ChunkJobData* __chunks, int __startIndex, int __count", adapterMask);
            sb.AppendLine("{");
            // 内联 Adapter：将 header + job 字段提至循环外
            AppendChunkContextPrologue(sb);
            AppendReadOnlyContextSnapshot(sb, contextSnapshotSize);
            AppendAt(sb, 1, "const int* __requiredComponentTypeIds = (const int*)__header->requiredComponentTypeIds;");
            AppendChunkAdapterFields(sb, jobStruct, adapterMask, adapterLoopUse);
            AppendAt(sb, 1, "const int __endIndex = __startIndex + __count;");
            AppendAt(sb, 1, "for (int __chunkIndex = __startIndex; __chunkIndex < __endIndex; ++__chunkIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "auto* __chunkData = &__chunks[__chunkIndex];");
            if (!isEntityJob || isIspcJob)
            {
                AppendAt(sb, 2, "EntityMatchMask __queryMask(__chunkData->filter, __chunkData->entityCount);");
                AppendAt(sb, 2, "if (!__queryMask.HasMatches()) continue;");
            }
            // inline the adapter body into range loop
            if (isEntityJob)
            {
                // IJobEntity：走轻量 ChunkData 路径（转换 ChunkJobData → ChunkData）
                AppendAt(sb, 2, "ChunkData __chunkDataLite{};");
                AppendAt(sb, 2, "__chunkDataLite.filter = __chunkData->filter;");
                AppendAt(sb, 2, "__chunkDataLite.componentArrays = __chunkData->requiredComponentArrays;");
                AppendAt(sb, 2, "__chunkDataLite.entityCount = __chunkData->entityCount;");
                AppendAt(sb, 2, "__chunkDataLite.requiredComponentCount = __chunkData->requiredComponentCount;");
                AppendAt(sb, 2, "__chunkDataLite.enableBitMaps = __chunkData->requiredEnableBitMaps != nullptr ? __chunkData->requiredEnableBitMaps : __chunkData->enableBitMaps;   // 逐组件 enable 位图");
                AppendAt(sb, 2, "__chunkDataLite.enableBitmapCount = __chunkData->requiredEnableBitMaps != nullptr ? __chunkData->requiredComponentCount : __chunkData->componentCount;");
                // 仅当 Execute 声明 Entity 参数时才传实体数组
                if (executeMethod.Parameters.Any(p => NativeTranspiler.IsEntityType(p.Type)))
                    AppendAt(sb, 2, "__chunkDataLite.entityArray = __chunkData->entityArray;");
                string funcName = GetCppJobFunctionName(jobStruct);
                string fieldArgs = BuildChunkExecuteFieldArgs(jobStruct);
                string rangeCallArgs = string.IsNullOrEmpty(fieldArgs)
                    ? $"&__chunkDataLite"
                    : $"&__chunkDataLite, {fieldArgs}";
                AppendAt(sb, 2, $"{funcName}({rangeCallArgs});");
            }
            else
            {
                // IJobChunk: Range adapter inline Execute body
                if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                {
                    string funcName = GetCppJobFunctionName(jobStruct);
                    string fieldArgs = BuildChunkExecuteFieldArgs(jobStruct);
                    // usesSendEvent：Execute 签名多一个 __header 参数（SendEvent 需要）
                    bool rangeUsesSendEvent = JobUsesSendEvent(jobStruct, compilation);
                    string headerArg = rangeUsesSendEvent ? ", __header" : "";
                    string rangeCallArgs = string.IsNullOrEmpty(fieldArgs)
                        ? $"&__chunks[__chunkIndex], __requiredComponentTypeIds{headerArg}"
                        : $"&__chunks[__chunkIndex], __requiredComponentTypeIds, {fieldArgs}{headerArg}";
                    AppendAt(sb, 2, $"{funcName}({rangeCallArgs});");
                }
                else
                {
                    if (methodSyntax?.Body != null)
                    {
                        var sm = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                        var tr = CreateChunkTranslator(sm, jobStruct, compilation, useFastMath);
                        foreach (var l in tr.Translate(methodSyntax.Body).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                            if (l.Length > 0) sb.Append("        ").AppendLine(l);
                    }
                }
            }
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
            AppendMaskAdapterDispatch(sb, jobStruct, adapterMask, rangeAdapterFuncName,
                "void* context, const ChunkJobData* __chunks, int __startIndex, int __count", "context, __chunks, __startIndex, __count");
            sb.AppendLine($"GENERATED_API void* CALLINGCONVENTION Get_{rangeAdapterFuncName}Ptr()");
            sb.AppendLine("{");
            AppendAt(sb, 1, $"return (void*){rangeAdapterFuncName};");
            sb.AppendLine("}");

            // Unity 风格 EntityBatch 适配器（IJobChunk 专用，IJobEntity 已走 ChunkRangeRaw）
            // EntityBatchAdapter 无法支持 shared components（shared 值是 per-chunk 的，
            // ISPC jobs: ISPC wrapper (IspcGenerator) 已生成 EntityBatch 函数，跳过 C++ 适配器。
            var sharedTypesForBatch = CollectSharedComponentTypes(jobStruct, compilation);
            if (!isEntityJob && sharedTypesForBatch.Count == 0 && !isIspcJob)
            {
            // 紧凑批次保存组件数组与查询过滤数据，按物理 Chunk 派发。
            var entityBatchAdapterFuncName = GetEntityBatchAdapterFunctionName(jobStruct);
            var batchWritableIndices = new HashSet<int>();
            AppendMaskAdapterHeader(sb, entityBatchAdapterFuncName,
                "void* context, const EntityBatchData* __batches, int __startIndex, int __count", adapterMask);
            var entityBatchHeader = $@"
{{
auto* __header = (__EntJoyChunkContextHeader*)context;
int __headerSize = (int)sizeof(__EntJoyChunkContextHeader);
int __typesDataSize = __header->allEnabledCount * (int)sizeof(int);
int __requiredTypesDataSize = __header->requiredComponentTypeIdCount * (int)sizeof(int);
char* __jobContext = (char*)context + ((__headerSize + __typesDataSize + __requiredTypesDataSize + 7) & ~7);";
            sb.Append(entityBatchHeader);
            sb.AppendLine();
            AppendReadOnlyContextSnapshot(sb, contextSnapshotSize);
            AppendChunkAdapterFields(sb, jobStruct, adapterMask, adapterLoopUse);
            AppendAt(sb, 1, "const int __endIndex = __startIndex + __count;");
            AppendAt(sb, 1, "for (int __batchIndex = __startIndex; __batchIndex < __endIndex; ++__batchIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "const EntityBatchData* __batchData = &__batches[__batchIndex];");
            AppendAt(sb, 2, "EntityMatchMask __queryMask(__batchData->filter, __batchData->entityCount);");
            AppendAt(sb, 2, "if (!__queryMask.HasMatches()) continue;");
            bool returnsFromChunk = methodSyntax?.Body?.DescendantNodes().OfType<ReturnStatementSyntax>().Any() == true;
            if (returnsFromChunk) sb.AppendLine("        [&]() {");

            if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled && methodSyntax?.Body != null)
            {
                // AutoSIMD: SimdControlFlowGenerator 真 SIMD
                // 与 GenerateChunkFunctionSIMD 相同的预处理（PreprocessIJobChunkAST 内含
                // SIMD 生成写入临时 simdSb，成功后才 append 到 sb —— 失败时无半截代码残留。
                var sm = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var simdSb = new StringBuilder();
                var (chunkArrays, entityLoopIv, modifiedBody) =
                    PreprocessIJobChunkAST(methodSyntax, sm, jobStruct, compilation);
                    foreach (int written in CollectChunkArrayWrites(methodSyntax.Body, chunkArrays))
                        batchWritableIndices.Add(written);
                if (!JobUsesSendEvent(jobStruct, compilation) && !string.IsNullOrEmpty(entityLoopIv) && chunkArrays.Count > 0)
                {

                    // 组件数组指针声明（batch 级）
                    foreach (var (name, elemType, compIdx) in chunkArrays)
                    {
                        AppendAt(simdSb, 2, $"auto* {name}_ptr = reinterpret_cast<{elemType}*>(__batchData->componentArrays[{compIdx}]);");
                        AppendAt(simdSb, 2, $"int {name}_length = __batchData->entityCount;");
                    }
                    AppendAt(simdSb, 2, "int __entity_count = __batchData->entityCount;");

                    // 逐槽摊平：连续列上按标量槽整宽读写，取代结构体步长的 gather/scatter。
                    if (TryBuildFlattenedSlotBody(methodSyntax, entityLoopIv, chunkArrays, useFastMath, jobStruct,
                            compilation, sm, out var flatStatements, out var flatAssertions, out int flatSlots))
                    {
                        foreach (var assertion in flatAssertions) simdSb.AppendLine("        " + assertion);
                        AppendAt(simdSb, 2, $"int __flat_end = __entity_count * {flatSlots};");
                        AppendAt(simdSb, 2, "for (int __flat = 0; __flat < __flat_end; ++__flat)");
                        AppendAt(simdSb, 2, "{");
                        foreach (var statement in flatStatements) simdSb.AppendLine("            " + statement);
                        AppendAt(simdSb, 2, "}");
                    }
                    else
                    {

                    // 假方法（加 entityIdx 参数）供 SimdVariableAnalyzer
                    var newParams = methodSyntax.ParameterList.AddParameters(
                        SyntaxFactory.Parameter(SyntaxFactory.Identifier(entityLoopIv))
                            .WithType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword))));
                    var fakeMethod = methodSyntax.WithParameterList(newParams).WithBody(modifiedBody);

                    var varAnalyzer = new SimdVariableAnalyzer(sm, jobStruct, entityLoopIv);
                    var variables = varAnalyzer.Analyze(fakeMethod);
                    var nativeArrayParams = BuildChunkArrayNativeArrayParams(chunkArrays);
                    var simdMathPrecision = attrSymbol != null ? AttributeHelper.GetMathPrecision(jobStruct, attrSymbol) : NativeTranspiler.SimdMathPrecision.Fastest;

                    // SIMD batch loop
                    AppendAt(simdSb, 2, "int __simd_end = (__entity_count / NSIMD_WIDTH) * NSIMD_WIDTH;");
                    AppendAt(simdSb, 2, "if (__simd_end > 0)");
                    AppendAt(simdSb, 2, "{");
                    AppendAt(simdSb, 3, "simd_value<int> v_base = simd_value<int>::sequence(0);");
                    AppendAt(simdSb, 3, "for (int si = 0; si < __simd_end; si += NSIMD_WIDTH)");
                    AppendAt(simdSb, 3, "{");
                    AppendAt(simdSb, 4, "simd_value<int> v_i = v_base + si;");

                    var simdGen = new SimdControlFlowGenerator(
                        sm, jobStruct, variables, varAnalyzer,
                        indexParamName: entityLoopIv,
                        simdIndexVar: "v_i",
                        // NT-01(b)：偏移必须是外层批循环的当前位置 `si`（v_i = v_base + si）。
                        // 旧值 "0" 让每个 simd 组都重写 [0,W) ⇒ 元素 ≥W 永远写不到（静默错值）。
                        batchOffsetVar: "si",
                        batchLoopVar: "",
                        nativeArrayParams: nativeArrayParams,
                        simdMathPrecision: simdMathPrecision);
                    string simdBody = simdGen.Generate(modifiedBody);
                    foreach (var line in simdBody.Split('\n'))
                        if (!string.IsNullOrWhiteSpace(line))
                            AppendAt(simdSb, 4, $"{line.TrimEnd()}");

                    AppendAt(simdSb, 4, "__simd_exit: ;");
                    AppendAt(simdSb, 3, "}");
                    AppendAt(simdSb, 2, "}");

                    // 标量余量循环（__chunkData → __batchData 替换）
                    var remTr = CreateChunkTranslator(sm, jobStruct, compilation, useFastMath);
                    string remBody = remTr.Translate(methodSyntax.Body);
                    remBody = remBody.Replace("__chunkData->requiredComponentArrays", "__batchData->componentArrays");
                    remBody = remBody.Replace("__chunkData->requiredEnableBitMaps", "__batchData->enableBitMaps");
                    remBody = remBody.Replace("__chunkData->entityCount", "__batchData->entityCount");
                    // 计数快照由批级预置提供：先删它自己的声明，再把剩余引用指向批级计数
                    remBody = Regex.Replace(remBody, @"const int __chunk_entity_count = __batchData->entityCount;\r?\n?", "");
                    remBody = remBody.Replace("__chunk_entity_count", "__batchData->entityCount");
                    // 移除 SIMD prelude 已声明的 ptr/length/entityCount
                    remBody = Regex.Replace(remBody, @"auto\* \w+_ptr = reinterpret_cast<[^>]+>\(__batchData->componentArrays\[\d+\]\);\r?\n?", "");
                    remBody = Regex.Replace(remBody, @"int \w+_length = __batchData->entityCount;\r?\n?", "");
                    remBody = Regex.Replace(remBody, @"int __entity_count = __batchData->entityCount;\r?\n?", "");
                    // 实体循环从 __simd_end 开始
                    string loopPattern = $"for (int {entityLoopIv} = 0; {entityLoopIv} <";
                    string loopReplacement = $"for (int {entityLoopIv} = __simd_end; {entityLoopIv} <";
                    remBody = remBody.Replace(loopPattern, loopReplacement);
                    foreach (var l in remBody.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                        if (!string.IsNullOrWhiteSpace(l))
                            AppendAt(simdSb, 2, $"{l.TrimEnd()}");

                    }

                    // 全部成功 → 合并到 sb
                    sb.Append(simdSb);
                }
                else
                {
                    // 不满足 SIMD 入口条件时，标量翻译完整实体循环，保持每个实体的执行次数。
                    var fbTr = CreateChunkTranslator(sm, jobStruct, compilation, useFastMath);
                    string fbBody = fbTr.Translate(methodSyntax.Body);
                    fbBody = fbBody.Replace("__chunkData->requiredComponentArrays", "__batchData->componentArrays");
                    fbBody = fbBody.Replace("__chunkData->requiredEnableBitMaps", "__batchData->enableBitMaps");
                    fbBody = fbBody.Replace("__chunkData->entityCount", "__batchData->entityCount");
                    foreach (var l in fbBody.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                        if (!string.IsNullOrWhiteSpace(l))
                            AppendAt(sb, 2, $"{l.TrimEnd()}");
                }
            }
            else if (methodSyntax?.Body != null)
            {
                // 标量路径（原有逻辑）
                var sm = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var tr = CreateChunkTranslator(sm, jobStruct, compilation, useFastMath);
                var bodyCode = tr.Translate(methodSyntax.Body);
                foreach (int written in tr.WritableRequiredIndices) batchWritableIndices.Add(written);
                bodyCode = bodyCode.Replace("__chunkData->requiredComponentArrays", "__batchData->componentArrays");
                bodyCode = bodyCode.Replace("__chunkData->requiredEnableBitMaps", "__batchData->enableBitMaps");
                bodyCode = bodyCode.Replace("__chunkData->entityCount", "__batchData->entityCount");
                foreach (var l in bodyCode.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    if (l.Length > 0) sb.Append("        ").AppendLine(l);
                }
            }
            if (returnsFromChunk) sb.AppendLine("        }();");
            AppendBatchColumnChangeMarks(sb, batchWritableIndices);
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
            AppendMaskAdapterDispatch(sb, jobStruct, adapterMask, entityBatchAdapterFuncName,
                "void* context, const EntityBatchData* __batches, int __startIndex, int __count", "context, __batches, __startIndex, __count");
            sb.AppendLine($"GENERATED_API void* CALLINGCONVENTION Get_{entityBatchAdapterFuncName}Ptr()");
            sb.AppendLine("{");
            AppendAt(sb, 1, $"return (void*){entityBatchAdapterFuncName};");
            sb.AppendLine("}");

            } // end if (!isEntityJob)

            }
        }
        /// <summary>SendEvent 的事件缓冲声明、事件类型收集与托管类型诊断。</summary>
        private static void AppendSendEventDeclarations(StringBuilder sb,
            CppChunkStatementTranslator translator, List<string> discoveredEventTypes,
            List<Diagnostic> diagnostics = null)
        {
                // SendEvent: 生成 EventBuffer 变量声明（在 __header 作用域内）
                if (translator.EventTypes.Count > 0)
                {
                    AppendAt(sb, 1, $"// Event Buffer declarations ({translator.EventTypes.Count} types)");
                    for (int ei = 0; ei < translator.EventTypes.Count; ei++)
                    {
                        string evtName = translator.EventTypes[ei].Name;
                        AppendAt(sb, 1, $"auto* __evtBuf_{evtName}_{ei} = ((__EntJoyEventBuffer**)__header->eventBufferHeaders)[{ei}];");
                    }
                }

                // 收集 SendEvent 发现的事件类型
                foreach (var evtType in translator.EventTypes)
                    discoveredEventTypes.Add(evtType.ToDisplayString());

                // 托管事件类型错误：报告编译器诊断
                if (translator.ManagedEventErrors.Count > 0)
                {
                    foreach (var (evtSym, invoc) in translator.ManagedEventErrors)
                    {
                        var diag = Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "NT015",
                                "SendEvent requires unmanaged type",
                                $"SendEvent<{evtSym.Name}>: event type must be unmanaged (blittable). " +
                                $"Managed types (string, class, Dictionary) are not supported. " +
                                $"Use a blittable signal struct.",
                                "NativeTranspiler",
                                DiagnosticSeverity.Error,
                                isEnabledByDefault: true),
                            invoc.GetLocation());
                        diagnostics?.Add(diag);
                    }
                    // 标记有错误，不生成 SendEvent 代码
                    discoveredEventTypes.Clear();
                }
        }
    }
}