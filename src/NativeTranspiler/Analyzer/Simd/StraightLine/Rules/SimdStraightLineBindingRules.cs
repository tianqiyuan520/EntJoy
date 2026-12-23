using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineTypeRules;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>从 Roslyn 语义模型解析 StraightLine 的标量类型、局部符号和 pair 字段；不持有 lowering 状态。</summary>
    internal static class SimdStraightLineBindingRules
    {
        internal static ILocalSymbol? DeclaredLocal(SemanticModel? model, VariableDeclaratorSyntax variable)
        {
            if (model == null) return null;
            var source = SourceSyntax.Original(model, variable) as VariableDeclaratorSyntax ?? variable;
            return model.GetDeclaredSymbol(source) as ILocalSymbol;
        }

        internal static ILocalSymbol? BoundLocal(SemanticModel? model, IdentifierNameSyntax identifier)
            => model != null && SymbolHelper.GetBoundSymbol(model, identifier) is ILocalSymbol local
                ? local : null;

        internal static ISymbol? BoundMember(SemanticModel? model, ExpressionSyntax expression)
        {
            if (model == null) return null;
            var info = model.GetSymbolInfo(expression);
            return info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
        }

        internal static bool TryBindPairField(SemanticModel? model, ExpressionSyntax expression, out IFieldSymbol field,
            SimdStraightLineBaseKind? knownPairBase = null)
        {
            field = null!;
            if (expression is not MemberAccessExpressionSyntax access || model == null) return false;
            if (BoundMember(model, access) is IFieldSymbol bound
                && bound.ContainingType != null
                && TryPairBase(bound.ContainingType.Name, out _))
            {
                field = bound;
                return true;
            }
            if (model.GetTypeInfo(access.Expression).Type is not INamedTypeSymbol owner
                || !TryPairBase(owner.Name, out _))
                owner = null;
            if (owner != null)
            {
                field = owner.GetMembers(access.Name.Identifier.ValueText).OfType<IFieldSymbol>()
                    .FirstOrDefault(member => !member.IsStatic);
                return field != null;
            }
            string? metadataName = knownPairBase switch
            {
                SimdStraightLineBaseKind.FloatPair => "EntJoy.Mathematics.float2",
                SimdStraightLineBaseKind.IntPair => "EntJoy.Mathematics.int2",
                SimdStraightLineBaseKind.UIntPair => "EntJoy.Mathematics.uint2",
                _ => null
            };
            if (metadataName == null || model.Compilation.GetTypeByMetadataName(metadataName) is not { } pairType)
                return false;
            field = pairType.GetMembers(access.Name.Identifier.ValueText).OfType<IFieldSymbol>()
                .FirstOrDefault(member => !member.IsStatic);
            return field != null;
        }

        internal static bool IsInt32Type(SemanticModel? model, TypeSyntax type)
            => TryGetScalarBase(model, type, out var scalar) && scalar == SimdStraightLineBaseKind.Int;

        internal static bool TryGetPredefinedScalarBase(SemanticModel? model, PredefinedTypeSyntax type, out SimdStraightLineBaseKind scalar)
            => TryGetScalarBase(model, type, out scalar);

        internal static bool TryGetScalarBase(SemanticModel? model, TypeSyntax type, out SimdStraightLineBaseKind scalar)
        {
            scalar = default;
            if (model?.GetTypeInfo(type).Type is ITypeSymbol bound)
            {
                switch (bound.SpecialType)
                {
                    case SpecialType.System_Int32: scalar = SimdStraightLineBaseKind.Int; return true;
                    case SpecialType.System_UInt32: scalar = SimdStraightLineBaseKind.UInt; return true;
                    case SpecialType.System_Single: scalar = SimdStraightLineBaseKind.Float; return true;
                    case SpecialType.System_Double: scalar = SimdStraightLineBaseKind.Double; return true;
                    default: return false;
                }
            }
            if (type is not PredefinedTypeSyntax predefined) return false;
            if (predefined.Keyword.IsKind(SyntaxKind.IntKeyword)) scalar = SimdStraightLineBaseKind.Int;
            else if (predefined.Keyword.IsKind(SyntaxKind.UIntKeyword)) scalar = SimdStraightLineBaseKind.UInt;
            else if (predefined.Keyword.IsKind(SyntaxKind.FloatKeyword)) scalar = SimdStraightLineBaseKind.Float;
            else if (predefined.Keyword.IsKind(SyntaxKind.DoubleKeyword)) scalar = SimdStraightLineBaseKind.Double;
            else return false;
            return true;
        }
    }
}
