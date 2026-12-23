#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using EntJoy.Analyzer;

namespace EntJoy.ECS.SourceGenerator
{
    // 职责：只在托管内联路径重写 Execute 语法；参数与作业成员按 SemanticModel 的符号身份替换，不能按文本猜测。
    internal sealed partial class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        // 最外层 return 改写为 break 并置 HasEntityReturn；嵌套 lambda/本地函数内的 return 保持原样。
        private sealed class InlineBodyRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _semanticModel;
            private readonly Dictionary<ISymbol, string> _paramMap;
            private readonly INamedTypeSymbol _jobType;
            private readonly string _jobTypeName;
            private readonly string _jobRefName;
            private readonly string _endLabel;
            private int _nestedCallableDepth;

            public bool HasEntityReturn { get; private set; }

            public InlineBodyRewriter(SemanticModel semanticModel, Dictionary<ISymbol, string> paramMap,
                INamedTypeSymbol jobType, string jobTypeName, string jobRefName, string endLabel)
            {
                _semanticModel = semanticModel;
                _paramMap = paramMap;
                _jobType = jobType;
                _jobTypeName = jobTypeName;
                _jobRefName = jobRefName;
                _endLabel = endLabel;
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                // 跳过成员访问/绑定/命名实参的"名称"侧，避免把 .Value / 具名实参 误替换
                if (node.Parent is MemberAccessExpressionSyntax mem && ReferenceEquals(mem.Name, node)) return node;
                if (node.Parent is MemberBindingExpressionSyntax) return node;
                if (node.Parent is NameColonSyntax) return node;
                if (node.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, node)
                    && assignment.Parent is InitializerExpressionSyntax initializer
                    && (initializer.IsKind(SyntaxKind.ObjectInitializerExpression)
                        || initializer.IsKind(SyntaxKind.WithInitializerExpression)))
                    return node;
                var symbol = _semanticModel.GetSymbolInfo(node).Symbol;
                if (symbol != null && _paramMap.TryGetValue(symbol, out var repl))
                    return SyntaxFactory.ParseExpression(repl).WithTriviaFrom(node);

                if (symbol is (IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol or INamedTypeSymbol)
                    && symbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction }
                    && SymbolEqualityComparer.Default.Equals(
                        symbol is ITypeSymbol typeSymbol ? typeSymbol.ContainingType : symbol.ContainingType, _jobType))
                {
                    string owner = symbol.IsStatic || symbol is ITypeSymbol ? _jobTypeName : _jobRefName;
                    return SyntaxFactory.ParseExpression(owner + ".@" + symbol.Name).WithTriviaFrom(node);
                }

                return node;
            }

            public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
            {
                if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
                    && node.ArgumentList.Arguments.Count == 1
                    && node.ArgumentList.Arguments[0].NameColon == null
                    && _semanticModel.GetSymbolInfo(node.ArgumentList.Arguments[0].Expression).Symbol is { } symbol
                    && _paramMap.ContainsKey(symbol))
                    return SyntaxFactory.LiteralExpression(
                        SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(symbol.Name)).WithTriviaFrom(node);
                return base.VisitInvocationExpression(node);
            }

            public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node) =>
                SyntaxFactory.ParseExpression(_jobRefName).WithTriviaFrom(node);

            public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
            {
                if (_nestedCallableDepth != 0)
                    return base.VisitReturnStatement(node);
                if (node.Expression == null)
                {
                    HasEntityReturn = true;
                    return SyntaxFactory.GotoStatement(SyntaxKind.GotoStatement, SyntaxFactory.IdentifierName(_endLabel)).WithTriviaFrom(node);
                }
                return node;
            }

            /// <summary>
            /// lambda / 局部函数参数在其体内遮蔽同名 Execute 参数（C# 作用域规则）：
            /// 语义模型会区分其符号与 Execute 参数，此处只需保留 callable 深度来识别 return。
            /// </summary>
            public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitSimpleLambdaExpression(node));

            public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitParenthesizedLambdaExpression(node));

            public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) =>
                VisitNestedCallable(() => base.VisitLocalFunctionStatement(node));

            public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitAnonymousMethodExpression(node));

            private SyntaxNode? VisitNestedCallable(Func<SyntaxNode?> visit)
            {
                _nestedCallableDepth++;
                try { return visit(); }
                finally { _nestedCallableDepth--; }
            }

        }
    }
}
