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
    /// <summary>数据并行循环的展开结果：SIMD 主体与区间端点。</summary>
    internal readonly struct DataParallelBody
    {
        internal readonly string Body;
        internal readonly string StartText;
        internal readonly string BoundText;

        internal DataParallelBody(string body, string startText, string boundText)
        {
            Body = body;
            StartText = startText;
            BoundText = boundText;
        }
    }
    public static partial class CppJobGenerator
    {

        // 只有整个 Execute 体就是一个受稳定边界保护的 if，才能缩短外层循环。
        // 保留原始条件，让 C++ 编译器消除重复比较，不做生成文本替换。
        private static string GetElementLoopEnd(INamedTypeSymbol job, SemanticModel model,
            MethodDeclarationSyntax method, string indexName)
        {
            const string originalEnd = "__startIndex + __count";
            if (method.Body?.Statements.Count != 1
                || method.Body.Statements[0] is not IfStatementSyntax guard || guard.Else != null)
                return originalEnd;
            ExpressionSyntax first = guard.Condition;
            while (first is BinaryExpressionSyntax conjunction && conjunction.IsKind(SyntaxKind.LogicalAndExpression))
                first = conjunction.Left;
            if (first is not BinaryExpressionSyntax comparison || !comparison.IsKind(SyntaxKind.LessThanExpression)
                || comparison.Left is not IdentifierNameSyntax index || index.Identifier.ValueText != indexName
                || model.GetSymbolInfo(comparison.Right).Symbol is not IFieldSymbol field
                || field.IsStatic || field.IsVolatile || field.Type.SpecialType != SpecialType.System_Int32
                || !SymbolEqualityComparer.Default.Equals(field.ContainingType, job))
                return originalEnd;
            var nodes = method.Body.DescendantNodes().ToArray();
            if (HasIndirectJobFieldWrites(job, model, nodes) || GetFieldLoopUse(job, model).Written.Contains(field.Name))
                return originalEnd;
            return $"std::min({originalEnd}, {field.Name})";
        }

        /// <summary>发标量逐元素循环。体内有 `return;` 时把体包成立即调用 lambda（`return` 只退 lambda）。</summary>
        private static void EmitElementLoop(StringBuilder sb, string indexParamName, string loopEnd,
            string body, bool anyReturn)
        {
            AppendAt(sb, 1, $"for (int {indexParamName} = __startIndex; {indexParamName} < {loopEnd}; ++{indexParamName})");
            AppendAt(sb, 1, "{");
            if (anyReturn) sb.AppendLine("        [&]() {");
            sb.Append(CodeIndent.Shift(body, anyReturn ? 3 : 2));
            if (anyReturn) sb.AppendLine("        }();");
            AppendAt(sb, 1, "}");
        }

        private static void GenerateBatchFunction(INamedTypeSymbol jobStruct, SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, StringBuilder sb, NumericSettings numeric,
            bool isRangeJob, BoolVariant? constBool = null, bool hoistedContext = false, bool emitBoolImpl = false)
        {
            bool isVariant = constBool != null;
            string baseName = GetCppJobFunctionName(jobStruct, isBatch: true);
            string funcName = baseName + (isVariant ? BoolVariants.Suffix(constBool!.Values) : "");

            // bool 变体：函数体只发一份模板，各变体是实例化它的薄包装 ⇒ 机器码与逐份生成一致，
            // 命名（`..._Batch_<suffix>`）与 adapter 的运行时分发都不变。
            if (isVariant && !emitBoolImpl)
            {
                sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {funcName}({BatchJobParameters})");
                sb.AppendLine("{");
                AppendAt(sb, 1, $"__impl_{baseName}<{constBool!.TemplateArguments()}>(__job, __startIndex, __count);");
                sb.AppendLine("}");
                sb.AppendLine();
                return;
            }
            if (isVariant && emitBoolImpl)
                sb.AppendLine($"template<{constBool!.TemplateParamList()}>");
            string paramsStr = BatchJobParameters;
            var zeroMaskField = !isVariant && !isRangeJob && numeric.AutoSimd == NativeTranspiler.AutoSIMD.Disabled
                ? FindZeroMaskField(jobStruct, semanticModel, methodSyntax) : null;
            var stableArrays = isVariant ? null : FindStableArrayFields(jobStruct, semanticModel, methodSyntax);
            // 普通和 bool 特化批次共用签名与内联约定（宏定义在 NativeGeneratedSupport.h）。
            if (zeroMaskField != null)
                sb.AppendLine("template<bool __ejZeroMask>");
            string linkage = zeroMaskField == null ? "GENERATED_API" : "static";
            string bodyName = zeroMaskField == null ? funcName : funcName + "_MaskImpl";
            if (isVariant && emitBoolImpl) { bodyName = "__impl_" + baseName; linkage = "static"; }
            sb.AppendLine($"{linkage} EJ_BATCH_FORCEINLINE_PRE void CALLINGCONVENTION {bodyName}({paramsStr}) EJ_BATCH_ALWAYS_INLINE");
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, semanticModel: semanticModel, contextAbi: true,
                zeroMaskField: zeroMaskField, stableArrays: stableArrays, hoistedContext: hoistedContext);
            var indexParamName = methodSyntax.ParameterList.Parameters[0].Identifier.Text;

            // IJobParallelForBatch：Execute(startIndex, count) 就是一次区间调用 ⇒ 不生成 index 循环，
            // 两个形参分别映射到 C++ 形参 `__startIndex` / `__count`（共用 BatchJobParameters 声明）。
            if (isRangeJob)
            {
                string countParamName = methodSyntax.ParameterList.Parameters.Count > 1
                    ? methodSyntax.ParameterList.Parameters[1].Identifier.Text
                    : null;
                var rangeTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct,
                    indexParamName, "__startIndex", numeric.UseFastMath,
                    countParamName, "__count");
                sb.Append(CodeIndent.Shift(rangeTranslator.Translate(methodSyntax.Body), 1));
                sb.AppendLine("}");
                sb.AppendLine();
                return;
            }

            // 标量翻译结果也用于 SIMD 的回退及尾部。
            var scalarTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct, indexParamName, indexParamName, numeric.UseFastMath);
            var scalarBody = scalarTranslator.Translate(methodSyntax.Body);

            if (numeric.AutoSimd == NativeTranspiler.AutoSIMD.Enabled)
            {
                Dictionary<string, string>? boolFieldValues = null;
                if (isVariant)
                {
                    boolFieldValues = new Dictionary<string, string>();
                    if (emitBoolImpl) constBool!.BindTemplateNames(boolFieldValues);
                    else constBool!.BindText(boolFieldValues);
                }
                var simdGen = new OuterSimdGenerator(methodSyntax, semanticModel, indexParamName, boolFieldValues, jobStruct, numeric.SimdMathPrecision);
                var simdCode = simdGen.Generate(scalarBody);
                sb.Append(simdCode);
                sb.AppendLine("}");
                sb.AppendLine();
                return;
            }

            // Execute 中的 return 仅结束当前 index，由立即调用的 lambda 保持语义。
            bool bodyHasReturn = scalarBody.Contains("return;");
            EmitElementLoop(sb, indexParamName, GetElementLoopEnd(jobStruct, semanticModel, methodSyntax, indexParamName), scalarBody, bodyHasReturn);
            sb.AppendLine("}");
            sb.AppendLine();
            if (isVariant) sb.AppendLine();
            if (zeroMaskField != null)
            {
                int offset = 0, currentOffset = 0;
                foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                {
                    offset = CalculateFieldOffset(field, ref currentOffset);
                    if (SymbolEqualityComparer.Default.Equals(field, zeroMaskField)) break;
                }
                sb.AppendLine($"GENERATED_API EJ_BATCH_FORCEINLINE_PRE void CALLINGCONVENTION {funcName}({paramsStr}) EJ_BATCH_ALWAYS_INLINE");
                sb.AppendLine("{");
                var maskType = NativeTranspiler.MapCSharpTypeToCpp(zeroMaskField.Type);
                // 掩码字段偏移用具名常量，与输入体里的布局常量同源。
                AppendAt(sb, 1, $"constexpr int kOff_{zeroMaskField.Name} = {offset};");
                AppendAt(sb, 1, $"if (*({maskType}*)((char*)__job + kOff_{zeroMaskField.Name}) == 0)");
                AppendAt(sb, 2, $"{bodyName}<true>(__job, __startIndex, __count);");
                AppendAt(sb, 1, "else");
                AppendAt(sb, 2, $"{bodyName}<false>(__job, __startIndex, __count);");
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }

        /// <summary>
        /// 生成"整个方法体就是一个逐元素循环"的 SIMD 体：把该循环当成批循环，
        /// 用 si 作为批偏移、v_i 作为批内下标。不可向量化时返回 false，调用方退回标量。
        /// </summary>
        private static bool TryGenerateDataParallelBody(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            MethodDeclarationSyntax methodSyntax, ForStatementSyntax loop, string loopVar,
            NativeTranspiler.SimdMathPrecision simdMathPrecision,
            out DataParallelBody result)
        {
            result = default;

            var translator = new CppPointerStatementTranslator(semanticModel, jobStruct, false);
            var variableAnalyzer = new SimdVariableAnalyzer(semanticModel, jobStruct, loopVar);
            var generator = new SimdControlFlowGenerator(
                semanticModel, jobStruct, variableAnalyzer.Analyze(methodSyntax), variableAnalyzer,
                indexParamName: loopVar, simdIndexVar: "v_i",
                batchOffsetVar: "si", simdMathPrecision: simdMathPrecision, batchLoopVar: "si");

            string body = generator.Generate(loop.Statement);
            if (body == null) return false;

            // 起止表达式按参数映射翻译（值类型参数是 X_ptr，源码名在生成物里不存在）。
            if (!IntForLoop.TryAnalyze(loop, semanticModel, out var info)) return false;
            result = new DataParallelBody(body, translator.CaptureExpression(info.Start),
                translator.CaptureExpression(info.Bound));
            return true;
        }

        private static void GenerateSingleFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath,
            NativeTranspiler.AutoSIMD autoSIMD = NativeTranspiler.AutoSIMD.Disabled,
            NativeTranspiler.SimdMathPrecision simdMathPrecision = NativeTranspiler.SimdMathPrecision.Fastest)
        {
            var singleParams = BuildJobParameters(jobStruct);
            var singleFuncName = GetCppJobFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {singleFuncName}({singleParams})");
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation);
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var simpleTranslator = new CppPointerStatementTranslator(semanticModel, jobStruct, useFastMath);

                if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                {
                    // IJob/static: no OuterSimdGenerator batch wrapper, use SimdControlFlowGenerator directly
                    // Inner for-loops, if-else, gather-blend all become SIMD via mask management.
                    // Output writes with varying index → per-lane scatter; uniform index → extract lane 0.
                    //
                    // 例外：整段 Execute 体就是一个逐元素循环时，把该循环当成批循环摊到 SIMD 链路上。
                    // 单 lane 掩码机制在没有 index 参数的情况下只能逐元素跑，比逐元素标量还慢。
                    if (DataParallelLoop.TryGetSole(methodSyntax.Body, semanticModel,
                            out var dpLoop, out string dpVar, out _, out _)
                        && TryGenerateDataParallelBody(semanticModel, jobStruct, methodSyntax, dpLoop, dpVar,
                            simdMathPrecision, out DataParallelBody dp))
                    {
                        AppendAt(sb, 1, "{");
                        AppendAt(sb, 2, $"const int __dp_begin = {dp.StartText};");
                        AppendAt(sb, 2, $"const int __dp_end = {dp.BoundText};");
                        AppendAt(sb, 2, "int __simd_end = __dp_begin + ((__dp_end - __dp_begin) / g_simdWidthInt) * g_simdWidthInt;");
                        AppendAt(sb, 2, "if (__simd_end > __dp_begin)");
                        AppendAt(sb, 2, "{");
                        AppendAt(sb, 3, "simd_value<int> v_base = simd_value<int>::sequence(0, g_simdWidthInt);");
                        AppendAt(sb, 3, "for (int si = __dp_begin; si < __simd_end; si += g_simdWidthInt)");
                        AppendAt(sb, 3, "{");
                        AppendAt(sb, 4, "simd_value<int> v_i = v_base + si;");
                        sb.Append(CodeIndent.Shift(dp.Body, 4));
                        AppendAt(sb, 3, "}");
                        AppendAt(sb, 2, "}");
                        AppendAt(sb, 2, $"for (int {dpVar} = __simd_end; {dpVar} < __dp_end; ++{dpVar})");
                        AppendAt(sb, 2, "{");
                        sb.Append(CodeIndent.Shift(simpleTranslator.CaptureStatement(dpLoop.Statement), 3));
                        AppendAt(sb, 2, "}");
                        AppendAt(sb, 1, "}");
                        sb.AppendLine("}");
                        sb.AppendLine();
                        return;
                    }

                    var varAnalyzer = new SimdVariableAnalyzer(semanticModel, jobStruct, "");
                    var variables = varAnalyzer.Analyze(methodSyntax);
                    var simdGen = new SimdControlFlowGenerator(
                        semanticModel, jobStruct, variables, varAnalyzer,
                        indexParamName: "", simdIndexVar: "v_i",
                        // 单 IJob：没有生成器可知的批循环 ⇒ 偏移未知。先前传字面量 "0" 等于断言
                        // "v_i 相对基址从 0 开始"，而用户循环起点未知 ⇒ 现用哨兵值让
                        // EmitElementStore 退回逐 lane scatter（NT-01(b) 同类陷阱封死）。
                        batchOffsetVar: SimdControlFlowGenerator.UnknownBatchOffset,
                        simdMathPrecision: simdMathPrecision);
                    var simdBody = simdGen.Generate(methodSyntax.Body);
                    sb.Append(simdBody);
                }
                else
                {
                    var translator = new CppPointerStatementTranslator(semanticModel, jobStruct, useFastMath);
                    var bodyCode = translator.Translate(methodSyntax.Body);
                    sb.Append(CodeIndent.Shift(bodyCode, 1));
                }
            }
            else
            {
                AppendAt(sb, 1, "// (empty Execute body)");
            }
            sb.AppendLine("}");
        }

        /// <summary>
        /// chunk 入口函数的公共前导：签名、局部变量声明、查询掩码与空块早退。
        /// 标量/SIMD/实体/实体 SIMD 四个入口必须逐字一致——以前是四处复制的同一段文本。
        /// </summary>
        private static void AppendChunkEntryPrologue(INamedTypeSymbol jobStruct, Compilation compilation,
            StringBuilder sb, string chunkParams)
        {
            var singleFuncName = GetCppJobFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {singleFuncName}({chunkParams})");
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation);
            AppendAt(sb, 1, "EntityMatchMask __queryMask(__chunkData->filter, __chunkData->entityCount);");
            AppendAt(sb, 1, "if (!__queryMask.HasMatches()) return;");
        }
        private static void GenerateChunkFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            bool usesSendEvent = JobUsesSendEvent(jobStruct, compilation);
            var chunkParams = BuildChunkJobParameters(jobStruct, includeHeader: usesSendEvent);
            AppendChunkEntryPrologue(jobStruct, compilation, sb, chunkParams);
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var translator = CreateChunkTranslator(semanticModel, jobStruct, compilation, useFastMath);
                var bodyCode = translator.Translate(methodSyntax.Body);
                sb.Append(CodeIndent.Shift(bodyCode, 1));
            }
            else
            {
                AppendAt(sb, 1, "// (empty IJobChunk Execute body)");
            }
            sb.AppendLine("}");
        }


        private static void GenerateEntityFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            var chunkParams = BuildChunkJobParameters(jobStruct, includeTypeIds: false);
            AppendChunkEntryPrologue(jobStruct, compilation, sb, chunkParams);

            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            for (int i = 0; i < executeMethod.Parameters.Length; i++)
            {
                var param = executeMethod.Parameters[i];
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);
                if (NativeTranspileValidator.IsRelationComponentType(param.Type)) cppType = "const " + cppType;
                AppendAt(sb, 1, $"auto* __entity_param_{i}_ptr = reinterpret_cast<{cppType}*>(__chunkData->componentArrays[{i}]);");
            }

            // Pre-translate scalar body
            string scalarBody = "";
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var translator = new CppEntityStatementTranslator(semanticModel, jobStruct, useFastMath);
                scalarBody = translator.Translate(methodSyntax.Body);
            }

            // NT-02/NT-07：index 层级的 `return;` 配合外层 do-while 降级为 `break;`（结束本次实体）；
            // 嵌在循环里的 `return;` 不能降级为 break（只跳内层循环），改写为唯一标记 ⇒ 构建期失败。
            bool hasReturn = scalarBody.Contains("return;");
            if (hasReturn)
                scalarBody = ReturnStatementRewriter.Rewrite(scalarBody, methodSyntax?.Body, "break;");

            // Generate per-lane SIMD wrapper + remainder loop
            AppendAt(sb, 1, "int __entity_count = __chunkData->entityCount;");
            AppendAt(sb, 1, "int __simd_end = (__entity_count / NSIMD_WIDTH) * NSIMD_WIDTH;");
            AppendAt(sb, 1, "if (__simd_end > 0)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "for (int si = 0; si < __simd_end; si += NSIMD_WIDTH)");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, "for (int lane = 0; lane < NSIMD_WIDTH; lane++)");
            AppendAt(sb, 3, "{");
            AppendAt(sb, 4, "int __entity_index = si + lane;");
            foreach (var param in executeMethod.Parameters.Select((p, i) => (p, i)))
            {
                AppendEntityParameterLocal(sb, param.p, param.i, "                ");
            }
            if (hasReturn)
            {
                AppendAt(sb, 4, "do {");
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, System.StringSplitOptions.None))
                {
                    if (line.Length == 0) continue;
                    sb.Append("                    ").AppendLine(line);
                }
                AppendAt(sb, 4, "} while(false);");
            }
            else
            {
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, System.StringSplitOptions.None))
                {
                    if (line.Length == 0) continue;
                    sb.Append("                ").AppendLine(line);
                }
            }
            AppendAt(sb, 3, "}");
            AppendAt(sb, 2, "}");
            AppendAt(sb, 1, "}");

            // Remainder scalar loop
            AppendAt(sb, 1, "for (int __entity_index = __simd_end; __entity_index < __entity_count; ++__entity_index)");
            AppendAt(sb, 1, "{");
            foreach (var param in executeMethod.Parameters.Select((p, i) => (p, i)))
            {
                AppendEntityParameterLocal(sb, param.p, param.i, "        ");
            }
            if (hasReturn)
            {
                AppendAt(sb, 2, "do {");
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, System.StringSplitOptions.None))
                {
                    if (line.Length == 0) continue;
                    sb.Append("            ").AppendLine(line);
                }
                AppendAt(sb, 2, "} while(false);");
            }
            else
            {
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, System.StringSplitOptions.None))
                {
                    if (line.Length == 0) continue;
                    sb.Append("        ").AppendLine(line);
                }
            }
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
        }

        /// <summary>
        /// 生成 IJobEntity 的独立 C++ 函数（对标 GenerateChunkFunctionStandard）。
        /// 函数签名：
        /// void Execute(const ChunkData* __chunkData, ... field_ptrs ...)
        /// 使用 ChunkData 轻量结构（不含 __requiredComponentTypeIds），componentArrays 直接索引。
        /// </summary>
        private static void GenerateEntityChunkFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            var chunkParams = BuildChunkJobParameters(jobStruct, includeTypeIds: false);
            AppendChunkEntryPrologue(jobStruct, compilation, sb, chunkParams);

            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);

            // 从 __chunkData->componentArrays 提取组件数组指针（Entity 参数不占组件列，需独立计数）
            int compIdx = 0;
            for (int i = 0; i < executeMethod.Parameters.Length; i++)
            {
                var param = executeMethod.Parameters[i];
                if (NativeTranspiler.IsEntityType(param.Type)) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);
                string constPrefix = param.RefKind == RefKind.In || NativeTranspileValidator.IsRelationComponentType(param.Type) ? "const " : "";
                AppendAt(sb, 1, $"{constPrefix}auto* __entity_param_{i}_ptr = reinterpret_cast<{constPrefix}{cppType}*>(__chunkData->componentArrays[{compIdx}]);");
                compIdx++;
            }

            // 预翻译标量 body
            string scalarBody = "";
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var translator = new CppEntityStatementTranslator(semanticModel, jobStruct, useFastMath);
                scalarBody = translator.Translate(methodSyntax.Body);
            }

            // NT-02/NT-07：index 层级的 `return;` 配合外层 do-while 降级为 `break;`；
            // 嵌在循环里的 `return;` 降级为 break 只会跳内层循环 ⇒ 改写为唯一标记让构建期失败。
            bool hasReturn = scalarBody.Contains("return;");
            if (hasReturn)
                scalarBody = ReturnStatementRewriter.Rewrite(scalarBody, methodSyntax?.Body, "break;");

            // Entity 参数：用函数内局部结构体（{ int Id; int Version; } 对齐 C# Entity）。
            // 不用 EntJoy.ECS.Entity 结构头：Entity 是 IJobEntity 的注入参数，不是 chunk 组件列，
            // CollectChunkNativeArrayTypes 已把它跳过（见该函数的 IsEntityType 过滤），
            // 局部结构体让生成的批函数自包含，不依赖该框架类型是否被别的 job 带进 userStructs。
            bool hasEntityParam = executeMethod.Parameters.Any(p => NativeTranspiler.IsEntityType(p.Type));
            if (hasEntityParam)
                AppendAt(sb, 1, "struct __EntJoyEntity { int Id; int Version; };");

            // 实体循环
            sb.AppendLine();
            AppendAt(sb, 1, "int __entity_count = __chunkData->entityCount;");
            void AppendBody(int indentLevel, int bodySpaces)
            {
                string pad = new string(' ', bodySpaces);
                foreach (var (p, i) in executeMethod.Parameters.Select((p, i) => (p, i)))
                {
                    if (NativeTranspiler.IsEntityType(p.Type))
                    {
                        AppendAt(sb, indentLevel, $"__EntJoyEntity {p.Name} = ((__EntJoyEntity*)__chunkData->entityArray)[__entity_index];");
                        continue;
                    }
                    AppendEntityParameterLocal(sb, p, i, pad);
                }

                if (hasReturn)
                    AppendAt(sb, indentLevel, "do {");
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    string trimmed = line.TrimEnd();
                    if (trimmed.Length == 0) continue;
                    sb.Append(hasReturn ? pad + "    " : pad).AppendLine(trimmed);
                }
                if (hasReturn)
                    AppendAt(sb, indentLevel, "} while(false);");
            }

            void AppendPlainLoop()
            {
                AppendAt(sb, 2, "for (int __entity_index = 0; __entity_index < __entity_count; ++__entity_index)");
                AppendAt(sb, 2, "{");
                AppendBody(3, 12);
                AppendAt(sb, 2, "}");
            }

            // 混合块按 64 实体一组处理：整组全启用走无分支循环，整组全禁用直接跳过，
            // 只有组内真的混合时才逐实体判掩码。
            void AppendFilteredLoop()
            {
                AppendAt(sb, 2, "int __mask_words = (__entity_count + 63) >> 6;");
                AppendAt(sb, 2, "for (int __mask_word = 0; __mask_word < __mask_words; ++__mask_word)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, "int __word_base = __mask_word << 6;");
                AppendAt(sb, 3, "int __word_end = __word_base + 64;");
                AppendAt(sb, 3, "if (__word_end > __entity_count) __word_end = __entity_count;");
                AppendAt(sb, 3, "uint64_t __word_bits = __queryMask.Word(__mask_word);");
                AppendAt(sb, 3, "if (__word_bits == 0) continue;");
                AppendAt(sb, 3, "if (__word_bits == ~uint64_t(0))");
                AppendAt(sb, 3, "{");
                AppendAt(sb, 4, "for (int __entity_index = __word_base; __entity_index < __word_end; ++__entity_index)");
                AppendAt(sb, 4, "{");
                AppendBody(5, 20);
                AppendAt(sb, 4, "}");
                AppendAt(sb, 3, "}");
                AppendAt(sb, 3, "else");
                AppendAt(sb, 3, "{");
                AppendAt(sb, 4, "while (__word_bits != 0)");
                AppendAt(sb, 4, "{");
                AppendAt(sb, 5, "int __entity_index = __word_base + EntityMatchMask::LowestBit(__word_bits);");
                AppendAt(sb, 5, "__word_bits &= __word_bits - 1;");
                AppendBody(5, 20);
                AppendAt(sb, 4, "}");
                AppendAt(sb, 3, "}");
                AppendAt(sb, 2, "}");
            }

            AppendAt(sb, 1, "if (__queryMask.Length == 0 || __queryMask.AllEnabled())");
            AppendAt(sb, 1, "{");
            AppendPlainLoop();
            AppendAt(sb, 1, "}");
            AppendAt(sb, 1, "else");
            AppendAt(sb, 1, "{");
            AppendFilteredLoop();
            AppendAt(sb, 1, "}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        private static void AppendEntityParameterLocal(StringBuilder sb, IParameterSymbol parameter, int index, string indent)
        {
            string type = NativeTranspiler.MapCSharpTypeToCpp(parameter.Type);
            string qualifier = parameter.RefKind == RefKind.In ? "const " : "";
            string reference = parameter.RefKind == RefKind.None && NativeTranspileValidator.IsRelationComponentType(parameter.Type) ? "" : "&";
            sb.AppendLine($"{indent}{qualifier}{type}{reference} {parameter.Name} = __entity_param_{index}_ptr[__entity_index];");
        }
    }
}