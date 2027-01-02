using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// 指针语义层：job 数组字段通过 NativeArrayView 的 `.Data` / `.Length` 访问；
    /// 裸指针字段保留 `_ptr` 绑定，静态方法的数组参数保留 `_ptr` / `_length` 形参。
    /// </summary>
    /// <remarks>
    /// ISPC 后端**继承**本类（`IspcStatementTranslator : CppPointerStatementTranslator`），
    /// 复用的是 11 个覆写方法背后的指针语义，不是偶然耦合：ISPC 语法本就属 C 家族。
    /// 因此这里改行为会同时影响 C++ 与 ISPC 两个后端 —— 改动必须两个后端的产物一起看。
    /// </remarks>
    public partial class CppPointerStatementTranslator : StatementTranslator
    {
        protected readonly HashSet<ISymbol> _valueParameterSymbols = new(SymbolEqualityComparer.Default);
        protected readonly HashSet<ISymbol> _pointerParameterSymbols = new(SymbolEqualityComparer.Default);
        protected readonly HashSet<ISymbol> _nativeArrayListSymbols = new(SymbolEqualityComparer.Default);
        protected readonly HashSet<ISymbol> _nativeListSymbols = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, string> _nativeArrayAliases = new(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _boundSymbols = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<SwitchStatementSyntax, string> _patternSwitchExitLabels = new();
        private int _patternSwitchExitCounter;
        internal string PatternSwitchLabelScope { get; set; } = "";
        private readonly bool _enableLoopReduction;
        private readonly bool _contextScalarFieldsByReference;
        protected virtual bool EmitLoopUnrollHints => true;
        protected virtual bool SupportsNativeArrayForEach => true;
        protected virtual bool SupportsCheckedIntegerDivision => true;
        protected virtual bool ContextScalarFieldsByReference => _contextScalarFieldsByReference;
        internal string NativeArrayData(string name)
            => ContextScalarFieldsByReference ? NativeArrayViewAccess.Data(name) : name + "_ptr";
        internal string NativeArrayLength(string name)
            => ContextScalarFieldsByReference ? NativeArrayViewAccess.Length(name) : name + "_length";

        protected override void TranslateArgumentForCppCall(ExpressionSyntax argument, IParameterSymbol parameter)
        {
            if (parameter != null
                && NativeTranspiler.IsEntJoyContainerNamed(parameter.Type, Config.NativeArray))
            {
                TranslateExpression(argument);
                if (ContextScalarFieldsByReference)
                {
                    _builder.Append(".Data, ");
                    TranslateExpression(argument);
                    _builder.Append(".Length");
                }
                else
                {
                    _builder.Append("_ptr, ");
                    TranslateExpression(argument);
                    _builder.Append("_length");
                }
                return;
            }
            base.TranslateArgumentForCppCall(argument, parameter);
        }

        protected override void TranslateForStatement(ForStatementSyntax forStmt)
        {
            if (_enableLoopReduction && !_useFastMath
                && SimdLoopReduction.TryCreate(forStmt, _semanticModel, IsReductionArray, out var reduction))
            {
                SimdLoopReduction.Emit(_builder, reduction, this);
                return;
            }
            if (EmitLoopUnrollHints && IsSmallFixedLoop(forStmt))
            {
                _builder.AppendLine("#if defined(__clang__)");
                _builder.AppendLine("#pragma clang loop unroll(full)");
                _builder.AppendLine("#endif");
            }
            base.TranslateForStatement(forStmt);
        }

        protected virtual bool IsReductionArray(IdentifierNameSyntax identifier, ISymbol symbol)
            => symbol is IFieldSymbol or IParameterSymbol
                && _nativeArrayListSymbols.Contains(symbol);

        // 只展开短的最内层固定循环，限制复制量，避免放大外层热循环的寄存器压力。
        private bool IsSmallFixedLoop(ForStatementSyntax loop)
        {
            if (!IntForLoop.TryAnalyze(loop, _semanticModel, out var control)
                || !control.TryGetTripCount(_semanticModel, 8, out _, out int count) || count < 2) return false;
            var nodes = loop.Statement.DescendantNodesAndSelf().ToArray();
            if (nodes.Any(n => n is ForStatementSyntax || n is WhileStatementSyntax || n is DoStatementSyntax
                || n is ForEachStatementSyntax || n is RefExpressionSyntax
                || n is PrefixUnaryExpressionSyntax p && p.IsKind(SyntaxKind.AddressOfExpression))) return false;
            return count * nodes.OfType<StatementSyntax>().Count() <= 96;
        }
        public CppPointerStatementTranslator(SemanticModel semanticModel, IMethodSymbol method, bool useFastMath = false)
            : base(semanticModel, useFastMath, AttributeHelper.GetExplicitMathPrecision(method,
                AttributeHelper.GetAttributeSymbol(semanticModel.Compilation)))
        {
            _enableLoopReduction = false;
            _contextScalarFieldsByReference = false;
            _boundSymbols.UnionWith(method.Parameters);

            foreach (var p in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(p.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.NativeList))
                        _nativeListSymbols.Add(p);
                    else
                        _nativeArrayListSymbols.Add(p);
                }
                else if (p.Type is IPointerTypeSymbol)
                    _pointerParameterSymbols.Add(p);
                else
                    _valueParameterSymbols.Add(p);
            }
        }

        public CppPointerStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            bool useFastMath = false, bool contextScalarFieldsByReference = false)
            : base(semanticModel, useFastMath, AttributeHelper.GetExplicitMathPrecision(jobStruct,
                AttributeHelper.GetAttributeSymbol(semanticModel.Compilation)))
        {
            _contextScalarFieldsByReference = contextScalarFieldsByReference;
            _enableLoopReduction = AttributeHelper.GetEffectiveAutoSimd(
                jobStruct,
                AttributeHelper.GetAttributeSymbol(semanticModel.Compilation),
                semanticModel.Compilation) == NativeTranspiler.AutoSIMD.Enabled;

            var fields = jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic);
            _boundSymbols.UnionWith(fields);
            foreach (var f in fields)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(f.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(f.Type, Config.NativeList))
                        _nativeListSymbols.Add(f);
                    else
                        _nativeArrayListSymbols.Add(f);
                }
                else if (f.Type is IPointerTypeSymbol)
                    _pointerParameterSymbols.Add(f);
                else
                    _valueParameterSymbols.Add(f);
            }
        }

        protected bool IsBoundSymbol(SyntaxNode expression)
            => expression.SyntaxTree != _semanticModel.SyntaxTree
                || SymbolHelper.GetBoundSymbol(_semanticModel, expression) is ISymbol symbol && _boundSymbols.Contains(symbol);

        protected string? NativeArrayStorageName(ExpressionSyntax? expression)
        {
            if (expression == null) return null;
            var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, expression);
            if (symbol == null) return null;
            if (_nativeArrayListSymbols.Contains(symbol))
                return SimpleMemberName(expression) ?? symbol.Name;
            return _nativeArrayAliases.TryGetValue(symbol, out var root) ? root : null;
        }

        protected override void TranslateLocalDeclaration(LocalDeclarationStatementSyntax localDecl)
        {
            var aliases = new List<(ISymbol Local, string Root)>();
            bool allAliases = true;
            foreach (var variable in localDecl.Declaration.Variables)
            {
                var type = _semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
                var local = _semanticModel.GetDeclaredSymbol(variable) as ILocalSymbol;
                string? root = variable.Initializer?.Value is { } initializer
                    ? NativeArrayStorageName(initializer) : null;
                if (type == null || local == null || root == null
                    || !NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeArray))
                {
                    allAliases = false;
                    break;
                }
                aliases.Add((local, root));
            }
            if (allAliases && aliases.Count > 0)
            {
                foreach (var (local, root) in aliases) _nativeArrayAliases[local] = root;
                AppendIndent();
                _builder.AppendLine("// native array alias resolved to its source view");
                return;
            }
            base.TranslateLocalDeclaration(localDecl);
        }

        protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            string name = identifier.Identifier.Text;
            if (TryInlineConstant(identifier)) return;
            var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, identifier);

            if (symbol != null && _nativeArrayListSymbols.Contains(symbol))
            {
                _builder.Append(ContextScalarFieldsByReference ? NativeArrayViewAccess.View(name) : name);
                return;
            }
            if (symbol != null && _nativeArrayAliases.TryGetValue(symbol, out var aliasRoot))
            {
                _builder.Append(ContextScalarFieldsByReference ? NativeArrayViewAccess.View(aliasRoot) : aliasRoot);
                return;
            }
            if (symbol != null && _nativeListSymbols.Contains(symbol))
            {
                _builder.Append(name);
                return;
            }
            if (symbol != null && _valueParameterSymbols.Contains(symbol))
            {
                _builder.Append(name);
                return;
            }
            if (symbol != null && _pointerParameterSymbols.Contains(symbol) && IsBoundSymbol(identifier))
            {
                _builder.Append(name + "_ptr");
                return;
            }
            base.TranslateIdentifier(identifier);
        }

        protected override void TranslateAssignment(AssignmentExpressionSyntax assignment)
        {
            string op = assignment.OperatorToken.Text;
            if (assignment.Left is IdentifierNameSyntax aliasTarget
                && SymbolHelper.GetBoundSymbol(_semanticModel, aliasTarget) is { } aliasSymbol
                && _nativeArrayAliases.ContainsKey(aliasSymbol))
            {
                AppendIndent();
                _builder.AppendLine($"/*{UnsupportedMarkers.Stmt}ArrayAliasReassignment*/");
                return;
            }
            if (op == "=" && assignment.Right.IsKind(SyntaxKind.DefaultLiteralExpression)
                && NativeArrayStorageName(assignment.Left) is { } defaultedField
                && SymbolHelper.GetBoundSymbol(_semanticModel, assignment.Left) is IFieldSymbol
                && ContextScalarFieldsByReference)
            {
                _builder.Append(NativeArrayViewAccess.View(defaultedField)).Append(" = {};");
                return;
            }
            if ((HasSideEffects(assignment.Left, _semanticModel) || HasSideEffects(assignment.Right, _semanticModel))
                && op != "??=")
            {
                string target = CaptureExpression(assignment.Left);
                string rhs = CaptureExpression(assignment.Right);
                _builder.Append("([&]() { auto&& __ej_target = ").Append(target)
                    .Append("; ");
                if (op == "=")
                {
                    _builder.Append("auto __ej_rhs = ").Append(rhs)
                        .Append("; return __ej_target = __ej_rhs; }())");
                }
                else if (op == ">>>=")
                {
                    _builder.Append("auto __ej_rhs = ").Append(rhs)
                        .Append("; return entjoy_unsigned_right_shift_assign(__ej_target, __ej_rhs); }())");
                }
                else if (op is "/=" or "%=")
                {
                    _builder.Append("auto __ej_rhs = ").Append(rhs)
                        .Append("; return ").Append(op == "/=" ? "entjoy_div_assign" : "entjoy_mod_assign")
                        .Append("(__ej_target, __ej_rhs); }())");
                }
                else
                {
                    _builder.Append("auto __ej_old = __ej_target; auto __ej_rhs = ").Append(rhs)
                        .Append("; return __ej_target = (__ej_old ").Append(op.Substring(0, op.Length - 1))
                        .Append(" __ej_rhs); }())");
                }
                return;
            }
            if (op == ">>>=")
            {
                string left = CaptureExpression(assignment.Left);
                string right = CaptureExpression(assignment.Right);
                _builder.Append("entjoy_unsigned_right_shift_assign(").Append(left).Append(", ").Append(right).Append(")");
                return;
            }
            if (op is "/=" or "%=")
            {
                string left = CaptureExpression(assignment.Left);
                string right = CaptureExpression(assignment.Right);
                _builder.Append(op == "/=" ? "entjoy_div_assign" : "entjoy_mod_assign")
                    .Append("(").Append(left).Append(", ").Append(right).Append(")");
                return;
            }
            if (assignment.Left is IdentifierNameSyntax id)
            {
                string name = id.Identifier.Text;
                var symbol = SymbolHelper.GetBoundSymbol(_semanticModel, id);
                if (symbol != null && _nativeArrayListSymbols.Contains(symbol))
                    _builder.Append(ContextScalarFieldsByReference ? NativeArrayViewAccess.View(name) : name);
                else if (symbol != null && _nativeListSymbols.Contains(symbol))
                    _builder.Append(name);
                else if (symbol != null && _valueParameterSymbols.Contains(symbol))
                    _builder.Append(name);
                else if (symbol != null && _pointerParameterSymbols.Contains(symbol) && IsBoundSymbol(id))
                    _builder.Append(name + "_ptr");
                else
                    TranslateExpression(assignment.Left);
            }
            else
            {
                TranslateExpression(assignment.Left);
            }

            _builder.Append(' ').Append(assignment.OperatorToken.Text).Append(' ');
            TranslateExpression(assignment.Right);
        }

        /// <summary>
        /// 把成员访问的"接收者"归一化为字段名：`X` 与 `this.X` 都返回 "X"。
        ///
        /// `this.X` 是合法的 C# 字段访问（局部变量遮蔽同名字段时必须这样写）。旧实现只认裸标识符
        /// ⇒ `this.X` 落到基类的 `default:` 分支，产出 `/*__ENTJOY_UNSUPPORTED_EXPR__ThisExpression*/`
        /// 且 `this.X` 的符号就是字段，不存在遮蔽歧义。
        /// </summary>
        protected static string SimpleMemberName(ExpressionSyntax? expression)
            => expression switch
            {
                IdentifierNameSyntax identifier => identifier.Identifier.Text,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } thisAccess
                    => thisAccess.Name.Identifier.Text,
                _ => null
            };

        protected override void TranslateStatement(StatementSyntax statement)
        {
            if (statement is BreakStatementSyntax breakStatement
                && TryGetPatternSwitchExitLabel(breakStatement, out var patternSwitchExit))
            {
                AppendIndent();
                _builder.Append("goto ").Append(patternSwitchExit).AppendLine(";");
                return;
            }
            if (statement is ForEachStatementSyntax forEach && TryTranslateNativeArrayForEach(forEach))
                return;

            // `unchecked { ... }` 按普通块发出；`checked { }` 无法在 C++ 中表达"溢出即抛"，继续发标记。
            if (statement is CheckedStatementSyntax uncheckedStmt
                && uncheckedStmt.Keyword.IsKind(SyntaxKind.UncheckedKeyword))
            {
                TranslateBlock(uncheckedStmt.Block, skipOuterBraces: false);
                return;
            }

            // ② `switch` 语句（仅常量 case + 整数/字符/布尔选择子）→ C++ `switch`。语义依据：
            //    C# 要求每个 section 以 break/goto/return/throw 结束（空 section 可穿透），
            //    其余形态（模式 case、枚举/字符串选择子、非常量 case）返回 false ⇒ 基类发标记。
            if (statement is SwitchStatementSyntax switchStmt && TryTranslateSwitchStatement(switchStmt))
                return;

            base.TranslateStatement(statement);
        }

        internal bool TryBuildNativeArrayForEach(ForEachStatementSyntax forEach,
            out string header, out string itemDeclaration, out string indexName)
        {
            header = itemDeclaration = indexName = null;
            if (!SupportsNativeArrayForEach || forEach.AwaitKeyword.RawKind != 0) return false;
            var collectionType = _semanticModel.GetTypeInfo(forEach.Expression).Type;
            if (collectionType == null
                || !NativeTranspiler.IsEntJoyContainerNamed(collectionType, Config.NativeArray)) return false;
            string? fieldName = NativeArrayStorageName(forEach.Expression);
            if (fieldName == null) return false;
            var elementType = _semanticModel.GetTypeInfo(forEach.Type).Type;
            if (elementType == null || elementType.TypeKind == TypeKind.Error) return false;
            string elementCpp = NativeTranspiler.MapCSharpTypeToCpp(elementType);
            if (string.IsNullOrWhiteSpace(elementCpp) || elementCpp.Contains(UnsupportedMarkers.Prefix)) return false;
            var usedNames = new HashSet<string>(forEach.SyntaxTree.GetRoot().DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText));
            string candidate = "__entjoy_foreach_index";
            while (!usedNames.Add(candidate)) candidate += "_";
            indexName = candidate;
            header = $"for (int {indexName} = 0; {indexName} < {NativeArrayLength(fieldName)}; ++{indexName})";
            itemDeclaration = $"{elementCpp} {forEach.Identifier.ValueText} = {NativeArrayData(fieldName)}[{indexName}];";
            return true;
        }

        private bool TryTranslateNativeArrayForEach(ForEachStatementSyntax forEach)
        {
            if (!TryBuildNativeArrayForEach(forEach, out var header, out var itemDeclaration, out _)) return false;
            AppendIndent();
            _builder.AppendLine(header);
            AppendIndent();
            _builder.AppendLine("{");
            _indentLevel++;
            AppendIndent();
            _builder.AppendLine(itemDeclaration);
            TranslateStatement(forEach.Statement);
            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            return true;
        }

    }
}
