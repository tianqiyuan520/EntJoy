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
        /// 生成适配函数代码（C++），用于消除 C# 委托桥接。
        /// 适配函数签名匹配 BatchJobFunc(void* context, int startIndex, int count)，
        /// 内部从 context 中按偏移量读取字段，调用实际的 Batch 函数。
        /// 只返回函数体：调用方把它接在同文件的实现之后，内联时才能看到被调函数的定义。
        /// 宿主负责给出这些依赖：NativeGeneratedSupport.h（导出/调用约定宏）、NativeContainers.h、NativeMath.h，
        /// chunk 入口另需 ChunkJobData.h / EntityBatchData.h 与 <cstring>。
        /// </summary>
        public static (string code, List<string> eventTypes, List<Diagnostic> diagnostics) GenerateJobAdapter(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var sb = new StringBuilder();
            var discoveredEventTypes = new List<string>();
            var diagnostics = new List<Diagnostic>();
            sb.AppendLine();

            if (IsChunkScheduledJob(jobStruct))
                AppendChunkAdapters(jobStruct, compilation, sb, discoveredEventTypes, diagnostics);
            else if (IsRangeScheduledJob(jobStruct))
                AppendRangeAdapter(jobStruct, compilation, sb);
            else
                AppendSingleAdapter(jobStruct, compilation, sb, discoveredEventTypes);

            return (sb.ToString(), discoveredEventTypes, diagnostics);
        }
        // 三种 Chunk adapter 共用字段布局与绑定规则；单 Chunk 入口保留可写长度引用。
        private static void AppendChunkAdapterFields(StringBuilder sb, INamedTypeSymbol jobStruct,
            IFieldSymbol? mask, FieldLoopUse loopUse, bool mutableLengths = false)
        {
            var slots = BuildFieldLayout(jobStruct);
            // 与入口共用同一份镜像结构体，读取只做成员访问。
            string ctxType = "__Ctx_" + SymbolHelper.Sanitize(jobStruct.Name);
            AppendContextStruct(ctxType, slots, sb);
            AppendAt(sb, 1, $"auto* __ctx = reinterpret_cast<{ctxType}*>(__jobContext);");
            foreach (var slot in slots)
            {
                string name = slot.Field.Name;
                switch (slot.Kind)
                {
                    case FieldKind.NativeList:
                        AppendAt(sb, 1, $"auto* {name}_listData = __ctx->{name};");
                        break;
                    case FieldKind.Container:
                        AppendAt(sb, 1, $"auto* {name}_ptr = __ctx->{name};");
                        string reference = mutableLengths ? "&" : "";
                        AppendAt(sb, 1, $"int{reference} {name}_length = __ctx->{name}_length;");
                        break;
                    default:
                        string dereference = slot.Kind == FieldKind.Pointer ? "*" : "";
                        AppendAt(sb, 1, $"auto* {name}_ptr = {dereference}&__ctx->{name};");
                        break;
                }
            }
            foreach (var slot in slots)
            {
                if (slot.Kind == FieldKind.NativeList)
                    AppendAt(sb, 1, $"EntJoy::Collections::UnsafeList<{slot.ElementType}>& {slot.Field.Name} = *{slot.Field.Name}_listData;");
            }
            foreach (var slot in slots)
            {
                if (slot.Kind == FieldKind.Scalar)
                    AppendMaskFieldBinding(sb, slot.Field, mask, loopUse.Written.Contains(slot.Field.Name));
            }
        }

    }
}
