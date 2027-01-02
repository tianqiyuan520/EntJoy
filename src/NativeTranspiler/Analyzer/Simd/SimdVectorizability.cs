using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// "这段 body 能不能向量化"的唯一判据（F-2 / B3 项）。
    ///
    /// 背景：`SimdControlFlowGenerator` 命中本判据时整段退回 per-lane 标量循环——产物正确但没有
    /// 任何 SIMD 收益，且原先是静默的。现在同一判据同时被两处使用：
    /// · 发射侧 <see cref="SimdControlFlowGenerator"/>：决定是否走 per-lane；
    /// · 校验侧 <c>NativeTranspileValidator</c>：命中即报 NT031（error），让"以为开了向量化、实际
    /// 跑标量"这件事在构建期就暴露。
    /// 必须是同一份实现：把规则抄两遍，只修一处，正是本仓库踩过的坑
    /// （NT-13 数字字面量后缀）。
    /// </summary>
    internal static class SimdVectorizability
    {
        /// <summary>
        /// 是否存在「无法向量化」的调用：
        /// - <c>Interlocked.*</c>：per-lane 原子递增/加（源里每 lane 各自一次原子操作，向量化无意义）
        /// 命中即整段退回 per-lane 标量循环 —— 宁可慢，不可生成错代码。
        /// </summary>
        public static bool HasNonVectorizableCall(SyntaxNode node, SimdVariableAnalyzer varAnalyzer)
            => HasNonVectorizableCall(node, varAnalyzer, out _, null);

        /// <summary>同上，并给出触发原因（供 NT031 报错信息指名道姓，而不是只说"不可向量化"）。</summary>
        public static bool HasNonVectorizableCall(SyntaxNode node, SimdVariableAnalyzer varAnalyzer, out string? reason)
            => HasNonVectorizableCall(node, varAnalyzer, out reason, null);

        public static bool HasNonVectorizableCall(SyntaxNode node, SimdVariableAnalyzer varAnalyzer, out string? reason,
            IReadOnlyList<SimdStagedChunkWrite>? allowedStagedValueIncrements)
        {
            reason = null;
            bool IsAllowedStagedValueIncrement(ExpressionSyntax expression)
            {
                if (allowedStagedValueIncrements == null || allowedStagedValueIncrements.Count == 0) return false;
                ExpressionSyntax? operand = expression switch
                {
                    PrefixUnaryExpressionSyntax pre => pre.Operand,
                    PostfixUnaryExpressionSyntax post => post.Operand,
                    _ => null
                };
                if (operand == null) return false;
                var original = SourceSyntax.Original(varAnalyzer.SemanticModel, operand);
                return allowedStagedValueIncrements.Any(staged =>
                    ReferenceEquals(staged.Target, operand) || ReferenceEquals(staged.Target, original));
            }
            foreach (var loop in node.DescendantNodesAndSelf().OfType<ForStatementSyntax>())
            {
                if (HasUnsupportedLoopControl(loop, varAnalyzer.SemanticModel, out reason))
                    return true;
            }
            if (SimdIntegerDivisionSafety.TryFindUnsafeDivision(node, varAnalyzer.SemanticModel, out reason))
                return true;
            foreach (var expr in node.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
            {
                if (expr.Parent is not ExpressionStatementSyntax and not ForStatementSyntax
                    && (expr is PrefixUnaryExpressionSyntax pre
                        && pre.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        && pre.Operand is not IdentifierNameSyntax
                        || expr is PostfixUnaryExpressionSyntax post
                        && post.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                        && post.Operand is not IdentifierNameSyntax)
                    && !IsAllowedStagedValueIncrement(expr))
                {
                    reason = "increment or decrement of a non-local used as a value";
                    return true;
                }
            }
            if (HasUnsafeStructLocalFieldMutation(node, varAnalyzer.SemanticModel, out reason))
                return true;
            foreach (var inv in node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                var bound = SymbolHelper.GetBoundSymbol(varAnalyzer.SemanticModel, inv) as IMethodSymbol;
                if (bound != null
                    && SimdMathCapabilities.IsMapped(bound)
                    && !SimdMathCapabilities.SupportsVaryingOperand(bound)
                    && inv.ArgumentList.Arguments.Any(arg => varAnalyzer.ClassifyExpression(arg.Expression) >= VarKind.Varying))
                {
                    reason = $"varying math argument of type {bound.Parameters[0].Type}";
                    return true;
                }
                if (bound != null)
                {
                    if (NativeApiSurface.IsInterlockedAtomic(bound))
                    {
                        reason = $"Interlocked.{bound.Name}";
                        return true;
                    }
                    if (NativeApiSurface.IsUnsafeUtilityArrayElementAsRef(bound))
                    {
                        reason = "UnsafeUtility.ArrayElementAsRef";
                        return true;
                    }
                    if (SimdMathCapabilities.IsMapped(bound)
                        || SimdMathCapabilities.IsEntJoyMathCall(bound)
                        || NativeApiSurface.IsNativeArrayPointerAccess(bound))
                        continue;
                }

                foreach (var arg in inv.ArgumentList?.Arguments ?? default)
                {
                    try
                    {
                        if (varAnalyzer.ClassifyExpression(arg.Expression) >= VarKind.Varying)
                        {
                            reason = $"user/static call {(bound?.Name ?? inv.Expression.ToString())}(...) with a varying argument";
                            return true;
                        }
                    }
                    catch { }
                }
            }

            // 裸指针 + varying 下标 + 宽元素（float2/int2/自定义结构）：SIMD 路径只能取 lane0，
            // 等于每 lane 重复写同一地址 —— 静默错解，必须整段退回。
            // EmitElementStore 的掩码写，能正确向量化。
            foreach (var ea in node.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (ea.ArgumentList?.Arguments.Count == 0) continue;
                if (ea.Expression is not IdentifierNameSyntax baseId) continue;
                if (!varAnalyzer.TryGetPointerElemCpp(baseId, out var elemCpp)) continue;
                if (elemCpp == "double" || elemCpp == "float" || elemCpp == "int" || elemCpp == "unsigned char" || elemCpp == "signed char"
                    || elemCpp == "unsigned int" || elemCpp == "short" || elemCpp == "unsigned short" || elemCpp == "bool")
                    continue;
                if (varAnalyzer.TryGetPointerSourceName(baseId.Identifier.Text, out _)
                    && ea.Parent is MemberAccessExpressionSyntax member
                    && ReferenceEquals(member.Expression, ea))
                {
                    var memberType = SymbolHelper.GetBoundType(varAnalyzer.SemanticModel, member);
                    string memberCpp = memberType != null
                        ? NativeTranspiler.MapCSharpTypeToCpp(memberType)
                        : "";
                    if (memberCpp is "int" or "unsigned int" or "unsigned char" or "signed char"
                        or "short" or "unsigned short" or "bool" or "float" or "double")
                        continue;
                }
                try
                {
                    if (varAnalyzer.ClassifyExpression(ea.ArgumentList.Arguments[0].Expression) >= VarKind.Varying)
                    {
                        reason = $"deref of pointer '{baseId.Identifier.Text}' ({elemCpp}) at a varying index";
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        private static bool HasUnsafeStructLocalFieldMutation(SyntaxNode node, SemanticModel model, out string? reason)
        {
            reason = null;
            var positions = new Dictionary<ILocalSymbol, (int First, int Last)>(SymbolEqualityComparer.Default);
            foreach (var expr in node.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
            {
                ExpressionSyntax? target = expr switch
                {
                    AssignmentExpressionSyntax assignment => assignment.Left,
                    PrefixUnaryExpressionSyntax prefix
                        when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        => prefix.Operand,
                    PostfixUnaryExpressionSyntax postfix
                        when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                        => postfix.Operand,
                    _ => null
                };
                if (target is not MemberAccessExpressionSyntax member)
                    continue;
                ExpressionSyntax receiver = member.Expression;
                while (receiver is MemberAccessExpressionSyntax nested)
                    receiver = nested.Expression;
                if (receiver is not IdentifierNameSyntax receiverId
                    || model.GetSymbolInfo(receiverId).Symbol is not ILocalSymbol local)
                    continue;
                positions[local] = positions.TryGetValue(local, out var span)
                    ? (System.Math.Min(span.First, target.SpanStart), System.Math.Max(span.Last, target.SpanStart))
                    : (target.SpanStart, target.SpanStart);
            }
            if (positions.Count == 0) return false;
            reason = "struct-local field mutation requires copy semantics";
            if (node.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or ContinueStatementSyntax
                    or BreakStatementSyntax or GotoStatementSyntax or ThrowStatementSyntax))
                return true;
            if (node.DescendantNodes().Any(n => n is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax))
                return true;
            foreach (var pair in positions)
            {
                var local = pair.Key;
                var declaration = node.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()
                    .FirstOrDefault(v => SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(v), local));
                if (declaration?.Initializer?.Value is not ElementAccessExpressionSyntax initialAccess
                    || initialAccess.Expression is not IdentifierNameSyntax initialArray
                    || initialAccess.ArgumentList.Arguments.Count != 1)
                    return true;
                var arrayType = model.GetTypeInfo(initialArray).Type;
                if (arrayType == null || !NativeTranspiler.IsEntJoyContainerNamed(arrayType, Config.NativeArray))
                    return true;
                var elementType = NativeTranspiler.GetContainerElementType(arrayType);
                if (elementType == null || SimdVectorTypes.IsPair(NativeTranspiler.MapCSharpTypeToCpp(elementType)))
                    return true;
                var arraySymbol = model.GetSymbolInfo(initialArray).Symbol;
                if (arraySymbol == null) return true;
                int arrayReferences = node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Count(id => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, arraySymbol));
                if (arrayReferences != 2) return true;
                var writebacks = node.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                    .Where(assignment => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        && assignment.Left is ElementAccessExpressionSyntax leftAccess
                        && leftAccess.Expression is IdentifierNameSyntax leftArray
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(leftArray).Symbol, arraySymbol)
                        && leftAccess.ArgumentList.Arguments.Count == 1
                        && assignment.Right is IdentifierNameSyntax rightLocal
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(rightLocal).Symbol, local)
                        && leftAccess.ArgumentList.Arguments[0].Expression.ToString()
                            == initialAccess.ArgumentList.Arguments[0].Expression.ToString())
                    .ToList();
                if (writebacks.Count != 1 || writebacks[0].SpanStart <= pair.Value.Last) return true;
                var declarationStatement = declaration.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
                var writebackStatement = writebacks[0].Ancestors().OfType<StatementSyntax>().FirstOrDefault();
                if (declarationStatement?.Parent is not BlockSyntax declarationBlock
                    || !ReferenceEquals(writebackStatement?.Parent, declarationBlock))
                    return true;
            }
            return false;
        }

        // 校验与发射共用循环控制分析，避免接受后被改写成不同的计数序列。
        private static bool HasUnsupportedLoopControl(ForStatementSyntax loop, SemanticModel model, out string? reason)
        {
            bool supported = IntForLoop.TryAnalyze(loop, model, out _);
            reason = supported ? null : "for loop requires a body-readonly int counter, a relational bound, and a constant nonzero additive step";
            return !supported;
        }

    }
}
