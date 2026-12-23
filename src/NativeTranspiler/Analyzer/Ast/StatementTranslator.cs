using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// 通用 AST 语句分析/直译基类（AST 分析层的根本类；C++ 与 ISPC 共用的通用基类。
    /// C++/ISPC 均为其具体子类，覆盖点通过 protected virtual 展开；新增后端 = 派生 + 按需 override。
    ///
    /// 继承层级 & virtual 覆盖关系（维护覆盖点时应同步此表）：
    /// StatementTranslator（本类，通用 AST 直译/AST 分析）
    /// └─ IspcStatementTranslator（ISPC 后端）
    /// override: TranslateIdentifier / EnableBranchlessSimpleIfRewrite → false / TranslateIfStatement /
    /// TranslateLocalDeclaration / TranslateObjectCreation / TranslateCastExpression /
    /// └─ IspcChunkStatementTranslator（ISPC chunk 后端，sealed）
    /// override: TranslateLocalDeclaration / TranslateForStatement / TranslateIdentifier /
    /// TranslateMemberAccess / TranslateElementAccess / TranslateExpressionStatement /
    /// TranslateAssignment
    /// </summary>
    public partial class StatementTranslator
    {
        protected readonly SemanticModel _semanticModel;
        protected readonly StringBuilder _builder = new();
        protected readonly bool _useFastMath;
        protected readonly NativeTranspiler.SimdMathPrecision? _mathPrecision;
        protected int _indentLevel = 0;
        private string? _voidReturnReplacement;
        private bool _markNestedVoidReturns;

        internal void LowerVoidReturns(string replacement, bool markNestedAsUnsupported)
        {
            _voidReturnReplacement = replacement;
            _markNestedVoidReturns = markNestedAsUnsupported;
        }

        public StatementTranslator(SemanticModel semanticModel, bool useFastMath = false,
            NativeTranspiler.SimdMathPrecision? mathPrecision = null)
        {
            _semanticModel = semanticModel;
            _useFastMath = useFastMath;
            _mathPrecision = mathPrecision;
        }

        public string Translate(BlockSyntax? block)
        {
            if (block == null) return "";
            TranslateBlock(block, skipOuterBraces: true);
            return _builder.ToString();
        }

        /// <summary>把单个表达式转译为 C++ 源码字符串（供表达式体方法 `=> expr` 使用）。</summary>
        public string TranslateExpressionToString(ExpressionSyntax expr)
        {
            TranslateExpression(expr);
            return _builder.ToString();
        }

        /// <summary>
        /// 转译一条语句（不构造脱离语法树的 <c>BlockSyntax</c>）。
        ///
        /// ⚠ 调用点若为了"统一成 Block"而用 <c>SyntaxFactory.Block(stmt)</c> 包一层，
        /// 里面的节点会脱离原语法树 ⇒ 语义模型的 <c>GetTypeInfo</c> 抛
        /// <c>ArgumentException: 语法节点不在语法树中</c>（整个生成器崩成 NT026）。
        /// 非 Block 的循环体请走这里。
        /// </summary>
        public string TranslateSingleStatement(StatementSyntax statement)
        {
            if (statement == null) return "";
            TranslateStatement(statement);
            return _builder.ToString();
        }

        /// <summary>转译一条表达式并返回独立译文（缓冲区回退到调用前，供拼装片段）。</summary>
        public string CaptureExpression(ExpressionSyntax expr)
        {
            int before = _builder.Length;
            TranslateExpression(expr);
            string text = _builder.ToString(before, _builder.Length - before);
            _builder.Length = before;
            return text;
        }

        /// <summary>转译一条语句并返回独立译文（缓冲区回退到调用前，供拼装片段）。</summary>
        public string CaptureStatement(StatementSyntax statement)
        {
            int before = _builder.Length;
            TranslateStatement(statement);
            string text = _builder.ToString(before, _builder.Length - before);
            _builder.Length = before;
            return text;
        }

        protected void AppendIndent() => _builder.Append(new string(' ', _indentLevel * 4));

        protected virtual void TranslateStatement(StatementSyntax statement)
        {
            switch (statement)
            {
                case BlockSyntax block:
                    TranslateBlock(block, skipOuterBraces: false);
                    break;
                case LocalDeclarationStatementSyntax localDecl:
                    TranslateLocalDeclaration(localDecl);
                    break;
                case ForStatementSyntax forStmt:
                    TranslateForStatement(forStmt);
                    break;
                case ExpressionStatementSyntax exprStmt:
                    TranslateExpressionStatement(exprStmt);
                    break;
                case ReturnStatementSyntax returnStmt:
                    TranslateReturnStatement(returnStmt);
                    break;
                case EmptyStatementSyntax empty:
                    AppendIndent();
                    _builder.AppendLine(";");
                    break;
                case IfStatementSyntax ifStmt:
                    TranslateIfStatement(ifStmt);
                    break;
                case WhileStatementSyntax whileStmt:
                    TranslateWhileStatement(whileStmt);
                    break;
                case DoStatementSyntax doStmt:
                    TranslateDoStatement(doStmt);
                    break;
                case BreakStatementSyntax breakStmt:
                    AppendIndent();
                    _builder.AppendLine("break;");
                    break;
                case ContinueStatementSyntax continueStmt:
                    AppendIndent();
                    _builder.AppendLine("continue;");
                    break;
                case UnsafeStatementSyntax unsafeStmt:
                    // `unsafe { ... }` 只是 C# 的编译期许可（无运行期语义）⇒ 按普通块翻译。
                    // 旧实现落到 default 分支发 `__ENTJOY_UNSUPPORTED_STMT__UnsafeStatement` 标记，
                    // 把"完全可译"的代码打成构建失败（块内真的是不支持的构造时，各自照常发标记）。
                    TranslateBlock(unsafeStmt.Block, skipOuterBraces: false);
                    break;
                default:
                    // 未支持的语句一律写唯一标记：构建期扫描到即失败。
                    // （静默丢弃语句会生成"少了一句"的 C++；若被丢的是非 void 函数的唯一 return，
                    //   则生成空函数体 = C++ UB —— 历史上 `unchecked { }` 就是这样炸的。）
                    AppendIndent();
                    _builder.AppendLine($"// {UnsupportedMarkers.Stmt}{statement.Kind()}");
                    break;
            }
        }

        protected virtual void TranslateBlock(BlockSyntax block, bool skipOuterBraces)
        {
            if (!skipOuterBraces)
            {
                AppendIndent();
                _builder.AppendLine("{");
                _indentLevel++;
            }

            foreach (var stmt in block.Statements)
                TranslateStatement(stmt);

            if (!skipOuterBraces)
            {
                _indentLevel--;
                AppendIndent();
                _builder.AppendLine("}");
            }
        }

        /// <summary>
        /// 解析局部声明的 C# 类型（修复）：优先类型语法节点的语义类型，为 null 时回退到声明符号的类型。
        /// `ref T x = ref expr;` 在 `Nullable=enable` 的工程里 `GetTypeInfo(Type).Type` 会返回 null ——
        /// </summary>
        private ITypeSymbol? ResolveLocalType(TypeSyntax typeSyntax, SeparatedSyntaxList<VariableDeclaratorSyntax> variables)
        {
            var t = _semanticModel.GetTypeInfo(typeSyntax).Type;
            if (t != null) return t;
            foreach (var v in variables)
                if (_semanticModel.GetDeclaredSymbol(v) is ILocalSymbol ls && ls.Type != null) return ls.Type;
            return null;
        }

        /// <summary>
        /// Detects whether an if-statement condition is wrapped in <c>Hint.Likely(…)</c>
        /// or <c>Hint.Unlikely(…)</c>, and if so returns the inner condition and which
        /// hint was used.
        /// </summary>
        protected enum HintKind { None, Likely, Unlikely }

        protected (ExpressionSyntax inner, HintKind kind) ExtractHintFromCondition(ExpressionSyntax condition)
        {
            if (condition is InvocationExpressionSyntax inv)
            {
                var sym = _semanticModel.GetSymbolInfo(inv);
                if (sym.Symbol is IMethodSymbol m && m.ContainingType?.ToDisplayString() == "EntJoy.Hint")
                {
                    if (m.Name == Config.Likely && inv.ArgumentList.Arguments.Count > 0)
                        return (inv.ArgumentList.Arguments[0].Expression, HintKind.Likely);
                    if (m.Name == Config.Unlikely && inv.ArgumentList.Arguments.Count > 0)
                        return (inv.ArgumentList.Arguments[0].Expression, HintKind.Unlikely);
                }
            }
            return (condition, HintKind.None);
        }


    }
}
