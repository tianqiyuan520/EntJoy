using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class SimdControlFlowGenerator
    {

        private string TranslateSwitchExpression(SwitchExpressionSyntax switchExpression)
        {
            switchExpression = SourceSyntax.Original(_semanticModel, switchExpression) as SwitchExpressionSyntax
                ?? switchExpression;
            string marker = $"/*{UnsupportedMarkers.Expr}SIMD_SwitchExpression*/ 0";
            var selectorType = SymbolHelper.GetBoundType(_semanticModel, switchExpression.GoverningExpression);
            string cppType = selectorType != null ? NativeTranspiler.MapCSharpTypeToCpp(selectorType) : "";
            string? simdType = GetSIMDTypeString(cppType);
            if (simdType == null && cppType == "unsigned int")
                simdType = "simd_value<int>";
            if (simdType == null
                && SimdVectorTypes.LeafName(cppType) is "unsigned char" or "signed char" or "unsigned short" or "short" or "bool")
                simdType = "simd_value<int>";
            if (simdType != "simd_value<int>" && simdType != "simd_value<uint>")
                return marker;

            var resultType = _semanticModel.GetTypeInfo(switchExpression).ConvertedType
                ?? _semanticModel.GetTypeInfo(switchExpression).Type;
            if (resultType == null) return marker;
            string resultCppType = NativeTranspiler.MapCSharpTypeToCpp(resultType);
            string storageType;
            if (resultCppType is "float" or "double") storageType = resultCppType;
            else if (resultCppType is "int" or "unsigned int" or "unsigned char" or "signed char"
                or "short" or "unsigned short" or "bool")
                storageType = "int";
            else return marker;

            string selectorTemp = $"__autosimd_switch_selector_{_labelCounter++}";
            string selectorExpression;
            if (_varAnalyzer.ClassifyExpression(switchExpression.GoverningExpression) >= VarKind.Varying)
                selectorExpression = selectorType?.SpecialType == SpecialType.System_Boolean
                    ? TranslateVaryingValue(switchExpression.GoverningExpression, "bool")
                    : TranslateExpression(switchExpression.GoverningExpression).Trim();
            else if (selectorType?.SpecialType == SpecialType.System_Boolean)
                selectorExpression = TranslateVaryingValue(switchExpression.GoverningExpression, "bool");
            else
            {
                string scalarSelector = TranslateExpression(switchExpression.GoverningExpression).Trim();
                selectorExpression = simdType == "simd_value<uint>"
                    ? $"{simdType}::broadcast(static_cast<unsigned int>({scalarSelector}))"
                    : $"{simdType}::broadcast(static_cast<int>({scalarSelector}))";
            }
            AppendLine($"{simdType} {selectorTemp} = {selectorExpression};");

            string resultVar = $"__autosimd_switch_value_{_labelCounter++}";
            string init = storageType == "double"
                ? "simd_value<double>::broadcast(0.0)"
                : storageType == "float"
                    ? "simd_value<float>::broadcast(0.0f)"
                    : "simd_value<int>(0)";
            AppendLine($"simd_value<{storageType}> {resultVar} = {init};");
            string remainingVar = $"__autosimd_switch_remaining_{_labelCounter++}";
            AppendLine($"simd_mask {remainingVar} = {_currentMask};");

            bool hasUnguardedDiscard = false;
            bool hasExhaustiveArm = HasExhaustiveUnguardedArm(switchExpression, selectorType);
            foreach (var arm in switchExpression.Arms)
            {
                if (arm.Pattern is DiscardPatternSyntax && arm.WhenClause == null)
                {
                    string? discardValue = TranslateSwitchExpressionArmValue(arm.Expression, resultCppType, storageType);
                    if (discardValue == null) return marker;
                    AppendLine($"{resultVar} = blend({resultVar}, {discardValue}, {remainingVar});");
                    AppendLine($"{remainingVar} = simd_mask::from_bool(false);");
                    hasUnguardedDiscard = true;
                    break;
                }
                var armPatternSymbols = new List<ILocalSymbol>();
                string patternMask;
                if (arm.Pattern is DiscardPatternSyntax)
                    patternMask = "simd_mask::all_true()";
                else if (TryExtractDeclarationPatterns(arm.Pattern, out var declarations, out var remainingPatterns)
                    && declarations.Count > 0)
                {
                    foreach (var declaration in declarations)
                        if (!IsMatchingDeclarationPattern(declaration, selectorType)) return marker;
                    patternMask = "simd_mask::all_true()";
                    foreach (var remainingPattern in remainingPatterns)
                    {
                        if (!TryTranslateSwitchPatternMask(selectorTemp, simdType, remainingPattern, selectorType,
                            out var partMask)) return marker;
                        patternMask = $"({patternMask} & ({partMask}))";
                    }
                    foreach (var declaration in declarations)
                    {
                        if (declaration.Designation is SingleVariableDesignationSyntax variable)
                        {
                            var sourceVariable = SourceSyntax.Original(_semanticModel, variable) as SingleVariableDesignationSyntax
                                ?? variable;
                            if (_semanticModel.GetDeclaredSymbol(sourceVariable) is not ILocalSymbol patternSymbol)
                                return marker;
                            if (!TryGetDeclarationPatternCppType(declaration, out string patternCppType, out _)) return marker;
                            _varAnalyzer.RegisterPatternVariable(patternSymbol, patternCppType);
                            _patternVariableExpressions[patternSymbol] = selectorTemp;
                            armPatternSymbols.Add(patternSymbol);
                        }
                        else if (declaration.Designation is not DiscardDesignationSyntax)
                            return marker;
                    }
                }
                else if (!TryTranslateSwitchPatternMask(selectorTemp, simdType, arm.Pattern, selectorType,
                    out patternMask))
                    return marker;
                if (arm.WhenClause != null)
                    patternMask = $"({patternMask} & ({TranslateCondition(arm.WhenClause.Condition)}))";
                string? armValue = TranslateSwitchExpressionArmValue(arm.Expression, resultCppType, storageType);
                if (armValue == null)
                {
                    foreach (var symbol in armPatternSymbols) _patternVariableExpressions.Remove(symbol);
                    return marker;
                }
                string matchedVar = $"__autosimd_switch_arm_{_labelCounter++}";
                AppendLine($"simd_mask {matchedVar} = {remainingVar} & ({patternMask});");
                AppendLine($"{resultVar} = blend({resultVar}, {armValue}, {matchedVar});");
                AppendLine($"{remainingVar} = {remainingVar} & ~{matchedVar};");
                foreach (var symbol in armPatternSymbols) _patternVariableExpressions.Remove(symbol);
            }
            if (!hasUnguardedDiscard && !hasExhaustiveArm)
                return marker;
            return resultVar;
        }

        private bool HasExhaustiveUnguardedArm(SwitchExpressionSyntax switchExpression, ITypeSymbol? selectorType)
        {
            bool sawTrue = false, sawFalse = false;
            int boolCoverage = 0;
            var orderedCoverage = new List<(long Lo, long Hi)>();
            foreach (var arm in switchExpression.Arms)
            {
                if (!IsGuaranteedTrueGuard(arm)) continue;
                PatternSyntax pattern = arm.Pattern;
                while (pattern is ParenthesizedPatternSyntax parenthesized) pattern = parenthesized.Pattern;
                if (pattern is DiscardPatternSyntax) return true;
                if (pattern is TypePatternSyntax typePattern && IsMatchingTypePattern(typePattern, selectorType))
                    return true;
                if (pattern is DeclarationPatternSyntax declaration
                    && IsMatchingDeclarationPattern(declaration, selectorType)
                    && TryExtractDeclarationPattern(declaration, out var extracted, out var remaining)
                    && extracted != null && remaining.Count == 0)
                    return true;
                if (selectorType?.SpecialType == SpecialType.System_Boolean
                    && pattern is ConstantPatternSyntax constant
                    && _semanticModel.GetConstantValue(constant.Expression) is { HasValue: true, Value: bool value })
                {
                    if (value) sawTrue = true;
                    else sawFalse = true;
                }
                if (selectorType?.SpecialType == SpecialType.System_Boolean)
                {
                    int coverage = GetBoolPatternCoverage(pattern, selectorType);
                    if (coverage >= 0)
                    {
                        boolCoverage |= coverage;
                        if (boolCoverage == 3) return true;
                    }
                }
                if (selectorType != null && TryGetOrderedSelectorDomain(
                    selectorType.SpecialType, out long domainMin, out long domainMax))
                {
                    var armCoverage = GetOrderedPatternIntervals(
                        pattern, selectorType, domainMin, domainMax);
                    if (armCoverage != null)
                    {
                        orderedCoverage = NormalizeOrderedIntervals(
                            orderedCoverage.Concat(armCoverage));
                        if (orderedCoverage.Count == 1
                            && orderedCoverage[0].Lo <= domainMin
                            && orderedCoverage[0].Hi >= domainMax)
                            return true;
                    }
                }
            }
            return selectorType?.SpecialType == SpecialType.System_Boolean && sawTrue && sawFalse;
        }

        private bool IsGuaranteedTrueGuard(SwitchExpressionArmSyntax arm)
        {
            if (arm.WhenClause == null) return true;
            var constant = SourceSyntax.Constant(_semanticModel, arm.WhenClause.Condition);
            return constant.HasValue && constant.Value is true;
        }

        private static bool TryGetOrderedSelectorDomain(SpecialType type, out long minimum, out long maximum)
        {
            switch (type)
            {
                case SpecialType.System_SByte: minimum = sbyte.MinValue; maximum = sbyte.MaxValue; return true;
                case SpecialType.System_Byte: minimum = byte.MinValue; maximum = byte.MaxValue; return true;
                case SpecialType.System_Int16: minimum = short.MinValue; maximum = short.MaxValue; return true;
                case SpecialType.System_UInt16: minimum = ushort.MinValue; maximum = ushort.MaxValue; return true;
                case SpecialType.System_Int32: minimum = int.MinValue; maximum = int.MaxValue; return true;
                case SpecialType.System_UInt32: minimum = uint.MinValue; maximum = uint.MaxValue; return true;
                case SpecialType.System_Char: minimum = char.MinValue; maximum = char.MaxValue; return true;
                default: minimum = 0; maximum = -1; return false;
            }
        }

        private static List<(long Lo, long Hi)> NormalizeOrderedIntervals(
            IEnumerable<(long Lo, long Hi)> intervals)
        {
            var ordered = intervals.Where(interval => interval.Lo <= interval.Hi)
                .OrderBy(interval => interval.Lo).ThenBy(interval => interval.Hi).ToList();
            var result = new List<(long Lo, long Hi)>();
            foreach (var interval in ordered)
            {
                if (result.Count == 0 || interval.Lo > result[result.Count - 1].Hi + 1)
                {
                    result.Add(interval);
                    continue;
                }
                var previous = result[result.Count - 1];
                result[result.Count - 1] = (previous.Lo, Math.Max(previous.Hi, interval.Hi));
            }
            return result;
        }

        private static List<(long Lo, long Hi)> IntersectOrderedIntervals(
            List<(long Lo, long Hi)> left, List<(long Lo, long Hi)> right)
        {
            var result = new List<(long Lo, long Hi)>();
            foreach (var a in left)
            foreach (var b in right)
            {
                long lo = Math.Max(a.Lo, b.Lo);
                long hi = Math.Min(a.Hi, b.Hi);
                if (lo <= hi) result.Add((lo, hi));
            }
            return NormalizeOrderedIntervals(result);
        }

        private static List<(long Lo, long Hi)> ComplementOrderedIntervals(
            List<(long Lo, long Hi)> intervals, long domainMin, long domainMax)
        {
            var result = new List<(long Lo, long Hi)>();
            long cursor = domainMin;
            foreach (var (lo, hi) in NormalizeOrderedIntervals(intervals))
            {
                if (cursor < lo) result.Add((cursor, lo - 1));
                if (hi >= cursor) cursor = hi + 1;
            }
            if (cursor <= domainMax) result.Add((cursor, domainMax));
            return result;
        }

        private bool TryGetIntegralConstant(ExpressionSyntax expression, out long number)
        {
            number = 0;
            var constantValue = _semanticModel.GetConstantValue(expression);
            if (!constantValue.HasValue) return false;
            switch (constantValue.Value)
            {
                case sbyte value: number = value; return true;
                case byte value: number = value; return true;
                case short value: number = value; return true;
                case ushort value: number = value; return true;
                case int value: number = value; return true;
                case uint value: number = value; return true;
                case long value: number = value; return true;
                case char value: number = value; return true;
                default: return false;
            }
        }

        private List<(long Lo, long Hi)>? GetOrderedPatternIntervals(
            PatternSyntax pattern, ITypeSymbol selectorType, long domainMin, long domainMax)
        {
            while (pattern is ParenthesizedPatternSyntax parenthesized) pattern = parenthesized.Pattern;
            if (TryExtractDeclarationPatterns(pattern, out var declarations, out var remainingPatterns)
                && declarations.Count > 0)
            {
                foreach (var declaration in declarations)
                    if (!IsMatchingDeclarationPattern(declaration, selectorType)) return null;
                var intervals = new List<(long Lo, long Hi)> { (domainMin, domainMax) };
                foreach (var part in remainingPatterns)
                {
                    var partIntervals = GetOrderedPatternIntervals(
                        part, selectorType, domainMin, domainMax);
                    if (partIntervals == null) return null;
                    intervals = IntersectOrderedIntervals(intervals, partIntervals);
                }
                return intervals;
            }
            if (pattern is DiscardPatternSyntax
                || pattern is TypePatternSyntax typePattern
                    && IsMatchingTypePattern(typePattern, selectorType))
                return new List<(long Lo, long Hi)> { (domainMin, domainMax) };
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
            {
                var inner = GetOrderedPatternIntervals(
                    negated.Pattern, selectorType, domainMin, domainMax);
                return inner == null ? null
                    : ComplementOrderedIntervals(inner, domainMin, domainMax);
            }
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text is "and" or "or")
            {
                var left = GetOrderedPatternIntervals(
                    binary.Left, selectorType, domainMin, domainMax);
                var right = GetOrderedPatternIntervals(
                    binary.Right, selectorType, domainMin, domainMax);
                if (left == null || right == null) return null;
                return binary.OperatorToken.Text == "and"
                    ? IntersectOrderedIntervals(left, right)
                    : NormalizeOrderedIntervals(left.Concat(right));
            }
            string comparison;
            ExpressionSyntax constantExpression;
            if (pattern is RelationalPatternSyntax relational)
            {
                comparison = relational.OperatorToken.Text;
                constantExpression = relational.Expression;
            }
            else if (pattern is ConstantPatternSyntax constant)
            {
                comparison = "==";
                constantExpression = constant.Expression;
            }
            else return null;
            if (!TryGetIntegralConstant(constantExpression, out long number)) return null;
            var result = new List<(long Lo, long Hi)>();
            switch (comparison)
            {
                case ">":
                    if (number < domainMax) result.Add((Math.Max(domainMin, number + 1), domainMax));
                    break;
                case ">=":
                    if (number <= domainMax) result.Add((Math.Max(domainMin, number), domainMax));
                    break;
                case "<":
                    if (number > domainMin) result.Add((domainMin, Math.Min(domainMax, number - 1)));
                    break;
                case "<=":
                    if (number >= domainMin) result.Add((domainMin, Math.Min(domainMax, number)));
                    break;
                case "==":
                    if (number >= domainMin && number <= domainMax) result.Add((number, number));
                    break;
                case "!=":
                    if (number < domainMin || number > domainMax) result.Add((domainMin, domainMax));
                    else
                    {
                        if (number > domainMin) result.Add((domainMin, number - 1));
                        if (number < domainMax) result.Add((number + 1, domainMax));
                    }
                    break;
                default:
                    return null;
            }
            return NormalizeOrderedIntervals(result);
        }

        private int GetBoolPatternCoverage(PatternSyntax pattern, ITypeSymbol selectorType)
        {
            if (pattern is ParenthesizedPatternSyntax parenthesized)
                return GetBoolPatternCoverage(parenthesized.Pattern, selectorType);
            if (TryExtractDeclarationPatterns(pattern, out var declarations, out var remainingPatterns)
                && declarations.Count > 0)
            {
                foreach (var declaration in declarations)
                    if (!IsMatchingDeclarationPattern(declaration, selectorType)) return -1;
                int coverage = 3;
                foreach (var part in remainingPatterns)
                {
                    int partCoverage = GetBoolPatternCoverage(part, selectorType);
                    if (partCoverage < 0) return -1;
                    coverage &= partCoverage;
                }
                return coverage;
            }
            if (pattern is DiscardPatternSyntax
                || pattern is TypePatternSyntax typePattern
                    && IsMatchingTypePattern(typePattern, selectorType))
                return 3;
            if (pattern is ConstantPatternSyntax constant
                && _semanticModel.GetConstantValue(constant.Expression) is { HasValue: true, Value: bool value })
                return value ? 2 : 1;
            if (pattern is UnaryPatternSyntax negated && negated.OperatorToken.Text == "not")
            {
                int inner = GetBoolPatternCoverage(negated.Pattern, selectorType);
                return inner < 0 ? -1 : (~inner) & 3;
            }
            if (pattern is BinaryPatternSyntax binary && binary.OperatorToken.Text is "and" or "or")
            {
                int left = GetBoolPatternCoverage(binary.Left, selectorType);
                int right = GetBoolPatternCoverage(binary.Right, selectorType);
                if (binary.OperatorToken.Text == "and")
                {
                    if (left == 0 || right == 0) return 0;
                    if (left < 0 || right < 0) return -1;
                    return left & right;
                }
                if (left == 3 || right == 3) return 3;
                if (left < 0 || right < 0) return -1;
                return left | right;
            }
            return -1;
        }

        private string? TranslateSwitchExpressionArmValue(ExpressionSyntax expression,
            string resultCppType, string storageType)
        {
            if (!IsPureSwitchExpressionValue(expression)) return null;
            if (resultCppType == "bool")
            {
                var armType = _semanticModel.GetTypeInfo(expression).Type;
                if (armType?.SpecialType != SpecialType.System_Boolean) return null;
                return TranslateVaryingValue(expression, "bool");
            }
            string value = TranslateVaryingValue(expression, resultCppType);
            bool varying = _varAnalyzer.ClassifyExpression(expression) >= VarKind.Varying;
            if (storageType == "double") return value;
            if (storageType == "float")
            {
                if (!varying) return $"simd_value<float>((float)({value}))";
                var armType = _semanticModel.GetTypeInfo(expression).Type;
                if (armType?.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
                    return armType.SpecialType == SpecialType.System_Double
                        ? $"static_cast<simd_value<float>>({value})"
                        : value;
                return $"static_cast<simd_value<float>>({value})";
            }
            if (!varying) value = $"simd_value<int>({value})";
            if (SimdVectorTypes.NarrowTruncFn(resultCppType) is { } trunc)
                value = $"{trunc}({value})";
            return value;
        }

        private bool IsPureSwitchExpressionValue(ExpressionSyntax expression)
        {
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is InvocationExpressionSyntax invocation)
                {
                    if (SymbolHelper.GetBoundSymbol(_semanticModel, invocation) is IMethodSymbol method)
                    {
                        if (SystemMathCall.IsMapped(method))
                            continue;
                        if (SimdMathCapabilities.IsEntJoyMathCall(method))
                            continue;
                    }
                    return false;
                }
                if (node is AssignmentExpressionSyntax
                    || node is AnonymousFunctionExpressionSyntax
                    || node is AwaitExpressionSyntax
                    || node is ThrowExpressionSyntax
                    || node is SwitchExpressionSyntax
                    || node is CheckedExpressionSyntax checkedExpr && checkedExpr.Keyword.IsKind(SyntaxKind.CheckedKeyword)
                    || node is PrefixUnaryExpressionSyntax prefix
                        && (prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                            or SyntaxKind.AddressOfExpression or SyntaxKind.PointerIndirectionExpression)
                    || node is PostfixUnaryExpressionSyntax postfix
                        && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
                    return false;
            }
            return true;
        }
    }
}
