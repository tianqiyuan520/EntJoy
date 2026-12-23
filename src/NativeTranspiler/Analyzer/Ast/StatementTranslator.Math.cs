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

            TranslateOrderedCall("EntJoy::Atomics::" + function, method, invocation, TranslateAtomicArgument);
        }

        private void TranslateAtomicArgument(ArgumentSyntax arg, IParameterSymbol parameter)
        {
            if (parameter.RefKind != RefKind.None) _builder.Append("&(");
            TranslateExpression(arg.Expression);
            if (parameter.RefKind != RefKind.None) _builder.Append(')');
        }

        /// <summary>检查表达式是否包含影响求值顺序的节点；有语义模型时放行已知纯数学调用和值构造。</summary>
        internal static bool HasSideEffects(ExpressionSyntax expression, SemanticModel? semanticModel = null)
        {
            bool hasSemanticContext = semanticModel != null && expression.SyntaxTree == semanticModel.SyntaxTree;
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is InvocationExpressionSyntax invocation)
                {
                    if (!hasSemanticContext || !IsPureMathInvocation(invocation, semanticModel!)) return true;
                    continue;
                }
                if (node is ObjectCreationExpressionSyntax creation)
                {
                    if (!hasSemanticContext || !IsPureMathValueCreation(creation, semanticModel!)) return true;
                    continue;
                }
                switch (node)
                {
                    case AssignmentExpressionSyntax:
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

        private static bool IsPureMathInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
        {
            if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
            if (method.Parameters.Any(p => p.RefKind != RefKind.None)) return false;
            string type = method.ContainingType?.ToDisplayString() ?? "";
            if (type is "System.Math" or "System.MathF" or "float" or "double" or "EntJoy.Mathematics.math")
                return method.IsStatic;
            if (type == "EntJoy.Collections.UnsafeUtility" && method.Name == "ArrayElementAsRef")
                return method.IsStatic;
            return method.Name == "GetUnsafePtr" && method.Parameters.Length == 0
                && method.ContainingType?.OriginalDefinition is { Name: "NativeArray" } owner
                && owner.ContainingNamespace?.ToDisplayString() == "EntJoy.Collections";
        }

        private static bool IsPureMathValueCreation(ObjectCreationExpressionSyntax creation, SemanticModel semanticModel)
            => semanticModel.GetTypeInfo(creation).Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } type
               && type.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyMathematics;

        protected virtual void TranslateEntJoyMathCall(IMethodSymbol method, InvocationExpressionSyntax invocation)
        {
            TranslateMathCall("EntJoy::Mathematics::" + method.Name, method, invocation);
        }

        private void TranslateMathCall(string function, IMethodSymbol method, InvocationExpressionSyntax invocation)
            => TranslateOrderedCall(function, method, invocation, TranslateMathArgument);

        private void TranslateOrderedCall(string function, IMethodSymbol method, InvocationExpressionSyntax invocation,
            Action<ArgumentSyntax, IParameterSymbol> translateArgument)
        {
            var args = invocation.ArgumentList.Arguments;
            var parameterOrder = SourceSyntax.ParameterOrder(method, invocation);
            var parameterByArgument = new Dictionary<ArgumentSyntax, IParameterSymbol>();
            var sourceOrdinal = new Dictionary<ArgumentSyntax, int>();
            for (int i = 0; i < parameterOrder.Length; i++)
                parameterByArgument[parameterOrder[i]] = method.Parameters[i];
            for (int i = 0; i < args.Count; i++)
                sourceOrdinal[args[i]] = i;
            bool ordered = args.Count > 1 && args.Any(arg => HasSideEffects(arg.Expression, _semanticModel));
            if (ordered)
            {
                // C# 从左到右读取实参。C++ 函数调用不保证同样的顺序。
                _builder.Append("([&] { ");
                for (int i = 0; i < args.Count; i++)
                {
                    _builder.Append("const auto __ej_arg_").Append(i).Append(" = (");
                    translateArgument(args[i], parameterByArgument[args[i]]);
                    _builder.Append("); ");
                }
                _builder.Append("return ");
            }
            _builder.Append(function).Append('(');
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) _builder.Append(", ");
                if (ordered) _builder.Append("__ej_arg_").Append(sourceOrdinal[parameterOrder[i]]);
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
