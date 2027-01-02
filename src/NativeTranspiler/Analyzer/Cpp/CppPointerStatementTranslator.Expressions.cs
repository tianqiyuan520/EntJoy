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
    public partial class CppPointerStatementTranslator : StatementTranslator
    {

        protected override void TranslateMemberAccess(MemberAccessExpressionSyntax memberAccess)
        {
            // `this.X` ≡ 裸字段访问 `X`：先归一到标识符翻译，与裸写形态逐字一致
            // （`X[k]` / `X.GetUnsafePtr()` / `X.Length` 都走与裸名相同的既定路径）。
            // `/*__ENTJOY_UNSUPPORTED_EXPR__ThisExpression*/`（构建失败，独立验收 C21）。
            if (memberAccess.Expression is ThisExpressionSyntax && memberAccess.Name is IdentifierNameSyntax thisMember)
            {
                if (SymbolHelper.GetBoundSymbol(_semanticModel, thisMember) is { } thisSymbol
                    && _valueParameterSymbols.Contains(thisSymbol) && IsBoundSymbol(thisMember)
                    && memberAccess.SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.LookupSymbols(memberAccess.SpanStart, name: thisMember.Identifier.ValueText)
                        .Any(symbol => symbol is ILocalSymbol or IParameterSymbol))
                {
                    if (ContextScalarFieldsByReference)
                        _builder.Append(NativeArrayViewAccess.ContextName).Append('.').Append(thisMember.Identifier.ValueText);
                    else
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
            if (NativeTranspiler.IsNativeReference(exprType) && memberName == Config.Value)
            {
                string fieldName = SimpleMemberName(memberAccess.Expression);
                if (fieldName != null && IsNativeArrayMember(memberAccess.Expression))
                    _builder.Append(NativeArrayData(fieldName)).Append("[0]");
                else
                {
                    TranslateExpression(memberAccess.Expression);
                    _builder.Append(".Data[0]");
                }
                return;
            }

            if (isNativeArray)
            {
                string? fieldName = NativeArrayStorageName(memberAccess.Expression);

                if (memberName == "Length")
                {
                    if (fieldName != null)
                        _builder.Append(NativeArrayLength(fieldName));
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
                    if (fieldName != null)
                        _builder.Append(NativeArrayData(fieldName));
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

            base.TranslateMemberAccess(memberAccess);
        }

        protected override void TranslateElementAccess(ElementAccessExpressionSyntax elementAccess)
        {
            var exprType = _semanticModel.GetTypeInfo(elementAccess.Expression).Type;
            if (exprType != null && NativeTranspiler.IsEntJoyContainerNamed(exprType, Config.NativeArray))
            {
                string? fieldName = NativeArrayStorageName(elementAccess.Expression);

                if (fieldName != null)
                    _builder.Append(NativeArrayData(fieldName));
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
                        string? targetField = NativeArrayStorageName(targetExpr);
                        if (targetField != null)
                        {
                            _builder.Append(NativeArrayData(targetField));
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
                        if (!TryAppendTypedElementPointer(args[0].Expression, elementType))
                        {
                            _builder.Append("((").Append(cppElementType).Append("*)");
                            TranslateExpression(args[0].Expression);
                            _builder.Append(')');
                        }
                        _builder.Append('[');
                        TranslateExpression(args[1].Expression);
                        _builder.Append(']');
                        return;
                    }
                    base.TranslateInvocation(invocation);
                    return;
                }

                if (NativeTranspiler.IsNativeHashMap(methodSymbol.ContainingType))
                {
                    TranslateNativeHashLookupCall(methodSymbol, invocation);
                    return;
                }
                if (NativeTranspiler.IsNativeHashSet(methodSymbol.ContainingType))
                {
                    TranslateNativeHashLookupCall(methodSymbol, invocation);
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

        private bool TryAppendTypedElementPointer(ExpressionSyntax expression, ITypeSymbol elementType)
        {
            if (_semanticModel.GetTypeInfo(expression).Type is IPointerTypeSymbol pointer
                && SymbolEqualityComparer.Default.Equals(pointer.PointedAtType, elementType))
            {
                bool parenthesize = expression is not IdentifierNameSyntax and not MemberAccessExpressionSyntax;
                if (parenthesize) _builder.Append('(');
                TranslateExpression(expression);
                if (parenthesize) _builder.Append(')');
                return true;
            }
            if (expression is not InvocationExpressionSyntax invocation
                || invocation.Expression is not MemberAccessExpressionSyntax memberAccess
                || _semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                || method.Name != Config.GetUnsafePtr
                || !NativeTranspiler.IsEntJoyContainerNamed(method.ContainingType, Config.NativeArray)
                || NativeArrayStorageName(memberAccess.Expression) is not string name
                || method.ContainingType is not INamedTypeSymbol arrayType
                || arrayType.TypeArguments.Length != 1
                || !SymbolEqualityComparer.Default.Equals(arrayType.TypeArguments[0], elementType))
                return false;
            _builder.Append(NativeArrayData(name));
            return true;
        }

        private bool IsNativeArrayMember(ExpressionSyntax? expression)
            => NativeArrayStorageName(expression) != null;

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

        private void TranslateNativeHashLookupCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            var memberAccess = (MemberAccessExpressionSyntax)invocation.Expression;
            TranslateExpression(memberAccess.Expression);
            _builder.Append('.').Append(method.Name).Append('(');
            var args = invocation.ArgumentList.Arguments;
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                TranslateExpression(args[i].Expression);
            }
            _builder.Append(')');
        }

        /// <summary>
        /// C++（Windows/LLP64）字面量后缀修正：C# 的 <c>long</c>/<c>ulong</c> 是 64 位，而 C++ 的
        /// <c>long</c>/<c>unsigned long</c> 是 32 位 ⇒ `1UL`/`1L` 必须译成 `1ULL`/`1LL`。
        ///
        /// 实测（框架自带样例可复现）：C# 写 `v | (1UL &lt;&lt; b)`（b 可达 32..63）→ 生成 C++ `1UL &lt;&lt; b`
        /// ⇒ clang 报 `shift count &gt;= width of type`（UB，实际按 `&amp; 31` 折叠）⇒ 掩码/位图静默写错
        /// （50,000 实体 enable 位图错 78%；`(1UL&lt;&lt;40)&gt;&gt;32` 由 256 变成 -4）。
        /// </summary>
        protected override string NormalizeNumericLiteral(SyntaxToken token)
            => CppNumericLiteral.FormatToken(token.Value, token.Text);

        /// <summary>C# 表达式类型（解析失败返回 <see cref="SpecialType.None"/>）。</summary>
        private SpecialType GetExpressionSpecialType(ExpressionSyntax expr)
            => SymbolHelper.GetBoundType(_semanticModel, expr)?.SpecialType ?? SpecialType.None;

        protected override void TranslateExpression(ExpressionSyntax expr)
        {
            if (expr is PrefixUnaryExpressionSyntax pre
                && pre.IsKind(SyntaxKind.UnaryMinusExpression)
                && GetExpressionSpecialType(pre.Operand) == SpecialType.System_UInt32)
            {
                _builder.Append("-(long long)(");
                TranslateExpression(pre.Operand);
                _builder.Append(')');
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
            base.TranslateExpression(expr);
        }

        protected override void TranslateBinaryExpression(BinaryExpressionSyntax binary)
        {
            string op = binary.OperatorToken.Text;
            if (op == ">>>")
            {
                _builder.Append("EntJoy::Mathematics::unsignedRightShift(");
                TranslateExpression(binary.Left);
                _builder.Append(", ");
                TranslateExpression(binary.Right);
                _builder.Append(')');
                return;
            }
            SpecialType resultType = GetExpressionSpecialType(binary);
            if (op == "%" && resultType is (SpecialType.System_Single or SpecialType.System_Double))
            {
                string cast = resultType == SpecialType.System_Single ? "float" : "double";
                _builder.Append("std::fmod(static_cast<").Append(cast).Append(">(");
                TranslateExpression(binary.Left);
                _builder.Append("), static_cast<").Append(cast).Append(">(");
                TranslateExpression(binary.Right);
                _builder.Append("))");
                return;
            }
            if (SupportsCheckedIntegerDivision && (op is "/" or "%") && IsIntegralSpecialType(resultType))
            {
                string cppType = resultType switch
                {
                    SpecialType.System_SByte => "signed char",
                    SpecialType.System_Byte => "unsigned char",
                    SpecialType.System_Int16 => "short",
                    SpecialType.System_UInt16 => "unsigned short",
                    SpecialType.System_Int32 => "int",
                    SpecialType.System_UInt32 => "unsigned int",
                    SpecialType.System_Int64 => "long long",
                    SpecialType.System_UInt64 => "unsigned long long",
                    _ => null
                };
                if (cppType != null)
                {
                    _builder.Append("EntJoy::Arithmetic::").Append(op == "/" ? "Divide" : "Remainder")
                        .Append('<').Append(cppType).Append(">(static_cast<").Append(cppType).Append(">(");
                    TranslateExpression(binary.Left);
                    _builder.Append("), static_cast<").Append(cppType).Append(">(");
                    TranslateExpression(binary.Right);
                    _builder.Append("))");
                    return;
                }
            }
            if (op is "==" or "!=" or "<" or ">" or "<=" or ">=")
            {
                var leftType = SymbolHelper.GetBoundType(_semanticModel, binary.Left)?.SpecialType;
                var rightType = SymbolHelper.GetBoundType(_semanticModel, binary.Right)?.SpecialType;
                bool leftUnsigned = leftType == SpecialType.System_UInt32;
                bool rightUnsigned = rightType == SpecialType.System_UInt32;
                bool leftSigned = leftType is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte;
                bool rightSigned = rightType is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte;
                if ((leftUnsigned && rightSigned) || (rightUnsigned && leftSigned))
                {
                    _builder.Append("((long long)");
                    if (leftUnsigned) _builder.Append("(unsigned int)");
                    TranslateExpression(binary.Left);
                    _builder.Append(") ").Append(op).Append(" ((long long)");
                    if (rightUnsigned) _builder.Append("(unsigned int)");
                    TranslateExpression(binary.Right);
                    _builder.Append(')');
                    return;
                }
            }
            if ((op is "+" or "-" or "*" or "/" or "%" or "&" or "|" or "^")
                && resultType is (SpecialType.System_Int64 or SpecialType.System_UInt64)
                && GetExpressionSpecialType(binary.Left) is not (SpecialType.System_Int64 or SpecialType.System_UInt64)
                && GetExpressionSpecialType(binary.Right) is not (SpecialType.System_Int64 or SpecialType.System_UInt64))
            {
                string cast = resultType == SpecialType.System_UInt64 ? "unsigned long long" : "long long";
                _builder.Append("(").Append(cast).Append(")(");
                TranslateExpression(binary.Left);
                _builder.Append(") ").Append(op).Append(" (").Append(cast).Append(")(");
                TranslateExpression(binary.Right);
                _builder.Append(')');
                return;
            }
            base.TranslateBinaryExpression(binary);
        }

        private static bool IsIntegralSpecialType(SpecialType type)
            => type is SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64;
    }
}
