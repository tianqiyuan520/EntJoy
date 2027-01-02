using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// Integer `/` and `%` may throw in C# (zero divisor, signed minimum / -1). Vector lowering has no
    /// exception path, so a loop may only stay vectorized when the divisor is a proven-safe constant.
    /// Every other integer division shape must run the guarded scalar C++ path.
    /// </summary>
    internal static class SimdIntegerDivisionSafety
    {
        internal static bool IsIntegralSpecialType(SpecialType type)
            => type is SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64;

        internal static bool IsSafeDivisor(SemanticModel model, ExpressionSyntax divisor, SpecialType resultType)
        {
            var source = SourceSyntax.Original(model, divisor);
            if (source == null) return false;
            var constant = model.GetConstantValue(source);
            if (!constant.HasValue || constant.Value == null) return false;
            bool isZero;
            bool isNegativeOne;
            switch (constant.Value)
            {
                case sbyte value: isZero = value == 0; isNegativeOne = value == -1; break;
                case byte value: isZero = value == 0; isNegativeOne = false; break;
                case short value: isZero = value == 0; isNegativeOne = value == -1; break;
                case ushort value: isZero = value == 0; isNegativeOne = false; break;
                case int value: isZero = value == 0; isNegativeOne = value == -1; break;
                case uint value: isZero = value == 0; isNegativeOne = false; break;
                case long value: isZero = value == 0; isNegativeOne = value == -1; break;
                case ulong value: isZero = value == 0; isNegativeOne = false; break;
                case char value: isZero = value == 0; isNegativeOne = false; break;
                default: return false;
            }
            if (isZero) return false;
            if (isNegativeOne && resultType is SpecialType.System_SByte or SpecialType.System_Int16
                or SpecialType.System_Int32 or SpecialType.System_Int64)
                return false;
            return true;
        }

        internal static bool TryFindUnsafeDivision(SyntaxNode node, SemanticModel model, out string? reason)
        {
            reason = null;
            foreach (var binary in node.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
            {
                if (!binary.IsKind(SyntaxKind.DivideExpression) && !binary.IsKind(SyntaxKind.ModuloExpression))
                    continue;
                var source = SourceSyntax.Original(model, binary) as BinaryExpressionSyntax;
                if (source == null) continue;
                var resultType = model.GetTypeInfo(source).Type?.SpecialType ?? SpecialType.None;
                if (!IsIntegralSpecialType(resultType)) continue;
                if (IsSafeDivisor(model, source.Right, resultType)) continue;
                reason = $"integer {source.OperatorToken.Text} divisor is not a proven-safe nonzero constant; guarded scalar execution is required";
                return true;
            }
            foreach (var assignment in node.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            {
                if (!assignment.IsKind(SyntaxKind.DivideAssignmentExpression)
                    && !assignment.IsKind(SyntaxKind.ModuloAssignmentExpression))
                    continue;
                var source = SourceSyntax.Original(model, assignment) as AssignmentExpressionSyntax;
                if (source == null) continue;
                var leftType = model.GetTypeInfo(source.Left).Type?.SpecialType ?? SpecialType.None;
                // C# promotes small integer compound-assignment operands to int before dividing.
                var resultType = leftType is SpecialType.System_SByte or SpecialType.System_Byte
                    or SpecialType.System_Int16 or SpecialType.System_UInt16
                    ? SpecialType.System_Int32 : leftType;
                if (!IsIntegralSpecialType(resultType)) continue;
                if (IsSafeDivisor(model, source.Right, resultType)) continue;
                reason = $"integer {source.OperatorToken.Text} divisor is not a proven-safe nonzero constant; guarded scalar execution is required";
                return true;
            }
            return false;
        }
    }
}
