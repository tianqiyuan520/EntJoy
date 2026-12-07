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
    /// 指针语义层：把 C# 的数组/字段访问翻成 `_ptr` / `_length` 形态。
    /// </summary>
    /// <remarks>
    /// ISPC 后端**继承**本类（`IspcStatementTranslator : CppPointerStatementTranslator`），
    /// 复用的是 11 个覆写方法背后的指针语义，不是偶然耦合：ISPC 语法本就属 C 家族。
    /// 因此这里改行为会同时影响 C++ 与 ISPC 两个后端 —— 改动必须两个后端的产物一起看。
    /// </remarks>
    public class CppPointerStatementTranslator : StatementTranslator
    {
        /// <summary>表达式是否含副作用（赋值 / ++ / -- / 调用 / 对象创建 / await）。两个后端共用。</summary>
        protected static bool HasSideEffects(ExpressionSyntax expression)
        {
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax:
                    case InvocationExpressionSyntax:
                    case ObjectCreationExpressionSyntax:
                    case Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax:
                        return true;
                    case PrefixUnaryExpressionSyntax prefix
                        when prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                          || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression):
                        return true;
                    case PostfixUnaryExpressionSyntax postfix
                        when postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression)
                          || postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression):
                        return true;
                }
            }
            return false;
        }

        protected readonly HashSet<string> _valueParameterNames;
        protected readonly HashSet<string> _pointerParameterNames;
        protected readonly HashSet<string> _nativeArrayListNames;
        protected readonly HashSet<string> _nativeListNames;
        private readonly HashSet<ISymbol> _boundSymbols = new(SymbolEqualityComparer.Default);
        protected virtual bool EmitLoopUnrollHints => true;

        protected override void TranslateForStatement(ForStatementSyntax forStmt)
        {
            if (EmitLoopUnrollHints && IsSmallFixedLoop(forStmt))
            {
                _builder.AppendLine("#if defined(__clang__)");
                _builder.AppendLine("#pragma clang loop unroll(full)");
                _builder.AppendLine("#endif");
            }
            base.TranslateForStatement(forStmt);
        }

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
            : base(semanticModel, useFastMath)
        {
            _valueParameterNames = new HashSet<string>();
            _pointerParameterNames = new HashSet<string>();
            _nativeArrayListNames = new HashSet<string>();
            _nativeListNames = new HashSet<string>();
            _boundSymbols.UnionWith(method.Parameters);

            foreach (var p in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(p.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.NativeList))
                        _nativeListNames.Add(p.Name);
                    else
                        _nativeArrayListNames.Add(p.Name);
                }
                else if (p.Type is IPointerTypeSymbol)
                    _pointerParameterNames.Add(p.Name);
                else
                    _valueParameterNames.Add(p.Name);
            }
        }

        public CppPointerStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct, bool useFastMath = false)
            : base(semanticModel, useFastMath)
        {
            _valueParameterNames = new HashSet<string>();
            _pointerParameterNames = new HashSet<string>();
            _nativeArrayListNames = new HashSet<string>();
            _nativeListNames = new HashSet<string>();

            var fields = jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic);
            _boundSymbols.UnionWith(fields);
            foreach (var f in fields)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(f.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(f.Type, Config.NativeList))
                        _nativeListNames.Add(f.Name);
                    else
                        _nativeArrayListNames.Add(f.Name);
                }
                else if (f.Type is IPointerTypeSymbol)
                    _pointerParameterNames.Add(f.Name);
                else
                    _valueParameterNames.Add(f.Name);
            }
        }

        protected bool IsBoundSymbol(SyntaxNode expression)
            => expression.SyntaxTree != _semanticModel.SyntaxTree
                || SymbolHelper.GetBoundSymbol(_semanticModel, expression) is ISymbol symbol && _boundSymbols.Contains(symbol);

        protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            string name = identifier.Identifier.Text;
            if (TryInlineConstant(identifier)) return;

            if (_nativeArrayListNames.Contains(name) || _nativeListNames.Contains(name))
            {
                _builder.Append(name);
                return;
            }
            if (_valueParameterNames.Contains(name))
            {
                _builder.Append(name);
                return;
            }
            if (_pointerParameterNames.Contains(name) && IsBoundSymbol(identifier))
            {
                _builder.Append(name + "_ptr");
                return;
            }
            base.TranslateIdentifier(identifier);
        }

        /// <summary>右值译文是否引用了目标这个存储（按目标最内层标识符名判断）。</summary>
        private static bool MentionsSameStorage(ExpressionSyntax target, string rhsText)
        {
            var root = target.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().FirstOrDefault();
            return root != null && rhsText.IndexOf(root.Identifier.Text, StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// 左值是否可安全重复发出：译文里出现两次，任何带副作用的子表达式（调用、赋值、自增自减、new、await）
        /// 都会因此求值两遍。
        /// </summary>
        private static bool IsReEvaluationSafe(ExpressionSyntax target)
            => !target.DescendantNodesAndSelf().Any(n => n
                is InvocationExpressionSyntax
                or AssignmentExpressionSyntax
                or ObjectCreationExpressionSyntax
                or AwaitExpressionSyntax
                or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression }
                or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression });

        /// <summary>
        /// 值被丢弃时不需要 lambda 携带旧值：可安全重复求值的左值上，自增/自减/复合赋值直接发赋值形态，
        /// 省掉 `([&]() { … return …; }())` 这一整套包装。
        /// </summary>
        protected override void TranslateDiscardedValue(ExpressionSyntax expr)
        {
            if (EnableWrapSafeIntArithmetic && TryEmitDiscardedStep(expr)) return;
            base.TranslateDiscardedValue(expr);
        }

        private bool TryEmitDiscardedStep(ExpressionSyntax expr)
        {
            ExpressionSyntax? target = null;
            string? op = null;
            string? rhs = null;
            bool adding = false;
            if (expr is PostfixUnaryExpressionSyntax post
                && (post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression)))
            {
                target = post.Operand;
                adding = post.IsKind(SyntaxKind.PostIncrementExpression);
            }
            else if (expr is PrefixUnaryExpressionSyntax pre
                && (pre.IsKind(SyntaxKind.PreIncrementExpression) || pre.IsKind(SyntaxKind.PreDecrementExpression)))
            {
                target = pre.Operand;
                adding = pre.IsKind(SyntaxKind.PreIncrementExpression);
            }
            else if (expr is AssignmentExpressionSyntax asg && asg.OperatorToken.Text is "+=" or "-=" or "*=")
            {
                // 短形态把"读目标"和"算右值"塞进同一个表达式，二者无先后保证；
                // 右值可能有写入（调用/赋值/自增减）或引用目标本身时，退回 lambda（先读旧值再算右值）。
                if (!IsReEvaluationSafe(asg.Right)) return false;
                target = asg.Left;
                op = asg.OperatorToken.Text.Substring(0, 1);
                rhs = CaptureExpression(asg.Right);
                if (MentionsSameStorage(target, rhs)) return false;
            }

            if (target == null || !IsReEvaluationSafe(target)) return false;
            if (!CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(target), out var signed, out var unsigned)) return false;

            string left = CppIntegerSemantics.CastOperand(CaptureExpression(target));
            _builder.Append(left).Append(" = (").Append(signed).Append(")((").Append(unsigned).Append(')').Append(left);
            if (rhs != null)
                _builder.Append(' ').Append(op).Append(" (").Append(unsigned).Append(')').Append(CppIntegerSemantics.CastOperand(rhs));
            else
                _builder.Append(' ').Append(adding ? '+' : '-').Append(" 1u");
            _builder.Append(')');
            return true;
        }

        protected override void TranslateAssignment(AssignmentExpressionSyntax assignment)
        {
            string op = assignment.OperatorToken.Text;
            if (EnableWrapSafeIntArithmetic && op is "+=" or "-=" or "*="
                && CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(assignment.Left), out var signed, out var unsigned))
            {
                string target = CaptureExpression(assignment.Left);
                string rhs = CaptureExpression(assignment.Right);
                _builder.Append("([&]() { auto&& __ej_target = ").Append(CppIntegerSemantics.CastOperand(target))
                    .Append("; ").Append(signed).Append(" __ej_old = __ej_target; auto __ej_rhs = ")
                    .Append(CppIntegerSemantics.CastOperand(rhs))
                    .Append("; return __ej_target = (").Append(signed).Append(")((").Append(unsigned)
                    .Append(")__ej_old ").Append(op[0]).Append(" (").Append(unsigned).Append(")__ej_rhs); }())");
                return;
            }
            if (assignment.Left is IdentifierNameSyntax id)
            {
                string name = id.Identifier.Text;
                if (_nativeArrayListNames.Contains(name) || _nativeListNames.Contains(name))
                    _builder.Append(name);
                else if (_valueParameterNames.Contains(name))
                    _builder.Append(name);
                else if (_pointerParameterNames.Contains(name) && IsBoundSymbol(id))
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

        /// <summary>该成员访问是否处于"纯读"上下文（不是赋值/复合赋值的左值、也不是自增自减的操作数）。
        /// 只有纯读才可换成返回值访问器；其余一律保留返回引用的访问器。</summary>
        private static bool IsReadContext(MemberAccessExpressionSyntax memberAccess)
        {
            switch (memberAccess.Parent)
            {
                case AssignmentExpressionSyntax assign when assign.Left == memberAccess:
                    return false;
                case PrefixUnaryExpressionSyntax pre
                    when (pre.IsKind(SyntaxKind.PreIncrementExpression)
                       || pre.IsKind(SyntaxKind.PreDecrementExpression))
                    && pre.Operand == memberAccess:
                    return false;
                case PostfixUnaryExpressionSyntax post
                    when (post.IsKind(SyntaxKind.PostIncrementExpression)
                       || post.IsKind(SyntaxKind.PostDecrementExpression))
                    && post.Operand == memberAccess:
                    return false;
                default:
                    return true;
            }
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
            // ① `unchecked { ... }`：C# 默认语义就是 unchecked，而本路径的 int `+ - *`／一元负号
            //    本来就按 `(unsigned)` 环绕发（EnableWrapSafeIntArithmetic）⇒ 等价于普通块。
            //    ⚠ 实体路径（CppEntityStatementTranslator，wrap-safe = false）不满足前提：
            //      那边的算术是裸 C++（有符号溢出 UB）⇒ 由本属性保证仍走标记。
            //    ⚠ `checked { }` 必须继续发标记：C++ 无法表达"溢出即抛"。
            if (EnableWrapSafeIntArithmetic
                && statement is CheckedStatementSyntax uncheckedStmt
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

        /// <summary>
        /// `switch` 语句 → C++ `switch`（仅常量 case + 整数/字符/布尔选择子）。任何不确定的形态
        /// 都返回 false，由基类写唯一标记让构建失败（绝不静默降级）。
        /// </summary>
        private bool TryTranslateSwitchStatement(SwitchStatementSyntax switchStmt)
        {
            var selectorType = _semanticModel.GetTypeInfo(switchStmt.Expression).Type;
            if (selectorType == null || !IsSwitchableSelectorType(selectorType))
                return false;

            foreach (var section in switchStmt.Sections)
            {
                foreach (var label in section.Labels)
                {
                    if (label is DefaultSwitchLabelSyntax)
                        continue;
                    if (label is not CaseSwitchLabelSyntax caseLabel)
                        return false;   // 模式 case（`case int x when ...`）/ `case var`
                    if (!_semanticModel.GetConstantValue(caseLabel.Value).HasValue)
                        return false;   // 非常量 case 值：C++ 要求整型常量表达式
                }
            }

            AppendIndent();
            _builder.Append("switch (");
            TranslateExpression(switchStmt.Expression);
            _builder.AppendLine(")");
            AppendIndent();
            _builder.AppendLine("{");
            _indentLevel++;
            foreach (var section in switchStmt.Sections)
            {
                foreach (var label in section.Labels)
                {
                    AppendIndent();
                    if (label is CaseSwitchLabelSyntax caseLabel)
                    {
                        _builder.Append("case ");
                        TranslateExpression(caseLabel.Value);
                        _builder.AppendLine(":");
                    }
                    else
                    {
                        _builder.AppendLine("default:");
                    }
                }

                _indentLevel++;
                foreach (var sectionStatement in section.Statements)
                    TranslateStatement(sectionStatement);
                _indentLevel--;
            }

            _indentLevel--;
            AppendIndent();
            _builder.AppendLine("}");
            return true;
        }

        private static bool IsSwitchableSelectorType(ITypeSymbol type)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_Char:
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                    return true;
                default:
                    return false;
            }
        }

        protected override void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            // `this.X` ≡ 裸字段访问 `X`：先归一到标识符翻译，与裸写形态逐字一致
            // （`X[k]` / `X.GetUnsafePtr()` / `X.Length` 都走与裸名相同的既定路径）。
            // `/*__ENTJOY_UNSUPPORTED_EXPR__ThisExpression*/`（构建失败，独立验收 C21）。
            if (memberAccess.Expression is ThisExpressionSyntax && memberAccess.Name is IdentifierNameSyntax thisMember)
            {
                if (_valueParameterNames.Contains(thisMember.Identifier.ValueText) && IsBoundSymbol(thisMember)
                    && memberAccess.SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.LookupSymbols(memberAccess.SpanStart, name: thisMember.Identifier.ValueText)
                        .Any(symbol => symbol is ILocalSymbol or IParameterSymbol))
                {
                    _builder.Append("(*").Append(thisMember.Identifier.ValueText).Append("_ptr)");
                    return;
                }
                TranslateIdentifier(thisMember);
                return;
            }

            var exprType = _semanticModel.GetTypeInfo(memberAccess.Expression).Type;
            string memberName = memberAccess.Name.Identifier.Text;

            bool isNativeArray = exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeArray);
            bool isNativeList = exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeList);

            if (isNativeArray)
            {
                string fieldName = SimpleMemberName(memberAccess.Expression);

                if (memberName == "Length")
                {
                    if (fieldName != null && _nativeArrayListNames.Contains(fieldName))
                        _builder.Append(fieldName + "_length");
                    else
                    {
                        TranslateExpression(memberAccess.Expression);
                        _builder.Append(".length()");
                    }
                    return;
                }
                // GetUnsafePtr 作为属性访问（虽然它是方法，但可能作为成员访问出现，这里只处理属性，方法走 TranslateInvocation）
                if (memberName == Config.GetUnsafePtr)
                {
                    // 不会进入这里，因为调用是 InvocationExpression，但以防万一
                    if (fieldName != null && _nativeArrayListNames.Contains(fieldName))
                        _builder.Append(fieldName + "_ptr");
                    else
                    {
                        TranslateExpression(memberAccess.Expression);
                        _builder.Append(".GetUnsafePtr()");
                    }
                    return;
                }
            }

            if (isNativeList)
            {
                if (memberName == "Length")
                {
                    TranslateExpression(memberAccess.Expression);
                    _builder.Append(".length()");
                    return;
                }
                if (memberName == "Capacity")
                {
                    TranslateExpression(memberAccess.Expression);
                    _builder.Append(".capacity()");
                    return;
                }
            }

            // 纯读上下文用值访问器 xr()/yr()：x()/y() 返回引用，会让 `float2 q = p[i]` 退化成两次 4 字节读。
            // float2/int2/uint2 都提供值访问器；赋值/复合赋值/自增减这类左值必须保留引用版本。
            if (memberName is "x" or "y" && IsReadContext(memberAccess))
            {
                TranslateExpression(memberAccess.Expression);
                _builder.Append(memberName == "x" ? ".xr()" : ".yr()");
                return;
            }

            base.TranslateMemberAccess(memberAccess);
        }

        protected override void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            var exprType = _semanticModel.GetTypeInfo(elementAccess.Expression).Type;
            if (exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeArray))
            {
                string fieldName = SimpleMemberName(elementAccess.Expression);

                if (fieldName != null && _nativeArrayListNames.Contains(fieldName))
                    _builder.Append(fieldName + "_ptr");
                else
                    TranslateExpression(elementAccess.Expression);

                var args = elementAccess.ArgumentList.Arguments;
                if (args.Count > 0)
                {
                    _builder.Append('[');
                    TranslateExpression(args[0].Expression);
                    _builder.Append(']');
                }
                else
                {
                    base.TranslateElementAccess(elementAccess);
                }
                return;
            }
            base.TranslateElementAccess(elementAccess);
        }

        protected override void TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            var symbolInfo = _semanticModel.GetSymbolInfo(invocation);
            if (symbolInfo.Symbol is IMethodSymbol methodSymbol)
            {
                // 新增：处理 NativeArray 的方法调用
                if (NativeTranspiler.IsEntJoyContainerNamed(methodSymbol.ContainingType, Config.NativeArray))
                {
                    if (methodSymbol.Name == Config.GetUnsafePtr)
                    {
                        // 获取调用目标，例如 Counts.GetUnsafePtr() 中的 Counts（也支持 this.Counts）
                        var targetExpr = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
                        string targetField = SimpleMemberName(targetExpr);
                        if (targetField != null && _nativeArrayListNames.Contains(targetField))
                        {
                            _builder.Append(targetField + "_ptr");
                        }
                        else
                        {
                            // 如果不是简单字段，回退到常规翻译
                            TranslateExpression(targetExpr);
                            _builder.Append(".GetUnsafePtr()");
                        }
                        return;
                    }
                    // 其他 NativeArray 方法（如果有）可以继续添加
                }

                // 处理 UnsafeUtility.ArrayElementAsRef<T>(void*, int)
                if (methodSymbol.ContainingType?.ToDisplayString() == "EntJoy.Collections.UnsafeUtility" &&
                    methodSymbol.Name == Config.ArrayElementAsRef)
                {
                    var args = invocation.ArgumentList.Arguments;
                    if (args.Count >= 2)
                    {
                        ITypeSymbol elementType = null;
                        if (methodSymbol.ReturnType is INamedTypeSymbol namedReturn && namedReturn.TypeArguments.Length > 0)
                            elementType = namedReturn.TypeArguments[0];
                        else if (methodSymbol.TypeArguments.Length > 0)
                            elementType = methodSymbol.TypeArguments[0];
                        else
                            elementType = _semanticModel.Compilation.GetSpecialType(SpecialType.System_Int32);

                        var cppElementType = NativeTranspiler.MapCSharpTypeToCpp(elementType);
                        _builder.Append("((").Append(cppElementType).Append("*)");
                        TranslateExpression(args[0].Expression);
                        _builder.Append(")[");
                        TranslateExpression(args[1].Expression);
                        _builder.Append(']');
                        return;
                    }
                    base.TranslateInvocation(invocation);
                    return;
                }

                // 处理 NativeList 的方法调用（Resize, Add 等）
                if (NativeTranspiler.IsEntJoyContainerNamed(methodSymbol.ContainingType, Config.NativeList))
                {
                    TranslateNativeListMethodCall(methodSymbol, invocation);
                    return;
                }

                // 其他情况交给基类（Math、Interlocked、用户自定义等）
                base.TranslateInvocation(invocation);
                return;
            }

            base.TranslateInvocation(invocation);
        }

        private void TranslateNativeListMethodCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            var memberAccess = (MemberAccessExpressionSyntax)invocation.Expression;
            TranslateExpression(memberAccess.Expression);
            _builder.Append('.').Append(method.Name).Append('(');
            var args = invocation.ArgumentList.Arguments;
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                if (method.Name == Config.Resize && i == 1)
                {
                    _builder.Append("static_cast<EntJoy::Collections::NativeArrayOptions>(");
                    TranslateExpression(args[i].Expression);
                    _builder.Append(')');
                }
                else
                {
                    TranslateExpression(args[i].Expression);
                }
            }
            _builder.Append(')');
        }

        // Wrap-safe int arithmetic (C# unchecked semantics)
        //   C# `int` ops wrap on overflow (unchecked by default); naive C++ `a*b`
        //   is signed-overflow UB — clang -O2 folds `x*2` / `-x` on INT_MIN to 0
        //   (EC10/FZ3 remainder path). Emit unsigned arithmetic (well-defined wrap)
        //   for int * + - and unary minus. Reinterpretation back to int is
        //   implementation-defined but bit-preserving on all supported compilers.
        //   ISPC subclasses disable this (ISPC has no `(unsigned)` cast).
        protected virtual bool EnableWrapSafeIntArithmetic => true;

        /// <summary>
        /// C++（Windows/LLP64）字面量后缀修正：C# 的 <c>long</c>/<c>ulong</c> 是 64 位，而 C++ 的
        /// <c>long</c>/<c>unsigned long</c> 是 32 位 ⇒ `1UL`/`1L` 必须译成 `1ULL`/`1LL`。
        ///
        /// 实测（框架自带样例可复现）：C# 写 `v | (1UL &lt;&lt; b)`（b 可达 32..63）→ 生成 C++ `1UL &lt;&lt; b`
        /// ⇒ clang 报 `shift count &gt;= width of type`（UB，实际按 `&amp; 31` 折叠）⇒ 掩码/位图静默写错
        /// （50,000 实体 enable 位图错 78%；`(1UL&lt;&lt;40)&gt;&gt;32` 由 256 变成 -4）。
        /// </summary>
        protected override string NormalizeNumericLiteral(string text)
            => CppNumericLiteral.NormalizeSuffix(text);

        /// <summary>C# 表达式类型（解析失败返回 <see cref="SpecialType.None"/>）。</summary>
        private SpecialType GetExpressionSpecialType(ExpressionSyntax expr)
            => SymbolHelper.GetBoundType(_semanticModel, expr)?.SpecialType ?? SpecialType.None;

        protected override void TranslateExpression(ExpressionSyntax expr)
        {
            ExpressionSyntax? incremented = expr switch
            {
                PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression) => prefix.Operand,
                PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression) => postfix.Operand,
                _ => null
            };
            if (EnableWrapSafeIntArithmetic && incremented != null
                && CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(incremented), out var signed, out var unsigned))
            {
                bool adding = expr.IsKind(SyntaxKind.PreIncrementExpression) || expr.IsKind(SyntaxKind.PostIncrementExpression);
                _builder.Append("([&]() { auto&& __ej_target = ")
                    .Append(CppIntegerSemantics.CastOperand(CaptureExpression(incremented)))
                    .Append("; ").Append(signed).Append(" __ej_old = __ej_target; __ej_target = (").Append(signed)
                    .Append(")((").Append(unsigned).Append(")__ej_old ").Append(adding ? "+" : "-").Append(" 1u); return ")
                    .Append(expr is PrefixUnaryExpressionSyntax ? "__ej_target" : "__ej_old").Append("; }())");
                return;
            }
            // 枚举取反保持底层整数位宽，C++ 对窄整数的默认提升会改变结果。
            if (expr is PrefixUnaryExpressionSyntax complement && complement.IsKind(SyntaxKind.BitwiseNotExpression)
                && _semanticModel.GetTypeInfo(expr).Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
            {
                _builder.Append('(').Append(NativeTranspiler.MapCSharpTypeToCpp(enumType)).Append(")(~(");
                TranslateExpression(complement.Operand);
                _builder.Append("))");
                return;
            }
            if (EnableWrapSafeIntArithmetic
                && expr is PrefixUnaryExpressionSyntax pre
                && pre.IsKind(SyntaxKind.UnaryMinusExpression))
            {
                if (CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(pre), out var negativeType, out var negativeUnsigned))
                {
                    string operand = CaptureExpression(pre.Operand);
                    _builder.Append('(').Append(negativeType).Append(")((").Append(negativeUnsigned).Append(")0 - (")
                        .Append(negativeUnsigned).Append(')').Append(CppIntegerSemantics.CastOperand(operand)).Append(')');
                    return;
                }
            }
            base.TranslateExpression(expr);
        }

        /// <summary>该子表达式是否会由本翻译器发射成同宽度回绕算术（`(int)(…)`）。</summary>
        private bool IsWrapExpression(ExpressionSyntax expression, string signed)
        {
            while (expression is ParenthesizedExpressionSyntax paren) expression = paren.Expression;
            switch (expression)
            {
                case BinaryExpressionSyntax binary when binary.OperatorToken.Text is "+" or "-" or "*":
                case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.UnaryMinusExpression):
                    return CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(expression), out var childSigned, out _)
                        && childSigned == signed;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 把已译好的子表达式变成无符号回绕算术的操作数。
        /// 子表达式本身是同宽度回绕（<c>(int)(…)</c>）时，值已经是无符号算术：去掉外层 `(unsigned)`
        /// 与内层 `(int)` 这一对空转转换，只保留括号组（<paramref name="alreadyUnsigned"/> = true）。
        /// 是否回绕由 AST 判定（<paramref name="knownWrap"/>），不能靠文本形状猜：用户写的 `(int)(expr)`
        /// 与回绕输出同形，靠文本会把它的截断吞掉。
        /// </summary>
        private static string WrapOperand(string text, string signed, string unsigned, bool knownWrap, out bool alreadyUnsigned)
        {
            alreadyUnsigned = false;
            if (!knownWrap) return CppIntegerSemantics.CastOperand(text);

            string prefix = "(" + signed + ")(";
            string candidate = text;
            while (CppIntegerSemantics.IsWholeParenthesized(candidate))
                candidate = candidate.Substring(1, candidate.Length - 2);

            if (candidate.StartsWith(prefix, StringComparison.Ordinal) && candidate.EndsWith(")", StringComparison.Ordinal))
            {
                int depth = 0;
                for (int i = prefix.Length - 1; i < candidate.Length; i++)
                {
                    if (candidate[i] == '(') depth++;
                    else if (candidate[i] == ')')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            // 只有该括号正好收在末尾时整段才是"一个回绕表达式"。
                            if (i == candidate.Length - 1)
                            {
                                alreadyUnsigned = true;
                                return "(" + candidate.Substring(prefix.Length, i - prefix.Length) + ")";
                            }
                            break;
                        }
                    }
                }
            }
            return CppIntegerSemantics.CastOperand(text);
        }

        protected override void TranslateBinaryExpression(BinaryExpressionSyntax binary)
        {
            string op = binary.OperatorToken.Text;
            if (EnableWrapSafeIntArithmetic && op is "+" or "-" or "*"
                && CppIntegerSemantics.TryGetSignedStorage(GetExpressionSpecialType(binary), out var signed, out var unsigned))
            {
                bool leftWrap = IsWrapExpression(binary.Left, signed);
                bool rightWrap = IsWrapExpression(binary.Right, signed);
                string left = WrapOperand(CaptureExpression(binary.Left), signed, unsigned, leftWrap, out bool leftUnsigned);
                string right = WrapOperand(CaptureExpression(binary.Right), signed, unsigned, rightWrap, out bool rightUnsigned);
                _builder.Append('(').Append(signed).Append(")(");
                if (!leftUnsigned) _builder.Append('(').Append(unsigned).Append(')');
                _builder.Append(left).Append(' ').Append(op).Append(' ');
                if (!rightUnsigned) _builder.Append('(').Append(unsigned).Append(')');
                _builder.Append(right).Append(')');
                return;
            }
            base.TranslateBinaryExpression(binary);
        }

    }
}

