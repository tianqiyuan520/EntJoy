using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;
using System;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {


        private static void AppendRangeAdapter(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb)
        {
            var baseFuncName = GetCppJobFunctionName(jobStruct);
            var adapterFuncName = GetAdapterFunctionName(jobStruct);
            var boolFields = GetBoolConditionalFields(jobStruct, compilation);

            // 生成适配函数
            // 纯值字段打包：结构体定义必须在本 TU 可见 ⇒ 放在函数之前。
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {adapterFuncName}(void* context, int __startIndex, int __count)");
            sb.AppendLine("{");

            // 生成字段读取代码
            // 批入口收 job 结构体地址 ⇒ adapter 只转发，不再逐字段解包。
            var callArgs = new List<string> { "context", "__startIndex", "__count" };

            // 调用 Batch 函数（根据所有 bool 条件字段的值选择变体）
            string batchFuncName = GetCppJobFunctionName(jobStruct, isBatch: true);
            if (boolFields.Count > 0)
            {
                // 读取所有 bool 字段的值
                var boolValues = new List<string>();
                foreach (var bf in boolFields)
                {
                    int boolOffset = GetBoolFieldOffset(jobStruct, bf.Name);
                    string varName = $"__{bf.Name}";
                    AppendAt(sb, 1, $"constexpr int kOff_{bf.Name} = {boolOffset};");
                    AppendAt(sb, 1, $"bool {varName} = *(bool*)((char*)context + kOff_{bf.Name});");
                    boolValues.Add(varName);
                }
                sb.AppendLine();

                // 使用 if-else 链选择正确的变体
                // 生成 2^n 个 if-else 分支
                int totalVariants = 1 << boolFields.Count;
                foreach (var (mask, values) in BoolVariants.Enumerate(boolFields.Count))
                {

                    string suffix = BoolVariants.Suffix(values);
                    string condition = string.Join(" && ", boolValues.Select((v, i) => values[i] ? v : $"!{v}"));

                    if (mask == 0)
                        AppendAt(sb, 1, $"if ({condition})");
                    else if (mask == totalVariants - 1)
                        AppendAt(sb, 1, "else");
                    else
                        AppendAt(sb, 1, $"else if ({condition})");

                    AppendAt(sb, 2, $"{batchFuncName}{suffix}({string.Join(", ", callArgs)});");
                }
            }
            else
            {
                AppendAt(sb, 1, $"{batchFuncName}({string.Join(", ", callArgs)});");
            }

            sb.AppendLine("}");
            sb.AppendLine();

            // 生成 Get_XXX_AdapterPtr 导出函数
            AppendAdapterPtrExport(sb, adapterFuncName);

            // IJobFor's index entry executes one element through the same
            // context ABI and variant selection as its batch adapter.
            if (IsForJob(jobStruct))
            {
                string indexAdapterFuncName = GetIndexAdapterFunctionName(jobStruct);
                sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {indexAdapterFuncName}(void* context, int __index)");
                sb.AppendLine("{");
                AppendAt(sb, 1, $"{adapterFuncName}(context, __index, 1);");
                sb.AppendLine("}");
                sb.AppendLine();
                sb.AppendLine($"GENERATED_API void* CALLINGCONVENTION Get_{indexAdapterFuncName}Ptr()");
                sb.AppendLine("{");
                AppendAt(sb, 1, $"return (void*){indexAdapterFuncName};");
                sb.AppendLine("}");
            }
        }

        private static void AppendSingleAdapter(INamedTypeSymbol jobStruct, Compilation compilation,
            StringBuilder sb, List<string> discoveredEventTypes)
        {
            var baseFuncName = GetCppJobFunctionName(jobStruct);
            var adapterFuncName = GetAdapterFunctionName(jobStruct);
            // IJob（非 ParallelFor）：适配函数签名匹配 JobFunc(void* context)
            // 同样生成适配函数
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {adapterFuncName}(void* context)");
            sb.AppendLine("{");

            var fieldReads = new StringBuilder();
            var callArgs = new List<string>();

            var slots = BuildFieldLayout(jobStruct);
            string ctxType = "__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name);
            var structText = new StringBuilder();
            AppendContextStruct(ctxType, slots, structText);
            sb.Append(structText);
            fieldReads.AppendLine($"    auto* __ctx = reinterpret_cast<{ctxType}*>(context);");
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                switch (slot.Kind)
                {
                    case FieldKind.NativeList:
                        fieldReads.AppendLine($"    auto* {name}_listData = __ctx->{name};");
                        callArgs.Add($"{name}_listData");
                        break;
                    case FieldKind.Container:
                        fieldReads.AppendLine($"    auto* {name}_ptr = __ctx->{name};");
                        fieldReads.AppendLine($"    int& {name}_length = __ctx->{name}_length;");
                        callArgs.Add($"{name}_ptr, {name}_length");
                        break;
                    case FieldKind.Pointer:
                        fieldReads.AppendLine($"    auto* {name}_ptr = __ctx->{name};");
                        callArgs.Add($"{name}_ptr");
                        break;
                    default:
                        fieldReads.AppendLine($"    auto* {name}_ptr = &__ctx->{name};");
                        callArgs.Add($"{name}_ptr");
                        break;
                }
            }

            sb.Append(fieldReads);
            sb.AppendLine();

            string singleFuncName = GetCppJobFunctionName(jobStruct);
            AppendAt(sb, 1, $"{singleFuncName}({string.Join(", ", callArgs)});");
            sb.AppendLine("}");
            sb.AppendLine();

            // 生成 Get_XXX_AdapterPtr 导出函数
            AppendAdapterPtrExport(sb, adapterFuncName);

            // SendEvent: 事件类型查询导出函数
            if (discoveredEventTypes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"// Event Buffer metadata ({discoveredEventTypes.Count} types)");
                sb.AppendLine($"GENERATED_API int CALLINGCONVENTION Get_{baseFuncName}_EventBufferCount()");
                sb.AppendLine("{");
                AppendAt(sb, 1, $"return {discoveredEventTypes.Count};");
                sb.AppendLine("}");
                sb.AppendLine();
                sb.AppendLine($"GENERATED_API int CALLINGCONVENTION Get_{baseFuncName}_EventBufferElementSize(int index)");
                sb.AppendLine("{");
                for (int ei = 0; ei < discoveredEventTypes.Count; ei++)
                {
                    string cppType = NativeTranspiler.MapCSharpTypeToCpp(
                        compilation.GetTypeByMetadataName(discoveredEventTypes[ei]));
                    AppendAt(sb, 1, $"if (index == {ei}) return sizeof({cppType});");
                }
                AppendAt(sb, 1, "return 0;");
                sb.AppendLine("}");
            }
        }
    }
}
