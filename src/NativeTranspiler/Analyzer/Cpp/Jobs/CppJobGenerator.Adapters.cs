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


        /// <summary>
        /// 生成 C++ 调度入口：从 context 解码字段，并在入口内执行作业正体。
        /// 返回的代码由调用方接在同文件的实现之后。
        /// </summary>
        public static (string code, List<string> eventTypes, List<Diagnostic> diagnostics) GenerateJobAdapter(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(compilation);
            var sb = new StringBuilder();
            var discoveredEventTypes = new List<string>();
            var diagnostics = new List<Diagnostic>();
            sb.AppendLine();

            if (IsChunkScheduledJob(jobStruct))
            {
                var eventTypes = IsChunkJob(jobStruct) ? CollectSendEventTypes(jobStruct, compilation, diagnostics) : null;
                if (eventTypes != null && diagnostics.Count == 0)
                    discoveredEventTypes.AddRange(eventTypes.Select(type => type.ToDisplayString()));
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                bool useFastMath = AttributeHelper.HasFastCppMathLib(jobStruct, attrSymbol);
                var autoSIMD = AttributeHelper.GetEffectiveAutoSimd(jobStruct, attrSymbol, compilation);
                var simdMathPrecision = AttributeHelper.GetMathPrecision(jobStruct, attrSymbol);
                AppendChunkAdapters(jobStruct, compilation, sb, eventTypes?.Count > 0,
                    useFastMath, autoSIMD, simdMathPrecision);
            }
            else if (!IsRangeScheduledJob(jobStruct))
            {
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                bool useFastMath = AttributeHelper.HasFastCppMathLib(jobStruct, attrSymbol);
                var autoSIMD = AttributeHelper.GetEffectiveAutoSimd(jobStruct, attrSymbol, compilation);
                var simdMathPrecision = AttributeHelper.GetMathPrecision(jobStruct, attrSymbol);
                AppendSingleAdapter(jobStruct, compilation, sb, useFastMath, autoSIMD, simdMathPrecision);
            }

            return (sb.ToString(), discoveredEventTypes, diagnostics);
        }
        private static void AppendAdapterFieldAddresses(StringBuilder sb, List<FieldSlot> slots, string ctxType,
            string context, bool mutableLengths, FieldLoopUse? loopUse = null, bool restrictList = false,
            bool bindScalarsByReference = false)
        {
            if (bindScalarsByReference)
                AppendAt(sb, 1, $"auto& {NativeArrayViewAccess.ContextName} = *reinterpret_cast<{ctxType}*>({context});");
            else
                AppendAt(sb, 1, $"auto* {NativeArrayViewAccess.ContextName} = reinterpret_cast<{ctxType}*>({context});");
            string ctxAccess = bindScalarsByReference ? "." : "->";
            string ctxName = NativeArrayViewAccess.ContextName;
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                switch (slot.Kind)
                {
                    case FieldKind.NativeList:
                        string listRestrict = loopUse != null && restrictList && loopUse.TripCount.Contains(slot.Field) ? "__restrict " : "";
                        if (listRestrict.Length == 0)
                            AppendAt(sb, 1, $"auto* {name}_listData = {ctxName}{ctxAccess}{name};");
                        else
                            AppendAt(sb, 1, $"EntJoy::Collections::UnsafeList<{slot.ElementType}>* {listRestrict}{name}_listData = {ctxName}{ctxAccess}{name};");
                        break;
                    case FieldKind.Container:
                        AppendAt(sb, 1, $"auto& {NativeArrayViewAccess.View(name)} = {ctxName}{ctxAccess}{name};");
                        break;
                    default:
                        if (bindScalarsByReference && slot.Kind != FieldKind.Pointer) break;
                        string addressOf = slot.Kind == FieldKind.Pointer ? "" : "&";
                        string restrict = loopUse != null && slot.Kind != FieldKind.Pointer
                            && ScalarRestrictEnabled(slot.Field, loopUse) ? "__restrict " : "";
                        if (restrict.Length == 0)
                            AppendAt(sb, 1, $"auto* {name}_ptr = {addressOf}{ctxName}{ctxAccess}{name};");
                        else
                            AppendAt(sb, 1, $"{slot.CppType}* {restrict}{name}_ptr = {addressOf}{ctxName}{ctxAccess}{name};");
                        break;
                }
            }
        }

    }
}
