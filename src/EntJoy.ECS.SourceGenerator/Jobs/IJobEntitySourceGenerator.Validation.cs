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
    // 职责：发现 Execute 中经 in/ref readonly 参数发生的写入，供 EJ2022 在发射前拒绝；只分析语法，不改写用户方法体。
    internal sealed partial class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        /// <summary>
        /// 找出对只读参数（in / ref readonly）的写入。生成器把它们绑定成可写 ref，
        /// 因此 `p.Field = x` 在 C# 层面本应编译失败却会通过，并绕过可写列检查。
        /// 取赋值/自增/ref 实参目标表达式最左侧的标识符判断归属。
        /// </summary>
        private static IEnumerable<(string name, Location location)> FindWritesToReadOnlyParameters(IMethodSymbol execute)
        {
            var readOnly = new HashSet<string>(
                execute.Parameters
                    .Where(p => p.RefKind == RefKind.In || p.RefKind == RefKind.RefReadOnlyParameter)
                    .Select(p => p.Name));
            if (readOnly.Count == 0) yield break;

            foreach (var reference in execute.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is not MethodDeclarationSyntax method) continue;
                var nodes = method.Body?.DescendantNodes() ?? method.ExpressionBody?.DescendantNodes();
                if (nodes == null) continue;

                foreach (var node in nodes)
                {
                    ExpressionSyntax? target = node switch
                    {
                        AssignmentExpressionSyntax a => a.Left,
                        PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand,
                        PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand,
                        ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => arg.Expression,
                        _ => null,
                    };
                    if (target == null) continue;

                    IdentifierNameSyntax? root = LeftmostIdentifier(target);
                    if (root != null && readOnly.Contains(root.Identifier.Text))
                        yield return (root.Identifier.Text, root.GetLocation());
                }
            }
        }

        /// <summary>只沿成员、索引与括号链回到根标识符；其他表达式返回 null，避免把未知形式的写入误判给只读参数。</summary>
        private static IdentifierNameSyntax? LeftmostIdentifier(ExpressionSyntax expression)
        {
            ExpressionSyntax current = expression;
            while (true)
            {
                switch (current)
                {
                    case IdentifierNameSyntax id:
                        return id;
                    case MemberAccessExpressionSyntax m:
                        current = m.Expression;
                        break;
                    case ElementAccessExpressionSyntax e:
                        current = e.Expression;
                        break;
                    case ParenthesizedExpressionSyntax p:
                        current = p.Expression;
                        break;
                    default:
                        return null;
                }
            }
        }
    }
}
