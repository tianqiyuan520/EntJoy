using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class IspcStatementTranslator
    {

        // SendEvent 支持（ISPC EventBuffer 写入）
        /// <summary>ISPC 函数中 EventBuffer 指针数组的参数名（null = 未启用 SendEvent）。</summary>
        private string? _eventBufferParamName;

        /// <summary>Execute 中发现的 SendEvent 事件类型（有序，index 对应 eventBufferHeaders 数组）。</summary>
        public List<INamedTypeSymbol> EventTypes { get; } = new();

        /// <summary>托管事件类型错误（编译时报错）。</summary>
        public List<(INamedTypeSymbol eventType, InvocationExpressionSyntax invocation)> ManagedEventErrors { get; } = new();

        /// <summary>设置 EventBuffer 参数名（由外部生成器在检测到 Job 使用 SendEvent 后调用）。</summary>
        public void SetEventBufferParamName(string name) => _eventBufferParamName = name;

        /// <summary>是否启用 SendEvent 翻译（有 EventBuffer 参数）。</summary>
        public bool HasEventBufferSupport => _eventBufferParamName != null;

        private bool TryTranslateSendEvent(InvocationExpressionSyntax invocation)
        {
            var eventType = CppJobGenerator.GetSendEventType(_semanticModel, invocation);
            if (eventType == null) return false;
            if (!NativeTranspileValidator.IsUnmanagedType(eventType))
            {
                ManagedEventErrors.Add((eventType, invocation));
                return false;
            }

            if (EventTypes.Count == 0)
                EventTypes.AddRange(CppJobGenerator.CollectSendEventTypes(_semanticModel, invocation.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Body));
            int typeIndex = EventTypes.FindIndex(type => SymbolEqualityComparer.Default.Equals(type, eventType));
            if (typeIndex < 0) return false;

            string cppEventType = NativeTranspiler.MapCSharpTypeToCpp(eventType);
            string ispcEventType = IspcTypeMapper.FromCpp(cppEventType);
            string tempVar = $"__evt_{eventType.Name}_{typeIndex}";
            string bufVar = _eventBufferParamName!;
            // 事件 buffer 访问表达式（内联，避免在 divergent 块内声明 uniform 局部变量 —— ISPC 禁止）
            string bufExpr = $"((uniform __EntJoyEventBuffer* uniform*){bufVar})[{typeIndex}]";

            // uniform 指针保留事件结构的步长，varying 索引为每个 lane 分配独立槽位。
            AppendIndent();
            _builder.AppendLine($"if ({bufVar} != NULL && {typeIndex} < __eventBufferCount && {bufExpr} != NULL && {bufExpr}->elementSize == sizeof(uniform {ispcEventType})) {{");
            _indentLevel++;
            AppendIndent();
            _builder.AppendLine($"varying int {tempVar}_idx = atomic_add_global({bufExpr}->count, (varying int)1);");
            AppendIndent();
            _builder.AppendLine($"if ({tempVar}_idx >= 0 && {tempVar}_idx < {bufExpr}->capacity) {{");
            _indentLevel++;

            // 翻译事件对象初始化
            if (invocation.ArgumentList.Arguments.Count > 0)
            {
                var argExpr = invocation.ArgumentList.Arguments[0].Expression;
                if (argExpr is ObjectCreationExpressionSyntax objCreate)
                {
                    // uniform struct 指针：索引步长 = sizeof(uniform T)，编译器按 struct 定义计算对齐。
                    // ISPC 中 "uniform T*" 可从 "uniform __EntJoyEventBuffer*" 的字节指针转换得到。
                    string bufPtr = $"((uniform {ispcEventType}*){bufExpr}->data)";
                    foreach (var init in objCreate.Initializer?.Expressions ?? Enumerable.Empty<ExpressionSyntax>())
                    {
                        if (init is AssignmentExpressionSyntax assign && assign.Left is IdentifierNameSyntax fieldName)
                        {
                            // 用真实 struct 字段名写：buf[idx].Field = rhs;
                            // ISPC 编译器自动处理嵌套 struct（Entity Target → buf[idx].Target.Id / .Version）。
                            // ⚠ 嵌套 struct 字段值（new Inner {...}）不能走 CaptureExpressionText：
                            //   base.TranslateObjectCreation 生成 C++ 风格 "Type()" 构造函数调用，
                            //   ISPC 没有构造函数，也没有 C99 designated initializer / compound literal。
                            //   → 递归展开为逐字段赋值：buf[idx].Field.SubField = value。
                            TranslateIspcNestedFieldWrite(bufPtr, $"{tempVar}_idx", fieldName.Identifier.Text, assign.Right);
                        }
                    }
                }
                else
                {
                    // 非对象创建参数：无法逐字段写（字段名未知），不支持。
                    // ⚠ 必须发 __ENTJOY_UNSUPPORTED 标记，不能只写普通注释：构建期
                    //   NativeCompileTask.CheckGeneratedMarkers 只会让带标记的产物构建失败；
                    //   只写注释 = ISPC 后端静默丢掉这次事件写入（审计"marker 缺口"的最后一处）。
                    _builder.AppendLine($"// {UnsupportedMarkers.Stmt}ISPC_SendEventNonObjectCreationArg");
                }
            }

            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            return true;
        }

        /// <summary>
        /// 将 SendEvent 字段赋值右侧翻译为 ISPC 逐字段写入（支持嵌套 struct 对象创建）。
        /// 顶层：buf[idx].Field = rhs
        /// 嵌套：new Inner { a = v1, b = v2 } → buf[idx].Field.a = v1; buf[idx].Field.b = v2;
        /// 原因：ISPC 没有构造函数，不支持 C99 designated initializer（{ f = v }）和
        /// compound literal（(T){ ... }）在赋值 RHS 的写法；逐字段赋值是唯一确定正确的形式。
        /// 带参构造（new float2(1,2)，无 Initializer）→ 落到 CaptureExpressionText 走
        /// TranslateObjectCreation 的 make_float2/make_int2/make_uint2 辅助函数。
        /// </summary>
        private void TranslateIspcNestedFieldWrite(string bufPtr, string idxVar, string fieldPath, ExpressionSyntax expr)
        {
            if (expr is ObjectCreationExpressionSyntax nestedCreate
                && nestedCreate.Initializer != null
                && nestedCreate.Initializer.Expressions.Count > 0)
            {
                foreach (var init in nestedCreate.Initializer.Expressions)
                {
                    if (init is AssignmentExpressionSyntax assign && assign.Left is IdentifierNameSyntax nestedField)
                        TranslateIspcNestedFieldWrite(bufPtr, idxVar, $"{fieldPath}.{nestedField.Identifier.Text}", assign.Right);
                }
                return;
            }
            string rhs = CaptureExpressionText(expr);
            AppendIndent();
            _builder.AppendLine($"{bufPtr}[{idxVar}].{fieldPath} = {rhs};");
        }

    }
}
