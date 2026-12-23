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

        /// <summary>
        /// 整数字面量后缀的后端规范化钩子（默认恒等）。C++ 后端必须覆写：C# 的 <c>long</c>/<c>ulong</c> 是 64 位，
        /// 而 C++（Windows/LLP64）的 <c>long</c>/<c>unsigned long</c> 是 32 位 ⇒ 原样输出会把 64 位字面量截成 32 位。
        /// </summary>
        protected virtual string NormalizeNumericLiteral(SyntaxToken token)
            => CppNumericLiteral.FormatToken(token.Value, token.Text);

        protected virtual void TranslateExpression(ExpressionSyntax expr)
        {
            switch (expr)
            {
                case LiteralExpressionSyntax literal:
                    // `default` 字面量：C# 的全零初始化 → C++ 值初始化 `Type{}`。
                    // 原实现按 token 文本原样输出 "default"，在 C++ 里只有特殊成员函数可 = default，
                    // 赋值/局部初始化位置直接编译失败（only special member functions ... may be defaulted）。
                    if (literal.IsKind(SyntaxKind.DefaultLiteralExpression))
                    {
                        var defaultType = _semanticModel.GetTypeInfo(literal).Type;
                        if (defaultType != null && defaultType.TypeKind != TypeKind.Error)
                            _builder.Append(NativeTranspiler.MapCSharpTypeToCpp(defaultType)).Append("{}");
                        else
                            _builder.Append("{}");
                        break;
                    }
                    var token = literal.Token;
                    if (token.IsKind(SyntaxKind.NumericLiteralToken))
                    {
                        _builder.Append(NormalizeNumericLiteral(token));
                    }
                    else
                    {
                        // `null` 字面量必须译成 C++ 的 `nullptr`。
                        // 原实现原样输出 "null"，C++ 里 `null` 未声明 ⇒ use of undeclared identifier 'null'。
                        if (token.IsKind(SyntaxKind.NullKeyword)) _builder.Append("nullptr");
                        else _builder.Append(token.Text);
                    }
                    break;

                case IdentifierNameSyntax identifier:
                    TranslateIdentifier(identifier);
                    break;
                case BinaryExpressionSyntax binary:
                    TranslateBinaryExpression(binary);
                    break;
                case AssignmentExpressionSyntax assignment:
                    TranslateAssignment(assignment);
                    break;
                case PostfixUnaryExpressionSyntax postfix:
                    TranslateExpression(postfix.Operand);
                    _builder.Append(postfix.OperatorToken.Text);
                    break;
                case PrefixUnaryExpressionSyntax prefix:
                    _builder.Append(prefix.OperatorToken.Text);
                    TranslateExpression(prefix.Operand);
                    break;
                case MemberAccessExpressionSyntax memberAccess:
                    TranslateMemberAccess(memberAccess);
                    break;
                case InvocationExpressionSyntax invocation:
                    TranslateInvocation(invocation);
                    break;
                case ElementAccessExpressionSyntax elementAccess:
                    TranslateElementAccess(elementAccess);
                    break;
                case ParenthesizedExpressionSyntax paren:
                    _builder.Append('(');
                    TranslateExpression(paren.Expression);
                    _builder.Append(')');
                    break;
                case CastExpressionSyntax cast:
                    TranslateCastExpression(cast);
                    break;
                case ObjectCreationExpressionSyntax objectCreation:
                    TranslateObjectCreation(objectCreation);
                    break;
                case ArrayCreationExpressionSyntax arrayCreation:
                    TranslateArrayCreation(arrayCreation);
                    break;
                case ConditionalExpressionSyntax conditional:
                    TranslateConditional(conditional);
                    break;
                case SwitchExpressionSyntax switchExpression:
                    TranslateSwitchExpression(switchExpression);
                    break;
                case CheckedExpressionSyntax checkedExpr:
                    // checked 的"溢出即抛"C++ 表达不了 ⇒ 发标记让构建失败；unchecked 本就是环绕语义，只翻译内层。
                    if (checkedExpr.Keyword.IsKind(SyntaxKind.CheckedKeyword))
                        _builder.Append($"/*{UnsupportedMarkers.Expr}CheckedExpression*/");
                    else
                    {
                        _builder.Append('(');
                        TranslateExpression(checkedExpr.Expression);
                        _builder.Append(')');
                    }
                    break;
                default:
                    _builder.Append($"/*{UnsupportedMarkers.Expr}{expr.Kind()}*/");
                    break;
            }
        }

        private void TranslateSwitchExpression(SwitchExpressionSyntax switchExpression)
        {
            var selectorType = _semanticModel.GetTypeInfo(switchExpression.GoverningExpression).Type;
            var resultType = _semanticModel.GetTypeInfo(switchExpression).ConvertedType
                ?? _semanticModel.GetTypeInfo(switchExpression).Type;
            string resultCpp = resultType != null ? NativeTranspiler.MapCSharpTypeToCpp(resultType) : "";
            if (resultCpp.Length == 0 || switchExpression.Arms.Any(arm =>
                !CanWriteScalarSwitchPattern(arm.Pattern, selectorType)))
            {
                _builder.Append($"/*{UnsupportedMarkers.Expr}SwitchExpression*/");
                return;
            }
            _builder.Append("([&]() -> ").Append(resultCpp).Append(" { const auto __sel = ");
            TranslateExpression(switchExpression.GoverningExpression);
            _builder.Append("; ");
            foreach (var arm in switchExpression.Arms)
            {
                if (TryExtractScalarSwitchDeclarations(arm.Pattern, out var declarations, out var remainingPatterns)
                    && declarations.Count > 0)
                {
                    _builder.Append("if (");
                    if (remainingPatterns.Count == 0)
                        _builder.Append("true");
                    else
                    {
                        for (int index = 0; index < remainingPatterns.Count; index++)
                        {
                            if (index > 0) _builder.Append(" && ");
                            _builder.Append('(');
                            WriteScalarSwitchPatternCondition(remainingPatterns[index], "__sel", selectorType);
                            _builder.Append(')');
                        }
                    }
                    _builder.Append(") ");
                    _builder.Append("{ ");
                    foreach (var declaration in declarations)
                    {
                        if (declaration.Designation is not SingleVariableDesignationSyntax variable) continue;
                        var declaredType = _semanticModel.GetTypeInfo(declaration.Type).Type;
                        string cppType = declaredType != null ? NativeTranspiler.MapCSharpTypeToCpp(declaredType) : "";
                        _builder.Append(cppType).Append(' ').Append(variable.Identifier.Text)
                            .Append(" = __sel; ");
                    }
                    if (arm.WhenClause != null)
                    {
                        _builder.Append("if (");
                        TranslateExpression(arm.WhenClause.Condition);
                        _builder.Append(") { return ");
                        TranslateExpression(arm.Expression);
                        _builder.Append("; } } ");
                    }
                    else
                    {
                        _builder.Append("return ");
                        TranslateExpression(arm.Expression);
                        _builder.Append("; } ");
                    }
                    continue;
                }
                _builder.Append("if (");
                WriteScalarSwitchPatternCondition(arm.Pattern, "__sel", selectorType);
                if (arm.WhenClause != null)
                {
                    _builder.Append(" && (");
                    TranslateExpression(arm.WhenClause.Condition);
                    _builder.Append(')');
                }
                _builder.Append(") { return ");
                TranslateExpression(arm.Expression);
                _builder.Append("; } ");
            }
            _builder.Append("return {}; }())");
        }

        private bool CanWriteScalarSwitchPattern(PatternSyntax pattern, ITypeSymbol? selectorType)
        {
            if (pattern is DiscardPatternSyntax or ConstantPatternSyntax or RelationalPatternSyntax) return true;
            if (pattern is DeclarationPatternSyntax declaration)
                return declaration.Designation is SingleVariableDesignationSyntax or DiscardDesignationSyntax
                    && selectorType != null
                    && _semanticModel.GetTypeInfo(declaration.Type).Type is { } declaredType
                    && SymbolEqualityComparer.Default.Equals(declaredType, selectorType);
            if (pattern is TypePatternSyntax typePattern)
            {
                var type = _semanticModel.GetTypeInfo(typePattern.Type).Type;
                return type != null && selectorType != null
                    && (SymbolEqualityComparer.Default.Equals(type, selectorType)
                        || type.SpecialType == SpecialType.System_Object);
            }
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return CanWriteScalarSwitchPattern(parenthesized.Pattern, selectorType);
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
                return CanWriteScalarSwitchPattern(negated.Pattern, selectorType);
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text is "and" or "or")
                return CanWriteScalarSwitchPattern(binary.Left, selectorType)
                    && CanWriteScalarSwitchPattern(binary.Right, selectorType);
            return false;
        }

        private void WriteScalarSwitchPatternCondition(PatternSyntax pattern, string selector, ITypeSymbol? selectorType)
        {
            switch (pattern)
            {
                case DiscardPatternSyntax:
                    _builder.Append("true");
                    return;
                case ConstantPatternSyntax constant:
                    _builder.Append('(').Append(selector).Append(" == ");
                    TranslateExpression(constant.Expression);
                    _builder.Append(')');
                    return;
                case RelationalPatternSyntax relational:
                    _builder.Append('(').Append(selector).Append(' ')
                        .Append(relational.OperatorToken.Text).Append(' ');
                    TranslateExpression(relational.Expression);
                    _builder.Append(')');
                    return;
                case TypePatternSyntax:
                    _builder.Append("true");
                    return;
                case DeclarationPatternSyntax:
                    _builder.Append("true");
                    return;
                case ParenthesizedPatternSyntax parenthesized:
                    _builder.Append('(');
                    WriteScalarSwitchPatternCondition(parenthesized.Pattern, selector, selectorType);
                    _builder.Append(')');
                    return;
                case UnaryPatternSyntax negated:
                    _builder.Append("!(");
                    WriteScalarSwitchPatternCondition(negated.Pattern, selector, selectorType);
                    _builder.Append(')');
                    return;
                case BinaryPatternSyntax binary:
                    _builder.Append('(');
                    WriteScalarSwitchPatternCondition(binary.Left, selector, selectorType);
                    _builder.Append(binary.OperatorToken.Text == "and" ? " && " : " || ");
                    WriteScalarSwitchPatternCondition(binary.Right, selector, selectorType);
                    _builder.Append(')');
                    return;
            }
        }

        private static bool TryExtractScalarSwitchDeclarations(PatternSyntax pattern,
            out List<DeclarationPatternSyntax> declarations, out List<PatternSyntax> remainingPatterns)
        {
            declarations = new List<DeclarationPatternSyntax>();
            remainingPatterns = new List<PatternSyntax>();
            return CollectScalarSwitchDeclarations(pattern, declarations, remainingPatterns);
        }

        private static bool CollectScalarSwitchDeclarations(PatternSyntax pattern,
            List<DeclarationPatternSyntax> declarations, List<PatternSyntax> remainingPatterns)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized) pattern = parenthesized.Pattern;
            if (pattern is DeclarationPatternSyntax declared)
            {
                declarations.Add(declared);
                return true;
            }
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text == "and")
                return CollectScalarSwitchDeclarations(binary.Left, declarations, remainingPatterns)
                    && CollectScalarSwitchDeclarations(binary.Right, declarations, remainingPatterns);
            if (ContainsScalarSwitchDeclaration(pattern)) return false;
            remainingPatterns.Add(pattern);
            return true;
        }

        private static bool ContainsScalarSwitchDeclaration(PatternSyntax pattern)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized) pattern = parenthesized.Pattern;
            return pattern is DeclarationPatternSyntax
                || pattern is UnaryPatternSyntax unary && ContainsScalarSwitchDeclaration(unary.Pattern)
                || pattern is BinaryPatternSyntax binary
                    && (ContainsScalarSwitchDeclaration(binary.Left) || ContainsScalarSwitchDeclaration(binary.Right));
        }

        protected virtual void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            if (TryInlineConstant(identifier))
                return;
            _builder.Append(identifier.Identifier.Text);
        }

        protected virtual void TranslateAssignment(AssignmentExpressionSyntax assignment)
        {
            TranslateExpression(assignment.Left);
            _builder.Append(' ').Append(assignment.OperatorToken.Text).Append(' ');
            TranslateExpression(assignment.Right);
        }

        protected virtual void TranslateBinaryExpression(BinaryExpressionSyntax binary)
        {
            TranslateExpression(binary.Left);
            _builder.Append(' ').Append(binary.OperatorToken.Text).Append(' ');
            TranslateExpression(binary.Right);
        }

        protected virtual void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            var exprType = _semanticModel.GetTypeInfo(memberAccess.Expression).Type;
            string memberName = memberAccess.Name.Identifier.Text;
            var typeName = exprType?.ToDisplayString();

            if (exprType != null && (exprType.Name == Config.Float2 || exprType.Name == Config.Int2 || exprType.Name == Config.UInt2))
            {
                if (memberName == "zero")
                {
                    _builder.Append(NativeTranspiler.MapCSharpTypeToCpp(exprType)).Append("(0)");
                    return;
                }
            }

            if (memberName == "MaxValue" || memberName == "MinValue")
            {
                if (typeName == "float" || typeName == "System.Single")
                {
                    _builder.Append(memberName == "MaxValue" ? "std::numeric_limits<float>::max()" : "std::numeric_limits<float>::lowest()");
                    return;
                }
                if (typeName == "double" || typeName == "System.Double")
                {
                    _builder.Append(memberName == "MaxValue" ? "std::numeric_limits<double>::max()" : "std::numeric_limits<double>::lowest()");
                    return;
                }
                if (typeName == "int" || typeName == "System.Int32")
                {
                    _builder.Append(memberName == "MaxValue" ? "std::numeric_limits<int>::max()" : "std::numeric_limits<int>::min()");
                    return;
                }
            }

            // 编译期常量字段（enum 成员、以及 static class 里的 const）一律折叠为字面量。
            // 原实现只覆盖 enum → `CpuOrca.MaxLines` 这类 static class 常量被原样输出为
            // 类名限定表达式，C++ 侧无对应类型 → use of undeclared identifier。
            {
                var symbol = _semanticModel.GetSymbolInfo(memberAccess.Name).Symbol;
                if (symbol is IFieldSymbol field && field.HasConstantValue)
                {
                    AppendConstant(field.ConstantValue);
                    return;
                }
            }

            bool isNativeContainer = NativeTranspiler.IsEntJoyNativeContainerType(exprType) ||
                                     (exprType != null && (NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeList) || NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeArray)));

            if (isNativeContainer)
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

            if (exprType != null && NativeTranspiler.IsNativeQueueFamily(exprType)
                && memberName is "Count" or "Capacity" or "IsEmpty" or "IsFull" or "IsCreated")
            {
                TranslateExpression(memberAccess.Expression);
                _builder.Append('.').Append(memberName).Append("()");
                return;
            }

            TranslateExpression(memberAccess.Expression);
            // C# 的指针成员访问 `p->Field` 也用 MemberAccessExpressionSyntax 表示
            // （OperatorToken = `->`）。原实现一律输出 `.` ⇒ C++ 报
            // "member reference type 'X*' is a pointer; did you mean to use '->'?"。
            _builder.Append(memberAccess.OperatorToken.IsKind(SyntaxKind.MinusGreaterThanToken) ? "->" : ".")
                .Append(memberName);
        }

        protected virtual void TranslateInvocation(InvocationExpressionSyntax invocation)
        {
            var symbolInfo = _semanticModel.GetSymbolInfo(invocation);
            if (symbolInfo.Symbol is IMethodSymbol methodSymbol)
            {
                var containingType = methodSymbol.ContainingType;

                if (methodSymbol.Name == Config.Resize && NativeTranspiler.IsEntJoyContainerNamed(containingType, Config.NativeList))
                {
                    if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
                    {
                        TranslateExpression(memberAccess.Expression);
                        _builder.Append(".Resize(");
                        TranslateExpression(invocation.ArgumentList.Arguments[0].Expression);
                        if (invocation.ArgumentList.Arguments.Count >= 2)
                        {
                            _builder.Append(", ");
                            TranslateExpression(invocation.ArgumentList.Arguments[1].Expression);
                        }
                        _builder.Append(')');
                        return;
                    }
                }

                if (containingType != null && methodSymbol.IsStatic)
                {
                    var fullTypeName = containingType.ToDisplayString();
                    if (fullTypeName == "System.Math" || fullTypeName == "System.MathF" ||
                        fullTypeName == "System.Single" || fullTypeName == "System.Double" ||
                        fullTypeName == "float" || fullTypeName == "double")
                    {
                        TranslateMathFunctionCall(methodSymbol, invocation);
                        return;
                    }
                    if (fullTypeName == "System.Threading.Interlocked")
                    {
                        TranslateInterlockedCall(methodSymbol, invocation);
                        return;
                    }
                    if (fullTypeName == "EntJoy.Mathematics.math")
                    {
                        TranslateEntJoyMathCall(methodSymbol, invocation);
                        return;
                    }
                    if (fullTypeName == "EntJoy.Hint")
                    {
                        // Strip Hint wrapper: just translate the inner condition expression.
                        // The [[likely]] / [[unlikely]] attribute is emitted by TranslateIfStatement
                        // which checks the condition before calling TranslateInvocation.
                        if (invocation.ArgumentList.Arguments.Count > 0)
                            TranslateExpression(invocation.ArgumentList.Arguments[0].Expression);
                        else
                            _builder.Append("true");
                        return;
                    }

                    var compilation = _semanticModel.Compilation;
                    if (SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingAssembly, compilation.Assembly))
                    {
                        string cppFunctionName = CppGenerator.GetCppCallableName(methodSymbol, compilation);
                        _builder.Append(cppFunctionName);
                        _builder.Append('(');

                        var args = invocation.ArgumentList.Arguments;
                        for (int i = 0; i < args.Count; i++)
                        {
                            if (i > 0) _builder.Append(", ");
                            if (i < methodSymbol.Parameters.Length)
                                TranslateArgumentForCppCall(args[i].Expression, methodSymbol.Parameters[i]);
                            else
                                TranslateExpression(args[i].Expression);
                        }

                        _builder.Append(')');
                        return;
                    }
                }
            }

            TranslateExpression(invocation.Expression);
            _builder.Append('(');
            var argsList = invocation.ArgumentList.Arguments;
            for (int i = 0; i < argsList.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                TranslateExpression(argsList[i].Expression);
            }
            _builder.Append(')');
        }

        protected virtual void TranslateArgumentForCppCall(ExpressionSyntax argument, IParameterSymbol parameter)
        {
            if (parameter == null)
            {
                TranslateExpression(argument);
                return;
            }

            var paramType = parameter.Type;

            if (NativeTranspiler.IsNativeReference(paramType)
                || NativeTranspiler.IsNativeHashMap(paramType)
                || NativeTranspiler.IsNativeHashSet(paramType)
                || NativeTranspiler.IsNativeQueueFamily(paramType))
            {
                _builder.Append($"/*{UnsupportedMarkers.Expr}ContainerArgument*/ /* {paramType.Name} */");
                return;
            }

            if (NativeTranspiler.IsEntJoyNativeContainerType(paramType))
            {
                if (NativeTranspiler.IsEntJoyContainerNamed(paramType, Config.NativeList))
                {
                    TranslateExpression(argument);
                    _builder.Append(".GetListData()");
                }
                else
                {
                    // NativeArray 形参在 C++ 侧展开成 (ptr, length) 两个形参；这里发两个实参。
                    // 发不了就必须显式标记，让构建期的标记扫描挡住，不能生成"少一个实参"的代码。
                    if (NativeTranspiler.IsEntJoyContainerNamed(paramType, Config.NativeArray))
                    {
                        TranslateExpression(argument);
                        _builder.Append(".Ptr, ");
                        TranslateExpression(argument);
                        _builder.Append(".Length");
                    }
                    else
                    {
                        _builder.Append($"/*{UnsupportedMarkers.Expr}ContainerArgument*/ /* {paramType.Name} */");
                    }
                }
                return;
            }

            if (paramType is IPointerTypeSymbol)
            {
                TranslateExpression(argument);
                return;
            }

            var argType = _semanticModel.GetTypeInfo(argument).Type;
            if (argType is IPointerTypeSymbol)
            {
                TranslateExpression(argument);
            }
            else if (parameter.RefKind != RefKind.Ref && parameter.RefKind != RefKind.Out)
            {
                // 按值参数：直接传表达式。旧实现无条件加 & → 对字面量/临时量/二元表达式
                // （&0、&false、&(a-b)）产生 C++ 编译错误；且与按值语义不符。
                TranslateExpression(argument);
            }
            else
            {
                _builder.Append('&');
                TranslateExpression(argument);
            }
        }

        protected virtual void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            var exprType = _semanticModel.GetTypeInfo(elementAccess.Expression).Type;

            var args = elementAccess.ArgumentList.Arguments;

            if (NativeTranspiler.IsEntJoyNativeContainerType(exprType))
            {
                TranslateExpression(elementAccess.Expression);
                _builder.Append('[');
                if (args.Count > 0)
                    TranslateExpression(args[0].Expression);
                _builder.Append(']');
                return;
            }

            TranslateExpression(elementAccess.Expression);
            _builder.Append('[');

            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                TranslateExpression(args[i].Expression);
            }
            _builder.Append(']');
        }

        protected virtual void TranslateCastExpression(CastExpressionSyntax cast)
        {
            var type = _semanticModel.GetTypeInfo(cast.Type).Type;
            var cppType = NativeTranspiler.MapCSharpTypeToCpp(type!);
            // 源类型与目标类型相同 ⇒ 恒等转换，直接发操作数。
            if (SymbolEqualityComparer.Default.Equals(type, _semanticModel.GetTypeInfo(cast.Expression).Type))
            {
                TranslateExpression(cast.Expression);
                return;
            }
            // C 风格转换的优先级已高于所有二元运算符，只有复合操作数需要括号。
            string operand = CaptureExpression(cast.Expression);
            _builder.Append('(').Append(cppType).Append(')').Append(CppIntegerSemantics.CastOperand(operand));
        }

        protected virtual void TranslateObjectCreation(ObjectCreationExpressionSyntax objectCreation)
        {
            // GetTypeInfo(objCreation) 优先：VS/MSBuild 的 Roslyn 对嵌套类型 + object-initializer
            // 的 .Type 会返回 null，导致 fallback 输出无命名空间的 C++ 名；整个表达式两种引擎都可靠。
            var typeInfo = _semanticModel.GetTypeInfo(objectCreation);
            var type = typeInfo.Type ?? _semanticModel.GetTypeInfo(objectCreation.Type).Type;
            string cppType;

            if (type != null)
            {
                cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
            }
            else
            {
                string typeName = objectCreation.Type.ToString();
                cppType = typeName switch
                {
                    "int2" => "EntJoy::Mathematics::int2",
                    "float2" => "EntJoy::Mathematics::float2",
                    "uint2" => "EntJoy::Mathematics::uint2",
                    _ => typeName
                };
            }

            _builder.Append(cppType).Append('(');
            var args = objectCreation.ArgumentList?.Arguments ?? new SeparatedSyntaxList<ArgumentSyntax>();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                TranslateExpression(args[i].Expression);
            }
            _builder.Append(')');
        }

        protected virtual void TranslateArrayCreation(ArrayCreationExpressionSyntax arrayCreation)
        {
            var type = _semanticModel.GetTypeInfo(arrayCreation.Type.ElementType).Type;
            var cppType = NativeTranspiler.MapCSharpTypeToCpp(type!);
            // 带尺寸的 `new T[n]` 必须把 n 一起发出去：丢掉尺寸会生成 0 元素数组，
            // 后续下标写是堆越界，而且编译、标记扫描都不报错。
            var sizes = arrayCreation.Type.RankSpecifiers.Count > 0 ? arrayCreation.Type.RankSpecifiers[0].Sizes : default;
            if (arrayCreation.Initializer == null && sizes.Count == 1)
            {
                _builder.Append("new ").Append(cppType).Append("[");
                TranslateExpression(sizes[0]);
                _builder.Append("]()");
                return;
            }
            _builder.Append("new ").Append(cppType).Append("[] { ");
            if (arrayCreation.Initializer != null)
            {
                var exprs = arrayCreation.Initializer.Expressions;
                for (int i = 0; i < exprs.Count; i++)
                {
                    if (i > 0) _builder.Append(", ");
                    TranslateExpression(exprs[i]);
                }
            }
            _builder.Append(" }");
        }

        protected virtual void TranslateConditional(ConditionalExpressionSyntax conditional)
        {
            TranslateExpression(conditional.Condition);
            _builder.Append(" ? ");
            TranslateExpression(conditional.WhenTrue);
            _builder.Append(" : ");
            TranslateExpression(conditional.WhenFalse);
        }

        protected bool TryInlineConstant(IdentifierNameSyntax identifier)
        {
            var symbol = _semanticModel.GetSymbolInfo(identifier).Symbol;
            if (symbol is IFieldSymbol field && field.HasConstantValue)
            {
                AppendConstant(field.ConstantValue);
                return true;
            }
            if (symbol is ILocalSymbol local && local.HasConstantValue)
            {
                AppendConstant(local.ConstantValue);
                return true;
            }
            return false;
        }

        protected virtual void AppendConstant(object? value)
        {
            if (value is string text)
                _builder.Append($"\"{text}\"");
            else
                _builder.Append(CppNumericLiteral.FormatConstant(value));
        }
    }
}
