using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    /// <summary>循环内 acc = min/max(acc, array[i]) 或 int acc += array[i] 的直接归约描述。</summary>
    internal enum SimdReductionOperation
    {
        Minimum,
        Maximum,
        Sum
    }

    internal sealed class SimdReductionBinding
    {
        public string AccumulatorName;
        public string ArrayName;
        public SimdReductionOperation Operation;
        internal ISymbol TargetSymbol;
    }

    internal sealed class SimdLoopReduction
    {
        /// <summary>
        /// 识别 AutoSIMD Job 内独立的极值/整数求和归约循环；同一数组的 min/max 合并为单次扫描，
        /// 初始累加值参与归约，尾部仍按标量 min/max 顺序合并。
        /// </summary>
        public ForStatementSyntax Loop;
        public IntForLoop Range;
        public string Start;
        public string Bound;
        public List<SimdReductionBinding> Bindings = new();

        public static bool TryCreate(ForStatementSyntax loop, SemanticModel model,
            System.Func<IdentifierNameSyntax, ISymbol, bool> isReductionArray,
            out SimdLoopReduction plan)
        {
            plan = null;
            if (!IntForLoop.TryAnalyze(loop, model, out var range)
                || range.Comparison != SyntaxKind.LessThanExpression
                || range.Step != 1
                || loop.Declaration?.Variables.Count != 1
                || loop.Declaration.Variables[0].Initializer is not { } initializer)
                return false;
            if (!IsStableInteger(initializer.Value, model) || !IsStableInteger(range.Bound, model)) return false;

            var indexSymbol = model.GetDeclaredSymbol(loop.Declaration.Variables[0]) as ILocalSymbol;
            if (indexSymbol == null) return false;
            var statements = loop.Statement is BlockSyntax block
                ? block.Statements
                : new SyntaxList<StatementSyntax>(loop.Statement);
            if (statements.Count == 0) return false;

            var bindings = new List<SimdReductionBinding>();
            var accumulators = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var statement in statements)
            {
                if (!TryReadBinding(statement, loop, model, indexSymbol, isReductionArray, out var binding))
                    return false;
                if (!accumulators.Add(binding.TargetSymbol)) return false;
                bindings.Add(binding);
            }
            if (range.Bound is IdentifierNameSyntax boundIdentifier
                && bindings.Any(binding => SymbolEqualityComparer.Default.Equals(
                    binding.TargetSymbol, model.GetSymbolInfo(boundIdentifier).Symbol)))
                return false;

            plan = new SimdLoopReduction
            {
                Loop = loop,
                Range = range,
                Start = initializer.Value.ToString(),
                Bound = range.Bound.ToString(),
                Bindings = bindings
            };
            return true;
        }

        public static void Emit(StringBuilder sb, SimdLoopReduction plan,
            CppPointerStatementTranslator translator)
        {
            string start = translator.CaptureExpression(plan.Range.Start);
            string bound = translator.CaptureExpression(plan.Range.Bound);
            var groups = plan.Bindings.GroupBy(binding => binding.ArrayName);
            foreach (var group in groups)
            {
                var bindings = group.ToList();
                if (bindings.Count == 2
                    && bindings.Any(binding => binding.Operation == SimdReductionOperation.Minimum)
                    && bindings.Any(binding => binding.Operation == SimdReductionOperation.Maximum))
                {
                    string minimum = bindings.First(binding => binding.Operation == SimdReductionOperation.Minimum).AccumulatorName;
                    string maximum = bindings.First(binding => binding.Operation == SimdReductionOperation.Maximum).AccumulatorName;
                    sb.AppendLine($"EntJoy::Mathematics::Implementation::reduceMinMax({translator.NativeArrayData(bindings[0].ArrayName)}, {start}, {bound}, {minimum}, {maximum});");
                }
                else
                {
                    foreach (var binding in bindings)
                    {
                        if (binding.Operation == SimdReductionOperation.Sum)
                        sb.AppendLine($"{binding.AccumulatorName} = EntJoy::Mathematics::Implementation::reduceIntegerSum({translator.NativeArrayData(binding.ArrayName)}, {start}, {bound}, {binding.AccumulatorName});");
                        else
                        {
                            string op = binding.Operation == SimdReductionOperation.Minimum ? "true" : "false";
                        sb.AppendLine($"{binding.AccumulatorName} = EntJoy::Mathematics::Implementation::reduceExtremum<{op}>({translator.NativeArrayData(binding.ArrayName)}, {start}, {bound}, {binding.AccumulatorName});");
                        }
                    }
                }
            }
        }

        private static bool TryReadBinding(StatementSyntax statement, ForStatementSyntax loop,
            SemanticModel model, ILocalSymbol indexSymbol,
            System.Func<IdentifierNameSyntax, ISymbol, bool> isReductionArray,
            out SimdReductionBinding binding)
        {
            binding = null;
            if (statement is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                || assignment.Left is not IdentifierNameSyntax target)
                return false;

            var targetSymbol = model.GetSymbolInfo(target).Symbol;
            if (targetSymbol is ILocalSymbol localSymbol)
            {
                if (localSymbol.DeclaringSyntaxReferences.Length == 0
                    || localSymbol.DeclaringSyntaxReferences[0].Span.Start >= loop.SpanStart)
                    return false;
            }
            else if (targetSymbol is IFieldSymbol fieldSymbol)
            {
                if (fieldSymbol.IsStatic || fieldSymbol.IsVolatile) return false;
            }
            else return false;
            var targetType = model.GetTypeInfo(target).Type;
            if (targetType == null) return false;

            if (assignment.IsKind(SyntaxKind.AddAssignmentExpression))
            {
                if (targetType.SpecialType != SpecialType.System_Int32
                    || assignment.Right is not ElementAccessExpressionSyntax sumAccess
                    || !TryReadReductionArray(sumAccess, model, indexSymbol, isReductionArray, out var sumArray, out var sumIndex)
                    || !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(sumAccess).Type, targetType))
                    return false;
                if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(sumIndex).Symbol, indexSymbol))
                    return false;
                binding = new SimdReductionBinding
                {
                    AccumulatorName = target.Identifier.ValueText,
                    ArrayName = sumArray.Identifier.ValueText,
                    Operation = SimdReductionOperation.Sum,
                    TargetSymbol = targetSymbol
                };
                return true;
            }

            if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || assignment.Right is not InvocationExpressionSyntax call
                || call.ArgumentList.Arguments.Count != 2
                || call.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax accumulator
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(accumulator).Symbol, targetSymbol)
                || call.ArgumentList.Arguments[1].Expression is not ElementAccessExpressionSyntax access)
                return false;
            if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method
                || method.Name.ToLowerInvariant() is not ("min" or "max")
                || method.Parameters.Length != 2)
                return false;
            string containerName = method.ContainingType?.Name ?? "";
            string containerNamespace = method.ContainingType?.ContainingNamespace?.ToDisplayString() ?? "";
            if (!((containerNamespace == "System" && containerName is "Math" or "MathF")
                || (containerNamespace == "EntJoy.Mathematics" && containerName == "math")))
                return false;
            if (targetType == null || !IsSupportedType(targetType)
                || !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(access).Type, targetType))
                return false;
            if (!TryReadReductionArray(access, model, indexSymbol, isReductionArray, out var array, out var index))
                return false;

            binding = new SimdReductionBinding
            {
                AccumulatorName = target.Identifier.ValueText,
                ArrayName = array.Identifier.ValueText,
                Operation = method.Name.Equals("min", System.StringComparison.OrdinalIgnoreCase)
                    ? SimdReductionOperation.Minimum : SimdReductionOperation.Maximum,
                TargetSymbol = targetSymbol
            };
            return true;
        }

        private static bool TryReadReductionArray(ElementAccessExpressionSyntax access, SemanticModel model,
            ILocalSymbol indexSymbol, System.Func<IdentifierNameSyntax, ISymbol, bool> isReductionArray,
            out IdentifierNameSyntax array, out IdentifierNameSyntax index)
        {
            array = null;
            index = null;
            if (access.ArgumentList.Arguments.Count != 1
                || access.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax valueIndex
                || access.Expression is not IdentifierNameSyntax valueArray
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(valueIndex).Symbol, indexSymbol)
                || !isReductionArray(valueArray, model.GetSymbolInfo(valueArray).Symbol))
                return false;
            index = valueIndex;
            array = valueArray;
            return true;
        }

        private static bool IsSupportedType(ITypeSymbol type)
            => type.SpecialType is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Int32
                || type.Name is "float2" or "int2";

        private static bool IsStableInteger(ExpressionSyntax expression, SemanticModel model)
        {
            if (model.GetConstantValue(expression).Value is int) return true;
            if (expression is IdentifierNameSyntax id)
            {
                var symbol = model.GetSymbolInfo(id).Symbol;
                if (symbol is ILocalSymbol or IParameterSymbol
                    || symbol is IFieldSymbol field && !field.IsVolatile)
                    return true;
            }
            if (expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } member
                && NativeApiSurface.IsSpanOrNativeContainerLength(model.GetSymbolInfo(member).Symbol))
                return true;
            return false;
        }
    }
}
