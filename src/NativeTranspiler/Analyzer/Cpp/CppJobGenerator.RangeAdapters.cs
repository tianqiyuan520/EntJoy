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
            string batchName = GetCppJobFunctionName(jobStruct, isBatch: true);
            string callName = batchName;
            var boolFields = GetBoolConditionalFields(jobStruct, compilation);
            if (boolFields.Count > 0)
            {
                callName = GetAdapterFunctionName(jobStruct);
                sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {callName}(void* context, int __startIndex, int __count)");
                sb.AppendLine("{");
                var boolValues = new List<string>();
                foreach (var field in boolFields)
                {
                    int offset = GetBoolFieldOffset(jobStruct, field.Name);
                    string variable = $"__{field.Name}";
                    AppendAt(sb, 1, $"constexpr int kOff_{field.Name} = {offset};");
                    AppendAt(sb, 1, $"bool {variable} = *(bool*)((char*)context + kOff_{field.Name});");
                    boolValues.Add(variable);
                }
                sb.AppendLine();

                int lastVariant = (1 << boolFields.Count) - 1;
                foreach (var (mask, values) in BoolVariants.Enumerate(boolFields.Count))
                {
                    string condition = string.Join(" && ", boolValues.Select((value, i) => values[i] ? value : $"!{value}"));
                    string branch = mask == 0 ? $"if ({condition})" : mask == lastVariant ? "else" : $"else if ({condition})";
                    AppendAt(sb, 1, branch);
                    AppendAt(sb, 2, $"{batchName}{BoolVariants.Suffix(values)}(context, __startIndex, __count);");
                }
                sb.AppendLine("}");
                sb.AppendLine();
            }

            if (!IsForJob(jobStruct)) return;
            string indexName = GetIndexAdapterFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {indexName}(void* context, int __index)");
            sb.AppendLine("{");
            AppendAt(sb, 1, $"{callName}(context, __index, 1);");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        private static void AppendSingleAdapter(INamedTypeSymbol jobStruct, StringBuilder sb)
        {
            string adapterName = GetAdapterFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {adapterName}(void* context)");
            sb.AppendLine("{");

            var slots = BuildFieldLayout(jobStruct);
            string ctxType = "__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name);
            AppendContextStruct(ctxType, slots, sb);
            AppendAdapterFieldAddresses(sb, slots, ctxType, "context", mutableLengths: true);
            sb.AppendLine();

            string kernelName = GetCppJobFunctionName(jobStruct);
            AppendAt(sb, 1, $"{kernelName}({BuildFieldArguments(slots)});");
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }
}
