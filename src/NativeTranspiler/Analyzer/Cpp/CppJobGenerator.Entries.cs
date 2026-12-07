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
            bool isRangeJob, BoolVariant? constBool = null, bool hoistedContext = false, bool emitBoolImpl = false, bool exportVariants = true)
        {
            bool isVariant = constBool != null;
            string baseName = GetCppJobFunctionName(jobStruct, isBatch: true);
            string funcName = baseName + (isVariant ? BoolVariants.Suffix(constBool!.Values) : "");

            // bool 变体：函数体只发一份模板，各变体是实例化它的薄包装 ⇒ 机器码与逐份生成一致，
            // 命名（`..._Batch_<suffix>`）与 adapter 的运行时分发都不变。
            if (isVariant && !emitBoolImpl)
            {
                // 非 MT 场景下变体是内部实现细节：对外只暴露 _Adapter 一个入口。
                string variantLinkage = exportVariants ? "GENERATED_API " : "static ";
                sb.AppendLine($"{variantLinkage}void CALLINGCONVENTION {funcName}({BatchJobParameters})");
                sb.AppendLine("{");
                AppendAt(sb, 1, $"__impl_{baseName}<{constBool!.TemplateArguments()}>(__job, __startIndex, __count);");
                sb.AppendLine("}");
                sb.AppendLine();
                return;
            }
            if (isVariant && emitBoolImpl)
                sb.AppendLine($"template<{constBool!.TemplateParamList()}>");
            string paramsStr = BatchJobParameters;
            var stableArrays = isVariant ? null : FindStableArrayFields(jobStruct, semanticModel, methodSyntax);
            // 普通和 bool 特化批次共用签名与内联约定（宏定义在 NativeGeneratedSupport.h）。
            string linkage = "GENERATED_API";
            string bodyName = funcName;
            if (isVariant && emitBoolImpl) { bodyName = "__impl_" + baseName; linkage = "static"; }
            sb.AppendLine($"{linkage} EJ_BATCH_FORCEINLINE_PRE void CALLINGCONVENTION {bodyName}({paramsStr}) EJ_BATCH_ALWAYS_INLINE");
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, semanticModel: semanticModel, contextAbi: true,
                stableArrays: stableArrays, hoistedContext: hoistedContext);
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
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var simpleTranslator = new CppPointerStatementTranslator(semanticModel, jobStruct, useFastMath);

                if (autoSIMD != NativeTranspiler.AutoSIMD.Enabled || SystemMathCall.RequiresScalar(executeMethod, compilation)
                    || DataParallelLoop.AnalyzeSole(methodSyntax.Body, semanticModel) is not { } parallel
                    || !CppGenerator.TryAppendDataParallelLoop(sb, methodSyntax, semanticModel, parallel, simpleTranslator, simdMathPrecision, jobStruct))
                    sb.Append(CodeIndent.Shift(simpleTranslator.Translate(methodSyntax.Body), 1));
            }
            else
            {
                AppendAt(sb, 1, "// (empty Execute body)");
            }
            sb.AppendLine("}");
        }

        private static string GetMatchedChunkFunctionName(INamedTypeSymbol jobStruct) =>
            GetCppJobFunctionName(jobStruct) + "_Matched";

        private static void AppendChunkMatchGuard(StringBuilder sb, int indent, string onEmpty)
        {
            AppendAt(sb, indent, "EntityMatchMask __queryMask(__chunkData->filter, __chunkData->entityCount);");
            AppendAt(sb, indent, $"if (!__queryMask.HasMatches()) {onEmpty};");
        }

        private static void AppendChunkEntryPrologue(INamedTypeSymbol jobStruct, Compilation compilation,
            StringBuilder sb, bool usesSendEvent, bool preserveFieldReferences = false)
        {
            bool isEntity = IsEntityJob(jobStruct);
            string parameters = BuildChunkJobParameters(jobStruct, includeTypeIds: !isEntity, includeHeader: usesSendEvent);
            string matchedParameters = preserveFieldReferences
                ? BuildChunkJobParameters(jobStruct, includeTypeIds: true, includeHeader: usesSendEvent, preserveFieldReferences: true)
                : parameters;
            string matched = GetMatchedChunkFunctionName(jobStruct);
            string signature = $"static void {matched}(const EntityMatchMask& __queryMask, {matchedParameters})";
            string args = BuildChunkCallArguments("__chunkData", BuildFieldArguments(BuildFieldLayout(jobStruct)), isEntity, usesSendEvent);
            sb.AppendLine(signature + ";");
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {GetCppJobFunctionName(jobStruct)}({parameters})");
            sb.AppendLine("{");
            AppendChunkMatchGuard(sb, 1, "return");
            AppendAt(sb, 1, $"{matched}(__queryMask, {args});");
            sb.AppendLine("}");
            sb.AppendLine(signature);
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation, snapshotScalars: !preserveFieldReferences);
        }
        private static void GenerateChunkFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            bool usesSendEvent = JobUsesSendEvent(jobStruct, compilation);
            AppendChunkEntryPrologue(jobStruct, compilation, sb, usesSendEvent, preserveFieldReferences: true);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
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



        /// <summary>
        /// 生成 IJobEntity 的独立 C++ 函数（对标 GenerateChunkFunctionStandard）。
        /// 函数签名：
        /// void Execute(const ChunkData* __chunkData, ... field_ptrs ...)
        /// 使用 ChunkData 轻量结构（不含 __requiredComponentTypeIds），componentArrays 直接索引。
        /// </summary>
        private static void GenerateEntityChunkFunctionStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            AppendChunkEntryPrologue(jobStruct, compilation, sb, usesSendEvent: false);

            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);

            // 从 __chunkData->componentArrays 提取组件数组指针（Entity 参数不占组件列，需独立计数）
            var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation);
            for (int i = 0; i < executeMethod.Parameters.Length; i++)
            {
                var param = executeMethod.Parameters[i];
                if (NativeTranspiler.IsEntityType(param.Type)) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);
                string constPrefix = param.RefKind == RefKind.In || NativeTranspileValidator.IsRelationComponentType(param.Type) ? "const " : "";
                int compIdx = FindChunkRequiredTypeIndex(requiredTypes, param.Type);
                if (compIdx < 0)
                    throw new InvalidOperationException($"IJobEntity component type {param.Type.ToDisplayString()} was not collected.");
                AppendAt(sb, 1, $"{constPrefix}auto* __entity_param_{i}_ptr = reinterpret_cast<{constPrefix}{cppType}*>(__chunkData->componentArrays[{compIdx}]);");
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
            // 逐实体加载只在 Execute 真的读该参数时才发射：签名里有 Entity 但 body 不用时，
            // 每实体 8 字节的读取是纯开销。
            var usedEntityParams = new HashSet<string>(executeMethod.Parameters
                .Where(p => NativeTranspiler.IsEntityType(p.Type))
                .Where(p => methodSyntax?.Body != null && methodSyntax.Body.DescendantNodes()
                    .OfType<IdentifierNameSyntax>()
                    .Any(id => id.Identifier.Text == p.Name))
                .Select(p => p.Name));
            if (usedEntityParams.Count > 0)
                AppendAt(sb, 1, "struct __EntJoyEntity { int Id; int Version; };");

            // 实体循环
            sb.AppendLine();
            void AppendBody(int indentLevel, int bodySpaces)
            {
                string pad = new string(' ', bodySpaces);
                foreach (var (p, i) in executeMethod.Parameters.Select((p, i) => (p, i)))
                {
                    if (NativeTranspiler.IsEntityType(p.Type))
                    {
                        if (usedEntityParams.Contains(p.Name))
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

            AppendAt(sb, 1, "int __next = 0, __first, __end;");
            AppendAt(sb, 1, "while (__queryMask.TryGetNextRange(__next, __first, __end))");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "for (int __entity_index = __first; __entity_index < __end; ++__entity_index)");
            AppendAt(sb, 2, "{");
            AppendBody(3, 12);
            AppendAt(sb, 2, "}");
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
