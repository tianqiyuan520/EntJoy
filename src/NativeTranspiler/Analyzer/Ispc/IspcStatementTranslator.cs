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
    public partial class IspcStatementTranslator : CppPointerStatementTranslator
    {
        protected override bool EmitLoopUnrollHints => false;
        // 整数回绕由 ISPC 的 --wrap-signed-int 保证，表达式使用 ISPC 原生形式。
        protected override bool EnableWrapSafeIntArithmetic => false;

        private readonly Dictionary<string, string> _constBoolFields = new();
        protected bool _useUniformVars;
        private readonly List<string> _argumentDeclarations = new();
        private int _argumentSlot;

        protected override void TranslateStatement(StatementSyntax statement)
        {
            int start = _builder.Length;
            int firstDeclaration = _argumentDeclarations.Count;
            int indent = _indentLevel;
            base.TranslateStatement(statement);
            InsertArgumentDeclarations(start, firstDeclaration, indent);
        }

        internal string TranslateExpressionBody(ExpressionSyntax expression, string prefix)
        {
            int start = _builder.Length;
            int firstDeclaration = _argumentDeclarations.Count;
            _builder.Append(prefix);
            TranslateExpression(expression);
            _builder.AppendLine(";");
            InsertArgumentDeclarations(start, firstDeclaration, 0);
            return _builder.ToString();
        }

        private void InsertArgumentDeclarations(int start, int firstDeclaration, int indent)
        {
            if (firstDeclaration == _argumentDeclarations.Count) return;
            string padding = new string(' ', indent * 4);
            for (int i = _argumentDeclarations.Count - 1; i >= firstDeclaration; --i)
                _builder.Insert(start, padding + _argumentDeclarations[i] + Environment.NewLine);
            _argumentDeclarations.RemoveRange(firstDeclaration, _argumentDeclarations.Count - firstDeclaration);
        }

        protected readonly HashSet<string> _entityRefParamNames = new();

        /// <summary>是否在 foreach 体内部（内层循环变量需加 uniform 修饰）</summary>
        protected bool _insideForeach;

        /// <summary>设置 foreach 上下文标志（由外部生成器在发射 foreach 后调用）</summary>
        public void SetInsideForeach(bool value) => _insideForeach = value;

        /// <summary>
        /// 是否在 ISPC 的批索引循环（`for (uniform int index = __startIndex; ...)` 或 foreach）体内。
        /// 只由外部生成器在发射批索引循环时置位 —— 与"嵌套循环"区分开，用于 `return;` 的正确降级。
        /// </summary>
        protected bool _insideBatchIndexLoop;

        /// <summary>设置批索引循环上下文标志（由外部生成器在发射批索引循环后调用）</summary>
        public void SetInsideBatchIndexLoop(bool value) => _insideBatchIndexLoop = value;

        /// <summary>批索引循环的相对迭代变量名（零基 foreach 的 induction variable）。</summary>
        public const string BatchRelativeVar = "__batchRel";

        private string _batchStartExpr;
        private IParameterSymbol _batchIndexParam;

        /// <summary>
        /// 进入批内相对寻址模式：<paramref name="startExpr"/> 是批起点（uniform），
        /// <paramref name="indexParam"/> 是批索引形参。按符号而非名字识别批索引：
        /// 体内同名局部（`for (int index = …)`）不能当成批索引。
        /// </summary>
        public void SetBatchRelativeIndex(string startExpr, IParameterSymbol indexParam)
        {
            _batchStartExpr = startExpr;
            _batchIndexParam = indexParam;
        }

        private bool IsBatchIndex(IdentifierNameSyntax identifier)
            => _batchIndexParam != null
                && SymbolEqualityComparer.Default.Equals(
                    _semanticModel.GetSymbolInfo(identifier).Symbol, _batchIndexParam);

        public IspcStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            string? constBoolFieldName, bool constBoolValue, bool useUniformVars = false)
            : base(semanticModel, jobStruct)
        {
            if (constBoolFieldName != null)
                _constBoolFields[constBoolFieldName] = constBoolValue ? "true" : "false";
            _useUniformVars = useUniformVars;
        }

        public IspcStatementTranslator(SemanticModel semanticModel, IMethodSymbol method,
            string? constBoolFieldName, bool constBoolValue, bool useUniformVars = false)
            : base(semanticModel, method)
        {
            if (constBoolFieldName != null)
                _constBoolFields[constBoolFieldName] = constBoolValue ? "true" : "false";
            _useUniformVars = useUniformVars;
        }

        /// <summary>
        /// 支持多个 bool 条件字段的构造函数
        /// </summary>
        public IspcStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            BoolVariant? constBool, bool useUniformVars = false)
            : base(semanticModel, jobStruct)
        {
            constBool?.BindText(_constBoolFields);
            _useUniformVars = useUniformVars;
        }

        public IspcStatementTranslator(SemanticModel semanticModel, IMethodSymbol method,
            BoolVariant? constBool, bool useUniformVars = false)
            : base(semanticModel, method)
        {
            constBool?.BindText(_constBoolFields);
            _useUniformVars = useUniformVars;
        }

        // 共享体专用：bool 字段绑定成形参名（`__b_<Field>`）而非字面量。私有 + 工厂，避免与 `(string?, bool, bool)` 那条重载在派生类里产生二义。
        private IspcStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            BoolVariant? constBool, bool useUniformVars, bool templateNames)
            : base(semanticModel, jobStruct)
        {
            if (templateNames) constBool?.BindTemplateNames(_constBoolFields);
            else constBool?.BindText(_constBoolFields);
            _useUniformVars = useUniformVars;
        }

        /// <summary>共享 `static inline` 体：bool 字段渲染成形参名。</summary>
        internal static IspcStatementTranslator ForSharedBody(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            BoolVariant fieldList, bool useUniformVars = false)
            => new IspcStatementTranslator(semanticModel, jobStruct, fieldList, useUniformVars, templateNames: true);


        /// <summary>将表达式翻译为 ISPC 文本并返回，不影响 _builder 的当前状态。</summary>
        protected string CaptureExpressionText(ExpressionSyntax expr)
        {
            int savedLen = _builder.Length;
            TranslateExpression(expr);
            string text = _builder.ToString(savedLen, _builder.Length - savedLen);
            _builder.Length = savedLen;
            return text;
        }
    }
}
