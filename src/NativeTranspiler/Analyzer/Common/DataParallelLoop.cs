// 数据并行循环识别：整段方法体/Execute 体恰为一个逐元素计数循环时，
// 后端可以把它摊到整条 SIMD 链路上（ISPC 用 foreach，AutoSIMD 用 si 循环）。
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer.Common
{
    internal sealed class DataParallelLoop
    {
        public ForStatementSyntax Loop { get; }
        public string Counter { get; }
        public IntForLoop Range { get; }
        private readonly List<(string Left, string Right)> _possibleAliases;

        private DataParallelLoop(ForStatementSyntax loop, string counter, IntForLoop range,
            List<(string Left, string Right)> possibleAliases)
        {
            Loop = loop;
            Counter = counter;
            Range = range;
            _possibleAliases = possibleAliases;
        }

        public static DataParallelLoop? AnalyzeSole(BlockSyntax body, SemanticModel model, bool requireSameIndex = false)
            => body.Statements.Count == 1 && body.Statements[0] is ForStatementSyntax loop
                ? Analyze(loop, model, requireSameIndex) : null;

        public static DataParallelLoop? Analyze(ForStatementSyntax loop, SemanticModel model, bool requireSameIndex = false)
        {
            if (!IntForLoop.TryAnalyze(loop, model, out var info)
                || info.Step != 1 || info.Comparison != SyntaxKind.LessThanExpression
                || model.GetTypeInfo(info.Bound).ConvertedType?.SpecialType != SpecialType.System_Int32
                || !IsUniformScalarExpression(info.Start, model) || !IsUniformScalarExpression(info.Bound, model))
                return null;
            var variable = loop.Declaration!.Variables[0];
            var counter = model.GetDeclaredSymbol(variable);
            var possibleAliases = new List<(string, string)>();
            return TryAnalyzeLoopBody(loop.Statement, counter, model, possibleAliases, requireSameIndex)
                ? new DataParallelLoop(loop, variable.Identifier.ValueText, info, possibleAliases) : null;
        }

        /// <summary>循环变量与边界的取值在 gang 内一致（字面量、参数、字段、循环外局部及其算术）。</summary>
        private static bool IsUniformScalarExpression(ExpressionSyntax expr, SemanticModel model)
        {
            if (model.GetConstantValue(expr).HasValue) return true;
            switch (expr)
            {
                case ParenthesizedExpressionSyntax paren:
                    return IsUniformScalarExpression(paren.Expression, model);
                case CastExpressionSyntax cast:
                    return IsBuiltIn(cast, model)
                        && IsUniformScalarExpression(cast.Expression, model);
                case IdentifierNameSyntax id:
                    return model.GetSymbolInfo(id).Symbol is IParameterSymbol { RefKind: RefKind.None }
                        or IFieldSymbol { IsVolatile: false } or ILocalSymbol { RefKind: RefKind.None };
                case BinaryExpressionSyntax bin:
                    return IsBuiltIn(bin, model)
                        && IsUniformScalarExpression(bin.Left, model) && IsUniformScalarExpression(bin.Right, model);
                case PrefixUnaryExpressionSyntax unary when unary.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression or SyntaxKind.LogicalNotExpression:
                    return IsBuiltIn(unary, model) && IsUniformScalarExpression(unary.Operand, model);
                default:
                    return false;
            }
        }

        private static bool IsBuiltIn(ExpressionSyntax expression, SemanticModel model)
            => model.GetSymbolInfo(expression).Symbol is not IMethodSymbol { MethodKind: not MethodKind.BuiltinOperator };

        /// <summary>
        /// 循环体是否与 lane 无关：没有跳出、没有跨迭代写、没有副作用调用。
        /// 只改循环体内声明的局部，数组只在"同一个下标"上读写。
        /// </summary>
        private static bool TryAnalyzeLoopBody(StatementSyntax body, ISymbol counter, SemanticModel model,
            List<(string, string)> possibleAliases, bool requireSameIndex)
        {
            var innerLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            // 局部声明有两种：语句形式（`int x = ...;`）与 for/using 的声明形式（`for (int k = 0; ...)`）。
            foreach (var declaration in body.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>())
                foreach (var variable in declaration.Variables)
                    if (model.GetDeclaredSymbol(variable) is ILocalSymbol symbol)
                        innerLocals.Add(symbol);

            var arrays = new Dictionary<ISymbol, (bool Written, bool AllExact)>(SymbolEqualityComparer.Default);

            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case BreakStatementSyntax:
                    case ContinueStatementSyntax:
                    case ReturnStatementSyntax:
                    case ThrowStatementSyntax:
                    case GotoStatementSyntax:
                    case RefExpressionSyntax:
                    case ArgumentSyntax argument when argument.RefOrOutKeyword.RawKind != 0:
                    case PrefixUnaryExpressionSyntax address when address.IsKind(SyntaxKind.AddressOfExpression):
                        return false;
                }

                if (node is InvocationExpressionSyntax invocation && !IsPureMathCall(invocation, model))
                    return false;

                var target = MutationTarget(node);
                if (target != null && !IsLaneLocalTarget(target, innerLocals, model)) return false;

                if (node is ElementAccessExpressionSyntax access)
                {
                    if (access.ArgumentList.Arguments.Count != 1 || access.Expression is not IdentifierNameSyntax
                        || model.GetSymbolInfo(access.Expression).Symbol is not { } buffer || !IsArray(buffer))
                        return false;
                    var index = Unwrap(access.ArgumentList.Arguments[0].Expression);
                    bool exact = SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(index).Symbol, counter);
                    ExpressionSyntax destination = access;
                    while (destination.Parent is ParenthesizedExpressionSyntax parens) destination = parens;
                    bool written = MutationTarget(destination.Parent) == access;
                    arrays[buffer] = arrays.TryGetValue(buffer, out var previous)
                        ? (written || previous.Written, exact && previous.AllExact) : (written, exact);
                }
            }

            var buffers = arrays.ToArray();
            for (int i = 0; i < buffers.Length; i++)
            {
                var (buffer, access) = (buffers[i].Key, buffers[i].Value);
                if (!access.AllExact && (access.Written || requireSameIndex)) return false;
                for (int j = 0; j < i; j++)
                    if (access.Written || buffers[j].Value.Written)
                        possibleAliases.Add((buffer.Name, buffers[j].Key.Name));
            }

            return true;
        }

        private static ExpressionSyntax? MutationTarget(SyntaxNode? node) => node switch
        {
            AssignmentExpressionSyntax assignment => Unwrap(assignment.Left),
            PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression
                or SyntaxKind.PreDecrementExpression => Unwrap(prefix.Operand),
            PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression
                or SyntaxKind.PostDecrementExpression => Unwrap(postfix.Operand),
            _ => null
        };

        private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            return expression;
        }

        private static bool IsLaneLocalTarget(ExpressionSyntax left, HashSet<ISymbol> innerLocals, SemanticModel model)
            => left is ElementAccessExpressionSyntax || left is IdentifierNameSyntax
                && model.GetSymbolInfo(left).Symbol is ILocalSymbol local && innerLocals.Contains(local);

        private static bool IsArray(ISymbol symbol)
        {
            var type = symbol switch
            {
                IFieldSymbol { IsStatic: false } field => field.Type,
                IParameterSymbol { RefKind: RefKind.None } parameter => parameter.Type,
                _ => null
            };
            return NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeArray);
        }

        // All addresses and byte sizes use unsigned arithmetic, including on 32-bit targets.
        public string DisjointRanges(string addressType)
        {
            string Start(string name) => $"(({addressType}){name}_ptr)";
            string End(string name) => $"({Start(name)} + ({addressType}){name}_length * sizeof({name}_ptr[0]))";
            return string.Join(" && ", _possibleAliases.Select(pair =>
                $"({End(pair.Left)} <= {Start(pair.Right)} || {End(pair.Right)} <= {Start(pair.Left)})"));
        }

        /// <summary>只放行 System.Math / System.MathF 的静态调用（纯函数，无副作用）。</summary>
        private static bool IsPureMathCall(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
            if (!method.IsStatic || method.Parameters.Any(p => p.RefKind != RefKind.None)) return false;
            string type = method.ContainingType?.ToDisplayString() ?? "";
            return type is "System.Math" or "System.MathF";
        }
    }
}
