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

        protected virtual void TranslateMathFunctionCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
            => TranslateMathCall(SystemMathCall.CppFunction(method, _useFastMath, _mathPrecision), method, invocation);

        protected virtual void TranslateInterlockedCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            string? function = method.Name switch
            {
                "Increment" => "increment",
                "Decrement" => "decrement",
                Config.Add => "add",
                Config.Exchange => "exchange",
                Config.CompareExchange => "compare_exchange",
                "Read" => "read",
                _ => null
            };

            if (function == null)
            {
                _builder.Append($"#error ENTJOY_UNSUPPORTED_INTERLOCKED({method.Name})");
                return;
            }

            TranslateOrderedCall("entjoy_atomic::" + function, method, invocation, TranslateAtomicArgument, alwaysOrder: true);
        }

        private void TranslateAtomicArgument(ArgumentSyntax arg, IParameterSymbol parameter)
        {
            if (parameter.RefKind != RefKind.None) _builder.Append("&(");
            TranslateExpression(arg.Expression);
            if (parameter.RefKind != RefKind.None) _builder.Append(')');
        }

        /// <summary>检查表达式是否包含影响求值顺序的节点。</summary>
        internal static bool HasSideEffects(ExpressionSyntax expression)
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

        protected virtual void TranslateEntJoyMathCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            TranslateMathCall("EntJoy::Mathematics::" + method.Name, method, invocation);
        }

        private void TranslateMathCall(string function, IMethodSymbol method, InvocationExpressionSyntax invocation)
            => TranslateOrderedCall(function, method, invocation, TranslateMathArgument);

        private void TranslateOrderedCall(string function, IMethodSymbol method, InvocationExpressionSyntax invocation,
            Action<ArgumentSyntax, IParameterSymbol> translateArgument, bool alwaysOrder = false)
        {
            var args = invocation.ArgumentList.Arguments;
            var parameterOrder = SourceSyntax.ParameterOrder(method, invocation);
            bool ordered = args.Count > 1 && (alwaysOrder || args.Any(arg => HasSideEffects(arg.Expression)));
            if (ordered)
            {
                // C# 从左到右读取实参。C++ 函数调用不保证同样的顺序。
                _builder.Append("([&] { ");
                for (int i = 0; i < args.Count; i++)
                {
                    _builder.Append("const auto __ej_arg_").Append(i).Append(" = (");
                    translateArgument(args[i], method.Parameters[Array.IndexOf(parameterOrder, args[i])]);
                    _builder.Append("); ");
                }
                _builder.Append("return ");
            }
            _builder.Append(function).Append('(');
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                if (ordered) _builder.Append("__ej_arg_").Append(args.IndexOf(parameterOrder[i]));
                else translateArgument(parameterOrder[i], method.Parameters[i]);
            }
            _builder.Append(')');
            if (ordered) _builder.Append("; }())");
        }

        private void TranslateMathArgument(ArgumentSyntax argument, IParameterSymbol parameter)
        {
            if (parameter.Type.TypeKind == TypeKind.Enum && SourceSyntax.Constant(_semanticModel, argument.Expression) is { HasValue: true } value)
                _builder.Append(Convert.ToInt32(value.Value));
            else
                TranslateEntJoyMathArgument(argument.Expression);
        }

        protected virtual void TranslateEntJoyMathArgument(ExpressionSyntax expression)
        {
            var type = _semanticModel.GetTypeInfo(expression);
            if (type.ConvertedType == null || SymbolEqualityComparer.Default.Equals(type.Type, type.ConvertedType))
            {
                TranslateExpression(expression);
                return;
            }
            _builder.Append("static_cast<").Append(NativeTranspiler.MapCSharpTypeToCpp(type.ConvertedType)).Append(">(");
            TranslateExpression(expression);
            _builder.Append(')');
        }
    }
}
