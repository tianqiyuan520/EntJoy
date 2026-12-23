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
    public partial class StatementTranslator
    {

        protected virtual void TranslateLocalDeclaration(LocalDeclarationStatementSyntax localDecl)
        {
            AppendIndent();
            var type = ResolveLocalType(localDecl.Declaration.Type, localDecl.Declaration.Variables);
            if (type == null)
            {
                // 类型解析不出来时不能抛：抛出去只会变成 NT026 生成器崩溃。
                // 发标记让构建期显式失败，消息里指明改法。
                _builder.AppendLine($"/*{UnsupportedMarkers.Stmt}LocalTypeUnresolved*/");
                return;
            }
            var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
            // `ref T x = ref expr;` → C++ `T& x = expr;`（通解：引用即引用，无需写回）
            bool byRef = localDecl.Declaration.Type is RefTypeSyntax;
            for (int i = 0; i < localDecl.Declaration.Variables.Count; i++)
            {
                var variable = localDecl.Declaration.Variables[i];
                if (i > 0) _builder.Append(", ");
                if (i == 0)
                {
                    _builder.Append(cppType);
                    if (byRef) _builder.Append('&');
                    _builder.Append(' ');
                }
                _builder.Append(variable.Identifier.Text);
                var initializer = variable.Initializer?.Value is RefExpressionSyntax refExpr
                    ? refExpr.Expression
                    : variable.Initializer?.Value;
                if (initializer != null)
                {
                    _builder.Append(" = ");
                    if (initializer is ObjectCreationExpressionSyntax objectCreation)
                    {
                        _builder.Append(cppType).Append('(');
                        var args = objectCreation.ArgumentList?.Arguments ?? new SeparatedSyntaxList<ArgumentSyntax>();
                        for (int j = 0; j < args.Count; j++)
                        {
                            if (j > 0) _builder.Append(", ");
                            TranslateExpression(args[j].Expression);
                        }
                        _builder.Append(')');
                    }
                    else
                    {
                        TranslateExpression(initializer);
                    }
                }
            }
            _builder.AppendLine(";");
        }

        protected virtual void TranslateForStatement(ForStatementSyntax forStmt)
        {
            if (!AppendForStatementHeader(forStmt)) return;
            if (forStmt.Statement is BlockSyntax block)
                TranslateBlock(block, skipOuterBraces: false);
            else if (forStmt.Statement is EmptyStatementSyntax)
            {
                _indentLevel++;
                AppendIndent();
                _builder.AppendLine(";");
                _indentLevel--;
            }
            else
            {
                _indentLevel++;
                TranslateStatement(forStmt.Statement);
                _indentLevel--;
            }
        }

        /// <summary>Captures only the C++ for-header at the current indentation without emitting its body.</summary>
        internal string CaptureForStatementHeader(ForStatementSyntax forStmt)
        {
            var before = _builder.Length;
            AppendForStatementHeader(forStmt);
            var text = _builder.ToString(before, _builder.Length - before);
            _builder.Length = before;
            return text;
        }

        private bool AppendForStatementHeader(ForStatementSyntax forStmt)
        {
            AppendIndent();
            _builder.Append("for (");
            if (forStmt.Declaration != null)
            {
                var type = ResolveLocalType(forStmt.Declaration.Type, forStmt.Declaration.Variables);
                if (type == null)
                {
                    // 同上：无法解析就发标记，不抛异常。
                    _builder.AppendLine($"/*{UnsupportedMarkers.Stmt}ForTypeUnresolved*/");
                    return false;
                }
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                for (int i = 0; i < forStmt.Declaration.Variables.Count; i++)
                {
                    var v = forStmt.Declaration.Variables[i];
                    if (i > 0) _builder.Append(", ");
                    _builder.Append($"{cppType} {v.Identifier.Text}");
                    if (v.Initializer != null)
                    {
                        _builder.Append(" = ");
                        TranslateForVariableInitializer(v, v.Initializer.Value);
                    }
                }
            }
            else if (forStmt.Initializers.Count > 0)
            {
                for (int i = 0; i < forStmt.Initializers.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateExpression(forStmt.Initializers[i]);
                }
            }
            _builder.Append("; ");

            if (forStmt.Condition != null)
                TranslateExpression(forStmt.Condition);
            _builder.Append("; ");

            if (forStmt.Incrementors.Count > 0)
            {
                for (int i = 0; i < forStmt.Incrementors.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateDiscardedValue(forStmt.Incrementors[i]);
                }
            }
            _builder.AppendLine(")");
            return true;
        }

        protected virtual void TranslateForVariableInitializer(VariableDeclaratorSyntax variable,
            ExpressionSyntax initializer)
            => TranslateExpression(initializer);

        protected virtual void TranslateExpressionStatement(ExpressionStatementSyntax exprStmt)
        {
            AppendIndent();
            TranslateDiscardedValue(exprStmt.Expression);
            _builder.AppendLine(";");
        }

        /// <summary>转译一个值被丢弃的表达式（语句体、for 增量）：默认与普通转译相同。</summary>
        protected virtual void TranslateDiscardedValue(ExpressionSyntax expr) => TranslateExpression(expr);

        protected virtual void TranslateReturnStatement(ReturnStatementSyntax returnStmt)
        {
            if (returnStmt.Expression == null && _voidReturnReplacement != null)
            {
                AppendIndent();
                if (_markNestedVoidReturns && IsInsideLoop(returnStmt))
                    _builder.AppendLine($"{{ /*{UnsupportedMarkers.Stmt}Cpp_ReturnInsideNestedLoop*/ }}");
                else
                    _builder.AppendLine(_voidReturnReplacement);
                return;
            }
            AppendIndent();
            _builder.Append("return");
            if (returnStmt.Expression != null)
            {
                _builder.Append(' ');
                TranslateExpression(returnStmt.Expression);
            }
            _builder.AppendLine(";");
        }

        private static bool IsInsideLoop(ReturnStatementSyntax returnStmt)
        {
            foreach (var ancestor in returnStmt.Ancestors())
            {
                if (ancestor is ForStatementSyntax || ancestor is ForEachStatementSyntax
                    || ancestor is WhileStatementSyntax || ancestor is DoStatementSyntax)
                    return true;
                if (ancestor is MethodDeclarationSyntax || ancestor is LocalFunctionStatementSyntax)
                    return false;
            }
            return false;
        }

        protected virtual void TranslateIfStatement(IfStatementSyntax ifStmt)
            => TranslateIfStatement(ifStmt, emitBranchHints: true);

        protected void TranslateIfStatement(IfStatementSyntax ifStmt, bool emitBranchHints)
        {
            var (innerCondition, hintKind) = ExtractHintFromCondition(ifStmt.Condition);

            AppendIndent();
            _builder.Append("if (");
            TranslateExpression(innerCondition);

            // Hint.Likely → `if (cond) [[likely]]` ; Hint.Unlikely → `if (cond) [[unlikely]]`
            // [[likely]] / [[unlikely]] 是 C++20 statement attribute，置于 true-branch 前
            if (emitBranchHints && hintKind == HintKind.Likely)
                _builder.AppendLine(") [[likely]]");
            else if (emitBranchHints && hintKind == HintKind.Unlikely)
                _builder.AppendLine(") [[unlikely]]");
            else
                _builder.AppendLine(")");

            if (ifStmt.Statement is BlockSyntax block)
                TranslateBlock(block, skipOuterBraces: false);
            else
            {
                _indentLevel++;
                TranslateStatement(ifStmt.Statement);
                _indentLevel--;
            }

            if (ifStmt.Else != null)
            {
                AppendIndent();
                _builder.AppendLine("else");
                if (ifStmt.Else.Statement is BlockSyntax elseBlock)
                    TranslateBlock(elseBlock, skipOuterBraces: false);
                else
                {
                    _indentLevel++;
                    TranslateStatement(ifStmt.Else.Statement);
                    _indentLevel--;
                }
            }
        }

        protected virtual bool EnableBranchlessSimpleIfRewrite() => true;

        protected virtual void TranslateDoStatement(DoStatementSyntax doStmt)
        {
            AppendIndent();
            _builder.AppendLine("do");
            if (doStmt.Statement is BlockSyntax block)
                TranslateBlock(block, skipOuterBraces: false);
            else
            {
                _indentLevel++;
                TranslateStatement(doStmt.Statement);
                _indentLevel--;
            }
            AppendIndent();
            _builder.Append("while (");
            TranslateExpression(doStmt.Condition);
            _builder.AppendLine(");");
        }

        protected virtual void TranslateWhileStatement(WhileStatementSyntax whileStmt)
        {
            AppendIndent();
            _builder.Append("while (");
            TranslateExpression(whileStmt.Condition);
            _builder.AppendLine(")");

            if (whileStmt.Statement is BlockSyntax block)
                TranslateBlock(block, skipOuterBraces: false);
            else
            {
                _indentLevel++;
                TranslateStatement(whileStmt.Statement);
                _indentLevel--;
            }
        }
    }
}
