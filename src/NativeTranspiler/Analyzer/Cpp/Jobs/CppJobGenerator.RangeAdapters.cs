using Microsoft.CodeAnalysis;
using System.Text;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {
        private static void AppendSingleAdapter(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb,
            bool useFastMath, NativeTranspiler.AutoSIMD autoSIMD, NativeTranspiler.SimdMathPrecision simdMathPrecision)
        {
            string adapterName = GetCppJobFunctionName(jobStruct);
            sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {adapterName}(void* context)");
            sb.AppendLine("{");

            var slots = BuildFieldLayout(jobStruct);
            string ctxType = GetCppJobContextName(jobStruct);
            if (slots.Count != 0)
            {
                var loopUse = GetFieldLoopUse(jobStruct, TryGetSemanticModel(jobStruct, compilation));
                bool restrictList = ListLengthRestrictEnabled(jobStruct, loopUse);
                AppendAdapterFieldAddresses(sb, slots, ctxType, "context", mutableLengths: true, loopUse, restrictList,
                    bindScalarsByReference: true);
            }

            var body = new StringBuilder();
            AppendSingleBody(jobStruct, compilation, body, useFastMath, autoSIMD, simdMathPrecision);
            sb.Append(body);
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }
}
