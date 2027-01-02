using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineTypeRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineMathRules;
using static NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineBindingRules;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    internal sealed partial class SimdStraightLine
    {

        private SimdStraightLineExpr? LowerExpression(ExpressionSyntax expression, bool allowMask)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return LowerExpression(parenthesized.Expression, allowMask);
                case CheckedExpressionSyntax uncheckedExpression when uncheckedExpression.IsKind(SyntaxKind.UncheckedExpression):
                    return LowerExpression(uncheckedExpression.Expression, allowMask);
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.TrueLiteralExpression):
                    return new SimdStraightLineLiteral(SimdStraightLineType.Bool, "true");
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.FalseLiteralExpression):
                    return new SimdStraightLineLiteral(SimdStraightLineType.Bool, "false");
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NumericLiteralExpression):
                    object value = literal.Token.Value;
                    string formatted = CppNumericLiteral.FormatToken(value, literal.Token.Text);
                    SimdStraightLineType literalType = value switch
                    {
                        float => SimdStraightLineType.Float,
                        double => SimdStraightLineType.Double,
                        uint => SimdStraightLineType.UInt,
                        int or short or sbyte or byte or ushort => SimdStraightLineType.Int,
                        _ => default
                    };
                    if (literalType.Base == SimdStraightLineBaseKind.Void)
                        return RejectExpression("only 32-bit signed/unsigned and floating literals are supported by StraightLine");
                    return new SimdStraightLineLiteral(literalType, formatted, value);
                case IdentifierNameSyntax identifier:
                    if (_indexSymbol != null
                        && SymbolEqualityComparer.Default.Equals(_model?.GetSymbolInfo(identifier).Symbol, _indexSymbol))
            return new SimdStraightLineName(SimdStraightLineType.Int.ToVector(), _indexName);
                    if (TryGetLocal(identifier, out var localType))
                    {
                        return new SimdStraightLineName(localType, EmittedName(identifier), EmittedIdentity(identifier));
                    }
                    if (_model?.GetSymbolInfo(identifier).Symbol is IFieldSymbol fieldSymbol)
                    {
                        if (fieldSymbol.Type.SpecialType == SpecialType.System_Int32) return new SimdStraightLineName(SimdStraightLineType.Int, fieldSymbol.Name);
                        if (fieldSymbol.Type.SpecialType == SpecialType.System_UInt32) return new SimdStraightLineName(SimdStraightLineType.UInt, fieldSymbol.Name);
                        if (fieldSymbol.Type.SpecialType == SpecialType.System_Single) return new SimdStraightLineName(SimdStraightLineType.Float, fieldSymbol.Name);
                        if (fieldSymbol.Type.SpecialType == SpecialType.System_Double) return new SimdStraightLineName(SimdStraightLineType.Double, fieldSymbol.Name);
                        if (fieldSymbol.Type.SpecialType == SpecialType.System_Boolean) return new SimdStraightLineName(SimdStraightLineType.Bool, fieldSymbol.Name);
                        if (TryPairBase(fieldSymbol.Type.Name, out var fieldPairBase))
                            return new SimdStraightLineName(TypeForBase(fieldPairBase), fieldSymbol.Name);
                    }
                    return RejectExpression($"unknown identifier {identifier.Identifier.Text} in M1 StraightLine");
                case MemberAccessExpressionSyntax staticPairMember when staticPairMember.Expression is IdentifierNameSyntax staticOwner
                    && TryPairBase(staticOwner.Identifier.Text, out var staticPairBase)
                    && BoundMember(_model, staticPairMember) is IFieldSymbol { IsStatic: true } zeroField
                    && zeroField.Name == "zero":
                    return new SimdStraightLineLiteral(TypeForBase(staticPairBase), $"EntJoy::Mathematics::{staticOwner.Identifier.Text}(0)");
                case MemberAccessExpressionSyntax constantMember when constantMember.Expression is PredefinedTypeSyntax predefined
                    && TryGetPredefinedScalarBase(_model, predefined, out var constantBase)
                    && constantBase == SimdStraightLineBaseKind.Int
                    && BoundMember(_model, constantMember) is IFieldSymbol intConstant
                    && intConstant.Name is "MaxValue" or "MinValue":
                    return new SimdStraightLineLiteral(SimdStraightLineType.Int,
                        intConstant.Name == "MaxValue" ? "2147483647" : "(-2147483647 - 1)");
                case MemberAccessExpressionSyntax numericConstantMember when numericConstantMember.Expression is PredefinedTypeSyntax numericPredefined
                    && TryGetPredefinedScalarBase(_model, numericPredefined, out var numericBase)
                    && numericBase is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                    && BoundMember(_model, numericConstantMember) is IFieldSymbol numericConstant
                    && numericConstant.Name is "MaxValue" or "MinValue" or "NaN" or "PositiveInfinity" or "NegativeInfinity":
                    var constantType = numericBase == SimdStraightLineBaseKind.Float ? SimdStraightLineType.Float : SimdStraightLineType.Double;
                    var constantName = constantType.Base == SimdStraightLineBaseKind.Float ? "float" : "double";
                    var numericConstantText = numericConstant.Name switch
                    {
                        "MaxValue" => $"std::numeric_limits<{constantName}>::max()",
                        "MinValue" => $"(-std::numeric_limits<{constantName}>::max())",
                        "NaN" => $"std::numeric_limits<{constantName}>::quiet_NaN()",
                        "PositiveInfinity" => $"std::numeric_limits<{constantName}>::infinity()",
                        _ => $"(-std::numeric_limits<{constantName}>::infinity())"
                    };
                    return new SimdStraightLineLiteral(constantType, numericConstantText);
                case MemberAccessExpressionSyntax structField when structField.Expression is IdentifierNameSyntax structOwner
                    && TryGetStructLocal(structOwner, out var structLocalInfo)
                    && BoundMember(_model, structField) is IFieldSymbol structFieldSymbol:
                    return LowerStructFieldAccess(structLocalInfo, structFieldSymbol);
                case MemberAccessExpressionSyntax pairComponent when pairComponent.Expression is IdentifierNameSyntax pairOwner
                    && BoundMember(_model, pairComponent) is IFieldSymbol componentField
                    && componentField.Name is "x" or "y":
                    var componentName = componentField.Name;
                    if (TryGetLocal(pairOwner, out var ownerLocalType)
                        && TryPairComponentBase(ownerLocalType.Base, out var localComponentBase))
                    {
                        var ownerEmitted = EmittedName(pairOwner);
                        if (ownerLocalType.IsVector)
                            return new SimdStraightLineLaneExtract(TypeForBase(localComponentBase).ToVector(),
                                new SimdStraightLineName(ownerLocalType, ownerEmitted), componentName);
                        return new SimdStraightLineName(TypeForBase(localComponentBase), $"{ownerEmitted}.{componentName}");
                    }
                    if (_model?.GetSymbolInfo(pairOwner).Symbol is IFieldSymbol pairField
                        && TryPairBase(pairField.Type.Name, out var pairFieldBaseKind)
                        && TryPairComponentBase(pairFieldBaseKind, out var pairFieldComponentBase))
                        return new SimdStraightLineBroadcast(TypeForBase(pairFieldComponentBase).ToVector(),
                            new SimdStraightLineName(TypeForBase(pairFieldComponentBase), $"{pairField.Name}.{componentName}"));
                    return RejectExpression($"unsupported pair component access {pairComponent}");
                case MemberAccessExpressionSyntax nestedPairComponent
                    when nestedPairComponent.Expression is not (IdentifierNameSyntax or PredefinedTypeSyntax or ThisExpressionSyntax):
                    var nestedPairValue = LowerExpression(nestedPairComponent.Expression, false);
                    if (nestedPairValue == null) return null;
                    if (!TryPairComponentBase(nestedPairValue.Type.Base, out var nestedComponentBase))
                        return RejectExpression($"member .{nestedPairComponent.Name.Identifier.Text} requires a pair owner");
                    if (!TryBindPairField(_model, nestedPairComponent, out var nestedComponentField, nestedPairValue.Type.Base))
                        return RejectExpression($"member .{nestedPairComponent.Name.Identifier.Text} is not a pair field");
                    var nestedComponentType = nestedPairValue.Type.IsVector
                        ? TypeForBase(nestedComponentBase).ToVector() : TypeForBase(nestedComponentBase);
                    return new SimdStraightLineLaneExtract(nestedComponentType, nestedPairValue,
                        nestedComponentField.Name);
                case MemberAccessExpressionSyntax member when member.Expression is ThisExpressionSyntax:
                    if (_model?.GetSymbolInfo(member).Symbol is not Microsoft.CodeAnalysis.IFieldSymbol field)
                        return RejectExpression("this.member is not a resolvable field");
                    if (field.Type.SpecialType == SpecialType.System_Boolean)
                        return new SimdStraightLineName(SimdStraightLineType.Bool, field.Name);
                    if (field.Type.SpecialType == SpecialType.System_Int32)
                        return new SimdStraightLineName(SimdStraightLineType.Int, field.Name);
                    if (field.Type.SpecialType == SpecialType.System_Single)
                        return new SimdStraightLineName(SimdStraightLineType.Float, field.Name);
                    return RejectExpression("unsupported this field type for StraightLine");
                case ElementAccessExpressionSyntax pointerAccess when pointerAccess.Expression is IdentifierNameSyntax pointerName
                    && TryGetPointerAlias(pointerName, out var pointerAlias)
                    && pointerAccess.ArgumentList.Arguments.Count == 1:
                    var pointerIndex = LowerExpression(pointerAccess.ArgumentList.Arguments[0].Expression, false);
                    if (pointerIndex == null) return null;
                    if (!pointerIndex.Type.IsVector || pointerIndex.Type.Base != SimdStraightLineBaseKind.Int)
                        return RejectExpression("pointer gather index must be a vector<int> expression");
                    return new SimdStraightLineGather(pointerAlias.ElementType.ToVector(), pointerAlias.Collection,
                        pointerIndex, pointerAlias.ElementType, CurrentValidLanes());
                case ElementAccessExpressionSyntax element when element.Expression is IdentifierNameSyntax collection
                    && element.ArgumentList.Arguments.Count == 1:
                    var elementIndex = LowerExpression(element.ArgumentList.Arguments[0].Expression, false);
                    if (elementIndex == null) return null;
                    var pairElementType = _model?.GetTypeInfo(element).Type as INamedTypeSymbol;
                    if (pairElementType != null && TryPairBase(pairElementType.Name, out var pairElementBase))
                    {
                        var pairCollection = ResolveCollection(collection);
                        if (elementIndex.Type.IsScalar && elementIndex.Type.Base == SimdStraightLineBaseKind.Int)
                            return new SimdStraightLineScalarLoad(TypeForBase(pairElementBase), pairCollection, elementIndex);
                        if (!elementIndex.Type.IsVector || elementIndex.Type.Base != SimdStraightLineBaseKind.Int)
                            return RejectExpression("pair gather index must be a vector or scalar int expression");
                        return new SimdStraightLineGather(TypeForBase(pairElementBase).ToVector(), pairCollection, elementIndex,
                            TypeForBase(pairElementBase), CurrentValidLanes());
                    }
                    if (elementIndex.Type.IsScalar && elementIndex.Type.Base == SimdStraightLineBaseKind.Int)
                    {
                        var scalarElementType = _model?.GetTypeInfo(element).Type;
                        if (scalarElementType == null) return RejectExpression("scalar array load requires a semantic model");
                        var scalarLoadType = scalarElementType.SpecialType switch
                        {
                            SpecialType.System_Int32 => SimdStraightLineType.Int,
                            SpecialType.System_Single => SimdStraightLineType.Float,
                            SpecialType.System_Double => SimdStraightLineType.Double,
                            _ => default
                        };
                        if (scalarLoadType == default)
                            return RejectExpression("unsupported scalar array load element type");
                        return new SimdStraightLineScalarLoad(scalarLoadType, ResolveCollection(collection), elementIndex);
                    }
                    if (!elementIndex.Type.IsVector || elementIndex.Type.Base != SimdStraightLineBaseKind.Int)
                        return RejectExpression("gather index must be a vector int expression");
                    if (_model?.GetTypeInfo(element).Type is not { } elementType)
                        return RejectExpression("gather requires a semantic model");
                    SimdStraightLineBaseKind elementBase;
                    if (elementType.SpecialType == SpecialType.System_Single) elementBase = SimdStraightLineBaseKind.Float;
                    else if (elementType.SpecialType == SpecialType.System_Double) elementBase = SimdStraightLineBaseKind.Double;
                    else if (elementType.SpecialType == SpecialType.System_Int32) elementBase = SimdStraightLineBaseKind.Int;
                    else return RejectExpression("unsupported array element type for StraightLine gather");
                    var gatherScalar = elementBase == SimdStraightLineBaseKind.Float ? SimdStraightLineType.Float
                        : elementBase == SimdStraightLineBaseKind.Double ? SimdStraightLineType.Double : SimdStraightLineType.Int;
                    return new SimdStraightLineGather(gatherScalar.ToVector(), ResolveCollection(collection), elementIndex, gatherScalar,
                        CurrentValidLanes());
                case ObjectCreationExpressionSyntax pairCreation
                    when TryPairBase(pairCreation.Type.ToString(), out var createdPairBase)
                    && pairCreation.ArgumentList is { Arguments.Count: 2 } creationArgs
                    && creationArgs.Arguments.All(a => a.Expression is LiteralExpressionSyntax):
                    var createdTypeName = pairCreation.Type.ToString();
                    return new SimdStraightLineLiteral(TypeForBase(createdPairBase),
                        $"EntJoy::Mathematics::{createdTypeName}({creationArgs.Arguments[0].Expression}, {creationArgs.Arguments[1].Expression})");
                case ObjectCreationExpressionSyntax pairVectorCreation
                    when TryPairBase(pairVectorCreation.Type.ToString(), out var constructedPairBase)
                    && pairVectorCreation.ArgumentList is { Arguments.Count: 2 } vectorArgs:
                    var constructX = LowerExpression(vectorArgs.Arguments[0].Expression, false);
                    if (constructX == null) return null;
                    var constructY = LowerExpression(vectorArgs.Arguments[1].Expression, false);
                    if (constructY == null) return null;
                    if (!TryPairComponentBase(constructedPairBase, out var constructedComponentBase)
                        || !constructX.Type.IsVector || !constructY.Type.IsVector
                        || constructX.Type.Base != constructedComponentBase || constructY.Type.Base != constructedComponentBase)
                        return RejectExpression("pair constructor operands must match the pair component vector type");
                    return new SimdStraightLinePairConstruct(TypeForBase(constructedPairBase).ToVector(), constructX, constructY);
                case CastExpressionSyntax numericCast when TryGetScalarBase(_model, numericCast.Type, out var numericTargetBase)
                    && numericTargetBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                        or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double:
                    var numericOperand = LowerExpression(numericCast.Expression, false);
                    if (numericOperand == null) return null;
                    if (!numericOperand.Type.IsVector || numericOperand.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                        return RejectExpression("numeric casts currently require a vector int/uint/float/double operand");
                    if (numericOperand.Type.Base == numericTargetBase) return numericOperand;
                    if (!IsSupportedNumericConversion(numericTargetBase, numericOperand.Type.Base))
                        return RejectExpression($"numeric conversion {numericOperand.Type.Base} to {numericTargetBase} is not supported by StraightLine");
                    return new SimdStraightLineConvert(TypeForBase(numericTargetBase).ToVector(), numericOperand);
                case CastExpressionSyntax pairCast
                    when TryPairBase(pairCast.Type.ToString(), out var castPairBase):
                    var castOperand = LowerExpression(pairCast.Expression, false);
                    if (castOperand == null) return null;
                    if (castOperand.Type.Base is not (SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair))
                        return RejectExpression("unsupported numeric conversion to pair type");
                    var castTarget = new SimdStraightLineType(castPairBase, castOperand.Type.IsVector ? SimdStraightLineLane.Vector : SimdStraightLineLane.Scalar);
                    return new SimdStraightLineConvert(castTarget, castOperand);
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.PostIncrementExpression)
                    || postfix.IsKind(SyntaxKind.PostDecrementExpression):
                    return LowerLocalIncrement(postfix.Operand, postfix.IsKind(SyntaxKind.PostIncrementExpression), false);
                case PrefixUnaryExpressionSyntax prefixIncrement when prefixIncrement.IsKind(SyntaxKind.PreIncrementExpression)
                    || prefixIncrement.IsKind(SyntaxKind.PreDecrementExpression):
                    return LowerLocalIncrement(prefixIncrement.Operand, prefixIncrement.IsKind(SyntaxKind.PreIncrementExpression), true);
                case PrefixUnaryExpressionSyntax prefix:
                    if (prefix.IsKind(SyntaxKind.UnaryMinusExpression) && _model != null)
                    {
                        var foldedOperand = _model.GetConstantValue(prefix.Operand);
                        bool uintOperand = _model.GetTypeInfo(prefix.Operand).Type?.SpecialType == SpecialType.System_UInt32
                            || foldedOperand.HasValue && foldedOperand.Value is uint;
                        if (uintOperand)
                        {
                            // C# folds -2147483648 to int.MinValue; any other -uint promotes to long.
                            // Never emit unary minus directly on an unsigned C++ operand.
                            var folded = _model.GetConstantValue(prefix);
                            if (folded.HasValue && folded.Value is int intValue)
                                return new SimdStraightLineLiteral(SimdStraightLineType.Int,
                                    CppNumericLiteral.FormatConstant(intValue), intValue);
                            return RejectExpression("unary minus on uint produces a 64-bit value; requires scalar fallback");
                        }
                    }
                    var prefixOperand = LowerExpression(prefix.Operand, false);
                    if (prefixOperand == null) return null;
                    if (prefix.Kind() == SyntaxKind.LogicalNotExpression)
                        return prefixOperand.Type.IsMask
                            ? new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", prefixOperand)
                            : RejectExpression("unary ! is supported only on masks");
                    if (prefix.Kind() is SyntaxKind.UnaryMinusExpression or SyntaxKind.BitwiseNotExpression)
                        return new SimdStraightLineUnary(prefixOperand.Type, prefix.Kind().ToString(), prefixOperand);
                    return RejectExpression("unsupported prefix unary operator");
                case ConditionalExpressionSyntax conditional:
                    var conditionalMask = LowerExpression(conditional.Condition, false);
                    if (conditionalMask == null) return null;
                    var savedConditionalGuard = _laneGuard;
                    if (conditionalMask.Type.IsMask)
                        _laneGuard = savedConditionalGuard == null ? conditionalMask
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedConditionalGuard, conditionalMask);
                    var whenTrue = LowerExpression(conditional.WhenTrue, false);
                    _laneGuard = savedConditionalGuard;
                    if (whenTrue == null) return null;
                    if (conditionalMask.Type.IsMask)
                    {
                        var notConditionalMask = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression", conditionalMask);
                        _laneGuard = savedConditionalGuard == null ? notConditionalMask
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedConditionalGuard, notConditionalMask);
                    }
                    var whenFalse = LowerExpression(conditional.WhenFalse, false);
                    _laneGuard = savedConditionalGuard;
                    if (whenFalse == null) return null;
                    if (whenTrue.Type.IsVector && whenFalse.Type.IsScalar
                        && whenTrue.Type.Base == whenFalse.Type.Base
                        && whenFalse.Type.Base is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)
                        whenFalse = new SimdStraightLineBroadcast(whenTrue.Type, whenFalse);
                    else if (whenFalse.Type.IsVector && whenTrue.Type.IsScalar
                        && whenTrue.Type.Base == whenFalse.Type.Base
                        && whenTrue.Type.Base is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)
                        whenTrue = new SimdStraightLineBroadcast(whenFalse.Type, whenTrue);
                    if (whenTrue.Type != whenFalse.Type) return RejectExpression("conditional branches must have the same type");
                    if (conditionalMask.Type.IsMask && whenTrue.Type.IsScalar)
                    {
                        if (whenTrue.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float))
                            return RejectExpression("conditional scalar branches must be int or float");
                        var broadcastType = whenTrue.Type.ToVector();
                        return new SimdStraightLineSelect(broadcastType, conditionalMask,
                            new SimdStraightLineBroadcast(broadcastType, whenTrue), new SimdStraightLineBroadcast(broadcastType, whenFalse));
                    }
                    if (!conditionalMask.Type.IsMask
                        && !(conditionalMask.Type.IsScalar && conditionalMask.Type.Base == SimdStraightLineBaseKind.Bool))
                        return RejectExpression("conditional condition must be a mask or bool");
                    return new SimdStraightLineSelect(whenTrue.Type, conditionalMask, whenTrue, whenFalse);
                case InvocationExpressionSyntax predicateInvocation when predicateInvocation.ArgumentList.Arguments.Count == 1
                    && TryGetPredicateMathCall(_model, predicateInvocation, out var predicateBase, out var predicateName):
                    var predicateArgument = LowerExpression(predicateInvocation.ArgumentList.Arguments[0].Expression, false);
                    if (predicateArgument == null) return null;
                    if (!predicateArgument.Type.IsVector || predicateArgument.Type.Base != predicateBase)
                        return RejectExpression("float/double.IsNaN/IsInfinity requires a matching vector argument");
                    return new SimdStraightLineFunctionCall(SimdStraightLineType.Mask, $"EntJoy::Mathematics::{predicateName}",
                        new[] { predicateArgument });
                case InvocationExpressionSyntax invocation when invocation.Expression is MemberAccessExpressionSyntax minMaxMember
                    && invocation.ArgumentList.Arguments.Count == 2
                    && TryGetMinMaxMathName(_model, invocation, out var minMaxName):
                    var minMaxLeft = LowerExpression(invocation.ArgumentList.Arguments[0].Expression, false);
                    if (minMaxLeft == null) return null;
                    var minMaxRight = LowerExpression(invocation.ArgumentList.Arguments[1].Expression, false);
                    if (minMaxRight == null) return null;
                    if (minMaxLeft.Type.Base != minMaxRight.Type.Base
                        && minMaxLeft.Type.Base is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                        && minMaxRight.Type.Base is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                        && (minMaxLeft.Type.Base == SimdStraightLineBaseKind.Double || minMaxRight.Type.Base == SimdStraightLineBaseKind.Double
                            || minMaxLeft.Type.Base == SimdStraightLineBaseKind.Float || minMaxRight.Type.Base == SimdStraightLineBaseKind.Float))
                    {
                        var minMaxTarget = minMaxLeft.Type.Base == SimdStraightLineBaseKind.Double || minMaxRight.Type.Base == SimdStraightLineBaseKind.Double
                            ? SimdStraightLineBaseKind.Double : SimdStraightLineBaseKind.Float;
                        if (CanPromoteNumeric(minMaxLeft.Type.Base, minMaxTarget) && CanPromoteNumeric(minMaxRight.Type.Base, minMaxTarget))
                        {
                            minMaxLeft = ConvertNumericOperand(minMaxLeft, minMaxTarget);
                            minMaxRight = ConvertNumericOperand(minMaxRight, minMaxTarget);
                        }
                    }
                    if (minMaxLeft.Type.Base != minMaxRight.Type.Base
                        || minMaxLeft.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                            or SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair)
                        || (!minMaxLeft.Type.IsVector && !minMaxRight.Type.IsVector))
                        return RejectExpression("MathF.Min/Max requires vector int/float operands of a matching base");
                    var minMaxVector = minMaxLeft.Type.IsVector ? minMaxLeft.Type : minMaxRight.Type;
                    if (minMaxVector.Base == SimdStraightLineBaseKind.Double)
                        return RejectExpression("double Math.Min/Max requires scalar fallback");
                    if (!minMaxLeft.Type.IsVector) minMaxLeft = new SimdStraightLineBroadcast(minMaxVector, minMaxLeft);
                    if (!minMaxRight.Type.IsVector) minMaxRight = new SimdStraightLineBroadcast(minMaxVector, minMaxRight);
                    if (minMaxVector.Base is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair)
                        return new SimdStraightLineFunctionCall(minMaxVector,
                            minMaxName is "Max" or "max" ? "EntJoy::Mathematics::max" : "EntJoy::Mathematics::min",
                            new[] { minMaxLeft, minMaxRight });
                    return new SimdStraightLineMathMinMax(minMaxVector,
                        minMaxName is "Max" or "max" ? "simd_max" : "simd_min", minMaxLeft, minMaxRight);
                case InvocationExpressionSyntax invocation when invocation.Expression is MemberAccessExpressionSyntax mathMember
                    && TryClassifyMathCall(_model, invocation, out var mathSurface):
                    IReadOnlyList<ArgumentSyntax> mathArguments =
                        OrderedInvocationArguments(_model, invocation) ?? invocation.ArgumentList.Arguments.ToArray();
                    var mathMethod = _model?.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                    var mathMemberName = mathMethod?.Name ?? mathMember.Name.Identifier.Text;
                    bool isEntJoyMath = mathSurface == SimdMathSurface.EntJoy;
                    var mathReturnBase = mathMethod?.ReturnType.SpecialType switch
                    {
                        SpecialType.System_Single => SimdStraightLineBaseKind.Float,
                        SpecialType.System_Double => SimdStraightLineBaseKind.Double,
                        SpecialType.System_Int32 => SimdStraightLineBaseKind.Int,
                        SpecialType.System_UInt32 => SimdStraightLineBaseKind.UInt,
                        _ => (SimdStraightLineBaseKind?)null
                    };
                    if (isEntJoyMath && mathMemberName == "floor" && mathArguments.Count == 1)
                    {
                        var floorArgument = LowerExpression(mathArguments[0].Expression, false);
                        if (floorArgument == null) return null;
                        if (!floorArgument.Type.IsVector || floorArgument.Type.Base != SimdStraightLineBaseKind.FloatPair)
                            return RejectExpression("math.floor vector form requires a float2 vector argument");
                        return new SimdStraightLineFunctionCall(floorArgument.Type, "EntJoy::Mathematics::floor", new[] { floorArgument });
                    }
                    if (isEntJoyMath && mathMemberName == "clamp" && mathArguments.Count == 3)
                    {
                        var clampArgs = new SimdStraightLineExpr[3];
                        for (var clampIndex = 0; clampIndex < 3; clampIndex++)
                        {
                            var loweredClamp = LowerExpression(mathArguments[clampIndex].Expression, false);
                            if (loweredClamp == null) return null;
                            clampArgs[clampIndex] = loweredClamp;
                        }
                        var clampTarget = clampArgs[0].Type;
                        if (!clampTarget.IsVector
                            || clampTarget.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.UIntPair))
                            return RejectExpression("math.clamp vector form requires a vector int/pair first argument");
                        for (var clampIndex = 1; clampIndex < 3; clampIndex++)
                        {
                            if (clampArgs[clampIndex].Type.IsScalar && clampArgs[clampIndex].Type.Base == clampTarget.Base)
                                clampArgs[clampIndex] = new SimdStraightLineBroadcast(clampTarget, clampArgs[clampIndex]);
                            else if (clampArgs[clampIndex].Type != clampTarget)
                                return RejectExpression("math.clamp arguments must share the first argument type");
                        }
                        return new SimdStraightLineFunctionCall(clampTarget, "EntJoy::Mathematics::clamp", clampArgs);
                    }
                    if (isEntJoyMath && mathMemberName == "normalize" && mathArguments.Count == 1)
                    {
                        var normalized = LowerExpression(mathArguments[0].Expression, false);
                        if (normalized == null) return null;
                        if (!normalized.Type.IsVector || normalized.Type.Base != SimdStraightLineBaseKind.FloatPair)
                            return RejectExpression("math.normalize requires a vector float2 argument");
                        return new SimdStraightLineFunctionCall(normalized.Type, "EntJoy::Mathematics::normalize", new[] { normalized });
                    }
                    if (isEntJoyMath && mathMemberName == "length" && mathArguments.Count == 1)
                    {
                        var measured = LowerExpression(mathArguments[0].Expression, false);
                        if (measured == null) return null;
                        if (!measured.Type.IsVector || measured.Type.Base != SimdStraightLineBaseKind.FloatPair)
                            return RejectExpression("math.length requires a vector float2 argument");
                        return new SimdStraightLineFunctionCall(SimdStraightLineType.Float.ToVector(), "EntJoy::Mathematics::length", new[] { measured });
                    }
                    if (isEntJoyMath && mathMemberName == "dot" && mathArguments.Count == 2)
                    {
                        var dotLeft = LowerExpression(mathArguments[0].Expression, false);
                        if (dotLeft == null) return null;
                        var dotRight = LowerExpression(mathArguments[1].Expression, false);
                        if (dotRight == null) return null;
                        if (dotLeft.Type.Base != SimdStraightLineBaseKind.FloatPair || dotRight.Type.Base != SimdStraightLineBaseKind.FloatPair
                            || (!dotLeft.Type.IsVector && !dotRight.Type.IsVector))
                            return RejectExpression("math.dot vector form requires float2 operands with at least one vector");
                        var dotTarget = SimdStraightLineType.FloatPair.ToVector();
                        if (!dotLeft.Type.IsVector) dotLeft = new SimdStraightLineBroadcast(dotTarget, dotLeft);
                        if (!dotRight.Type.IsVector) dotRight = new SimdStraightLineBroadcast(dotTarget, dotRight);
                        return new SimdStraightLineFunctionCall(SimdStraightLineType.Float.ToVector(), "EntJoy::Mathematics::dot", new[] { dotLeft, dotRight });
                    }
                    if (isEntJoyMath && mathMemberName == "abs" && mathArguments.Count == 1)
                    {
                        var absolutePair = LowerExpression(mathArguments[0].Expression, false);
                        if (absolutePair == null) return null;
                        if (!absolutePair.Type.IsVector
                            || absolutePair.Type.Base is not (SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair))
                            return RejectExpression("math.abs vector form requires a float2/int2 vector argument");
                        return new SimdStraightLineFunctionCall(absolutePair.Type, "EntJoy::Mathematics::abs", new[] { absolutePair });
                    }
                    if (isEntJoyMath && mathMemberName == "distancesq" && mathArguments.Count == 2)
                    {
                        var firstDistance = LowerExpression(mathArguments[0].Expression, false);
                        if (firstDistance == null) return null;
                        var secondDistance = LowerExpression(mathArguments[1].Expression, false);
                        if (secondDistance == null) return null;
                        if (firstDistance.Type.Base == SimdStraightLineBaseKind.FloatPair
                            && secondDistance.Type.Base == SimdStraightLineBaseKind.FloatPair
                            && (firstDistance.Type.IsVector || secondDistance.Type.IsVector))
                        {
                            var distanceTarget = SimdStraightLineType.FloatPair.ToVector();
                            if (!firstDistance.Type.IsVector) firstDistance = new SimdStraightLineBroadcast(distanceTarget, firstDistance);
                            if (!secondDistance.Type.IsVector) secondDistance = new SimdStraightLineBroadcast(distanceTarget, secondDistance);
                            return new SimdStraightLineFunctionCall(SimdStraightLineType.Float.ToVector(), "EntJoy::Mathematics::distancesq",
                                new[] { firstDistance, secondDistance });
                        }
                        if (firstDistance.Type.Base != SimdStraightLineBaseKind.Float
                            && secondDistance.Type.Base == SimdStraightLineBaseKind.Float
                            && CanPromoteNumeric(firstDistance.Type.Base, SimdStraightLineBaseKind.Float))
                            firstDistance = ConvertNumericOperand(firstDistance, SimdStraightLineBaseKind.Float);
                        else if (secondDistance.Type.Base != SimdStraightLineBaseKind.Float
                            && firstDistance.Type.Base == SimdStraightLineBaseKind.Float
                            && CanPromoteNumeric(secondDistance.Type.Base, SimdStraightLineBaseKind.Float))
                            secondDistance = ConvertNumericOperand(secondDistance, SimdStraightLineBaseKind.Float);
                        if (firstDistance.Type.Base == SimdStraightLineBaseKind.Float
                            && secondDistance.Type.Base == SimdStraightLineBaseKind.Float
                            && (firstDistance.Type.IsVector || secondDistance.Type.IsVector))
                        {
                            var scalarDistanceTarget = SimdStraightLineType.Float.ToVector();
                            if (!firstDistance.Type.IsVector) firstDistance = new SimdStraightLineBroadcast(scalarDistanceTarget, firstDistance);
                            if (!secondDistance.Type.IsVector) secondDistance = new SimdStraightLineBroadcast(scalarDistanceTarget, secondDistance);
                            return new SimdStraightLineFunctionCall(SimdStraightLineType.Float.ToVector(), "EntJoy::Mathematics::distancesq",
                                new[] { firstDistance, secondDistance });
                        }
                        return RejectExpression("math.distancesq vector form requires float2/float operands with matching base");
                    }
                    if (mathSurface == SimdMathSurface.System && mathMemberName == "Clamp" && mathArguments.Count == 3)
                    {
                        var clampValue = LowerExpression(mathArguments[0].Expression, false);
                        if (clampValue == null) return null;
                        if (!clampValue.Type.IsVector
                            || clampValue.Type.Base is not (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                            return RejectExpression("Math.Clamp vector form requires a vector float/double value");
                        var clampBounds = new SimdStraightLineExpr[3];
                        clampBounds[0] = clampValue;
                        for (var clampBoundIndex = 1; clampBoundIndex < 3; clampBoundIndex++)
                        {
                            var bound = LowerExpression(mathArguments[clampBoundIndex].Expression, false);
                            if (bound == null) return null;
                            if (bound.Type.IsScalar && bound.Type.Base == clampValue.Type.Base)
                                bound = new SimdStraightLineBroadcast(clampValue.Type, bound);
                            else if (bound.Type != clampValue.Type)
                                return RejectExpression("Math.Clamp bounds must match the value vector type");
                            clampBounds[clampBoundIndex] = bound;
                        }
                        var clampElement = clampValue.Type.Base == SimdStraightLineBaseKind.Double ? "double" : "float";
                        return new SimdStraightLineFunctionCall(clampValue.Type,
                            $"EntJoy::Mathematics::clampOrdered<{clampElement}>", clampBounds);
                    }
                    var tierName = _mathPrecision switch
                    {
                        NativeTranspiler.SimdMathPrecision.High => "High",
                        NativeTranspiler.SimdMathPrecision.IEEE => "IEEE",
                        _ => "Fastest"
                    };
                    if (mathMemberName == "Round" && mathArguments.Count is 2 or 3)
                    {
                        var roundValue = LowerExpression(mathArguments[0].Expression, false);
                        if (roundValue == null) return null;
                        if (!roundValue.Type.IsVector || roundValue.Type.Base != SimdStraightLineBaseKind.Float)
                            return RejectExpression("MathF.Round digits/mode overload requires a vector float value");
                        if (_model?.GetSymbolInfo(invocation).Symbol is not IMethodSymbol roundMethod)
                            return RejectExpression("Round overload requires a semantic model");
                        bool roundHasDigits = mathArguments.Count == 3
                            || (roundMethod.Parameters.Length >= 2
                                && roundMethod.Parameters[1].Type.SpecialType == SpecialType.System_Int32);
                        if (roundHasDigits)
                        {
                            var roundDigits = LowerExpression(mathArguments[1].Expression, false);
                            if (roundDigits == null) return null;
                            if (!roundDigits.Type.IsScalar || roundDigits.Type.Base != SimdStraightLineBaseKind.Int)
                                return RejectExpression("MathF.Round digits must be a scalar int");
                            if (mathArguments.Count == 2)
                                return new SimdStraightLineFunctionCall(roundValue.Type, "EntJoy::Mathematics::roundDigits",
                                    new[] { roundValue, roundDigits });
                            var roundDigitsMode = _model.GetConstantValue(mathArguments[2].Expression);
                            if (!roundDigitsMode.HasValue || roundDigitsMode.Value == null)
                                return RejectExpression("Round mode must be a constant MidpointRounding value");
                            int digitsModeNumber;
                            try
                            {
                                digitsModeNumber = System.Convert.ToInt32(roundDigitsMode.Value,
                                    System.Globalization.CultureInfo.InvariantCulture);
                            }
                            catch (System.Exception)
                            {
                                return RejectExpression("Round mode must be an integral enum constant");
                            }
                            return new SimdStraightLineFunctionCall(roundValue.Type, "EntJoy::Mathematics::roundDigitsMode",
                                new[]
                                {
                                    roundValue, roundDigits,
                                    new SimdStraightLineLiteral(SimdStraightLineType.Int,
                                        digitsModeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture))
                                });
                        }
                        var roundModeIndex = mathArguments.Count == 2 ? 1 : 2;
                        var roundModeConstant = _model.GetConstantValue(mathArguments[roundModeIndex].Expression);
                        if (!roundModeConstant.HasValue || roundModeConstant.Value == null)
                            return RejectExpression("Round mode must be a constant MidpointRounding value");
                        int roundModeNumber;
                        try
                        {
                            roundModeNumber = System.Convert.ToInt32(roundModeConstant.Value,
                                System.Globalization.CultureInfo.InvariantCulture);
                        }
                        catch (System.Exception)
                        {
                            return RejectExpression("Round mode must be an integral enum constant");
                        }
                        var roundModeLiteral = new SimdStraightLineLiteral(SimdStraightLineType.Int,
                            roundModeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        if (mathArguments.Count == 2)
                            return new SimdStraightLineFunctionCall(roundValue.Type, "EntJoy::Mathematics::roundMode",
                                new[] { roundValue, roundModeLiteral });
                        return RejectExpression("Round mode overload requires two arguments");
                    }
                    if (mathArguments.Count == 2)
                    {
                        if (mathMemberName == "Log")
                        {
                            var logValue = LowerExpression(mathArguments[0].Expression, false);
                            if (logValue == null) return null;
                            var logBase = LowerExpression(mathArguments[1].Expression, false);
                            if (logBase == null) return null;
                            var floatLogTarget = SimdStraightLineType.Float.ToVector();
                            var doubleLogTarget = SimdStraightLineType.Double.ToVector();
                            var doubleLog = mathReturnBase == SimdStraightLineBaseKind.Double
                                || (mathReturnBase == null && (logValue.Type.Base == SimdStraightLineBaseKind.Double
                                    || logBase.Type.Base == SimdStraightLineBaseKind.Double));
                            var logTarget = doubleLog ? doubleLogTarget : floatLogTarget;
                            foreach (var operand in new[] { logValue, logBase })
                            {
                                if (!(operand.Type == logTarget || (operand.Type.IsScalar && operand.Type.Base == logTarget.Base)))
                                {
                                    if (operand.Type.IsMask || !CanPromoteNumeric(operand.Type.Base, logTarget.Base))
                                        return RejectExpression("two-argument Log requires matching vector float/double or scalar operands");
                                    var promoted = ConvertNumericOperand(operand, logTarget.Base);
                                    if (operand == logValue) logValue = promoted;
                                    else logBase = promoted;
                                }
                            }
                            if (!(logValue.Type == logTarget || (logValue.Type.IsScalar && logValue.Type.Base == logTarget.Base))
                                || !(logBase.Type == logTarget || (logBase.Type.IsScalar && logBase.Type.Base == logTarget.Base)))
                                    return RejectExpression("two-argument Log requires matching vector float/double or scalar operands");
                            if (logValue.Type.IsScalar) logValue = new SimdStraightLineBroadcast(logTarget, logValue);
                            if (logBase.Type.IsScalar) logBase = new SimdStraightLineBroadcast(logTarget, logBase);
                            if (doubleLog)
                                return new SimdStraightLineFunctionCall(doubleLogTarget,
                                    "EntJoy::Mathematics::logBase", new[] { logValue, logBase });
                            return new SimdStraightLineFunctionCall(floatLogTarget,
                                "EntJoy::Mathematics::logBase", new[] { logValue, logBase });
                        }
                        var binaryMathFunction = mathMemberName switch
                        {
                            "Pow" => "pow",
                            "Atan2" => "atan2",
                            _ => null
                        };
                        if (binaryMathFunction == null)
                            return RejectExpression($"binary math function {mathMemberName} is not supported by StraightLine");
                        var firstMathArgument = LowerExpression(mathArguments[0].Expression, false);
                        if (firstMathArgument == null) return null;
                        var secondMathArgument = LowerExpression(mathArguments[1].Expression, false);
                        if (secondMathArgument == null) return null;
                        var floatVector = SimdStraightLineType.Float.ToVector();
                        var doubleVector = SimdStraightLineType.Double.ToVector();
                        var doubleMath = mathReturnBase == SimdStraightLineBaseKind.Double
                            || (mathReturnBase == null && (firstMathArgument.Type.Base == SimdStraightLineBaseKind.Double
                                || secondMathArgument.Type.Base == SimdStraightLineBaseKind.Double));
                        var binaryTarget = doubleMath ? doubleVector : floatVector;
                        if (firstMathArgument.Type.Base != binaryTarget.Base)
                        {
                            if (firstMathArgument.Type.IsMask || !CanPromoteNumeric(firstMathArgument.Type.Base, binaryTarget.Base))
                                return RejectExpression("binary math requires matching float/double vector or scalar operands");
                            firstMathArgument = ConvertNumericOperand(firstMathArgument, binaryTarget.Base);
                        }
                        if (secondMathArgument.Type.Base != binaryTarget.Base)
                        {
                            if (secondMathArgument.Type.IsMask || !CanPromoteNumeric(secondMathArgument.Type.Base, binaryTarget.Base))
                                return RejectExpression("binary math requires matching float/double vector or scalar operands");
                            secondMathArgument = ConvertNumericOperand(secondMathArgument, binaryTarget.Base);
                        }
                        if (firstMathArgument.Type.IsScalar) firstMathArgument = new SimdStraightLineBroadcast(binaryTarget, firstMathArgument);
                        if (secondMathArgument.Type.IsScalar) secondMathArgument = new SimdStraightLineBroadcast(binaryTarget, secondMathArgument);
                        return new SimdStraightLineTieredMathCall(binaryTarget, tierName, binaryMathFunction,
                            new[] { firstMathArgument, secondMathArgument });
                    }
                    if (mathArguments.Count != 1)
                        return RejectExpression($"math function {mathMemberName} with {mathArguments.Count} arguments is not supported by StraightLine");
                    var mathArgument = LowerExpression(mathArguments[0].Expression, false);
                    if (mathArgument == null) return null;
                    if (mathSurface == SimdMathSurface.System && mathMemberName == "Sign"
                        && mathArgument.Type.IsVector
                        && mathArgument.Type.Base is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)
                        return new SimdStraightLineFunctionCall(SimdStraightLineType.Int.ToVector(),
                            "EntJoy::Mathematics::sign", new[] { mathArgument });
                    if (mathReturnBase is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                        && mathArgument.Type.Base != mathReturnBase)
                    {
                        if (mathArgument.Type.IsMask || !CanPromoteNumeric(mathArgument.Type.Base, mathReturnBase.Value))
                            return RejectExpression("math argument conversion is not supported by StraightLine");
                        mathArgument = ConvertNumericOperand(mathArgument, mathReturnBase.Value);
                    }
                    if (mathMemberName == "Abs" && mathArgument.Type.IsVector
                        && mathArgument.Type.Base == SimdStraightLineBaseKind.Double)
                        return new SimdStraightLineFunctionCall(mathArgument.Type, "EntJoy::Mathematics::abs",
                            new[] { mathArgument });
                    if (mathArgument.Type.Base == SimdStraightLineBaseKind.Double)
                    {
                        var doubleCallee = mathMemberName switch
                        {
                            "Sin" => "n_sin_pd",
                            "Cos" => "n_cos_pd",
                            "Tan" => "n_tan_pd",
                            "Log" => "n_log_pd",
                            "Log10" => "n_log10_pd",
                            "Exp" => "n_exp_pd",
                            "Sqrt" => "n_sqrt_pd",
                            _ => null
                        };
                        if (doubleCallee == null)
                            return RejectExpression($"double vector math function {mathMemberName} is not supported by StraightLine");
                        return new SimdStraightLineMathCall(mathArgument.Type, doubleCallee, mathArgument);
                    }
                    if (mathMemberName is "Round" or "Truncate")
                    {
                        if (!mathArgument.Type.IsVector || mathArgument.Type.Base != SimdStraightLineBaseKind.Float)
                            return RejectExpression("MathF.Round/Truncate requires a vector float argument");
                        var roundingCallee = mathMemberName == "Round" ? "n_round_ps" : "n_trunc_ps";
                        return new SimdStraightLineMathCall(mathArgument.Type, roundingCallee, mathArgument);
                    }
                    if (mathMemberName == "Sqrt")
                    {
                        if (!mathArgument.Type.IsVector || mathArgument.Type.Base is not (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                            return RejectExpression("MathF.Sqrt requires a vector float/double argument");
                        var sqrtCallee = mathArgument.Type.Base == SimdStraightLineBaseKind.Double ? "n_sqrt_pd" : "n_sqrt_ps";
                        return new SimdStraightLineMathCall(mathArgument.Type, sqrtCallee, mathArgument);
                    }
                    if (mathMemberName == "Abs")
                    {
                        if (mathArgument.Type.IsVector && mathArgument.Type.Base == SimdStraightLineBaseKind.Int)
                            return new SimdStraightLineFunctionCall(mathArgument.Type, "EntJoy::Mathematics::abs", new[] { mathArgument });
                        if (!mathArgument.Type.IsVector || mathArgument.Type.Base != SimdStraightLineBaseKind.Float)
                            return RejectExpression("MathF.Abs requires a vector float argument");
                        return new SimdStraightLineMathCall(mathArgument.Type, "n_fabs_ps", mathArgument);
                    }
                    if (mathMemberName is "Floor" or "Ceiling")
                    {
                        if (!mathArgument.Type.IsVector || mathArgument.Type.Base != SimdStraightLineBaseKind.Float)
                            return RejectExpression("MathF.Floor/Ceiling requires a vector float argument");
                        var roundingFunction = mathMemberName == "Floor" ? "EntJoy::Mathematics::floor" : "EntJoy::Mathematics::ceil";
                        return new SimdStraightLineFunctionCall(mathArgument.Type, roundingFunction, new[] { mathArgument });
                    }
                    var mathFunction = mathMemberName switch
                    {
                        "Sin" => "sin",
                        "Cos" => "cos",
                        "Tan" => "tan",
                        "Asin" => "asin",
                        "Acos" => "acos",
                        "Atan" => "atan",
                        "Sinh" => "sinh",
                        "Cosh" => "cosh",
                        "Tanh" => "tanh",
                        "Exp" => "exp",
                        "Log" => "log",
                        "Log10" => "log10",
                        _ => null
                    };
                    if (mathFunction == null)
                        return RejectExpression($"math function {mathMemberName} is not supported by StraightLine");
                    if (!mathArgument.Type.IsVector || mathArgument.Type.Base is not (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                        return RejectExpression("StraightLine math calls require a vector float/double argument");
                    if (mathArgument.Type.Base == SimdStraightLineBaseKind.Double && mathFunction != "exp")
                        return RejectExpression("tiered math library currently exposes float vectors only for this function");
                    return new SimdStraightLineMathCall(mathArgument.Type, $"EntJoy::Mathematics::Simd::{tierName}::{mathFunction}", mathArgument);
                case BinaryExpressionSyntax binary:
                    var op = binary.Kind();
                    var left = LowerExpression(binary.Left, false);
                    if (left == null) return null;
                    SimdStraightLineExpr? right;
                    if ((op is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression) && left.Type.IsMask)
                    {
                        var savedLogicalGuard = _laneGuard;
                        var evaluatedWhen = op == SyntaxKind.LogicalAndExpression ? left
                            : new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression", left);
                        _laneGuard = savedLogicalGuard == null ? evaluatedWhen
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedLogicalGuard, evaluatedWhen);
                        right = LowerExpression(binary.Right, false);
                        _laneGuard = savedLogicalGuard;
                    }
                    else
                    {
                        right = LowerExpression(binary.Right, false);
                    }
                    if (right == null) return null;
                    if (left.Type.Base == SimdStraightLineBaseKind.UInt && right is SimdStraightLineLiteral { Type: { IsScalar: true, Base: SimdStraightLineBaseKind.Int } } rightIntLiteral
                        && uint.TryParse(rightIntLiteral.Text, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out _))
                        right = new SimdStraightLineLiteral(SimdStraightLineType.UInt, rightIntLiteral.Text);
                    else if (right.Type.Base == SimdStraightLineBaseKind.UInt && left is SimdStraightLineLiteral { Type: { IsScalar: true, Base: SimdStraightLineBaseKind.Int } } leftIntLiteral
                        && uint.TryParse(leftIntLiteral.Text, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out _))
                        left = new SimdStraightLineLiteral(SimdStraightLineType.UInt, leftIntLiteral.Text);
                    if (op is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                            or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression
                            or SyntaxKind.ModuloExpression or SyntaxKind.BitwiseAndExpression
                            or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression
                            or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression)
                    {
                            var leftBase = left.Type.Base;
                            var rightBase = right.Type.Base;
                            if (leftBase != rightBase
                                && leftBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                                && rightBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                                && (leftBase == SimdStraightLineBaseKind.Double || rightBase == SimdStraightLineBaseKind.Double
                                    || leftBase == SimdStraightLineBaseKind.Float || rightBase == SimdStraightLineBaseKind.Float))
                            {
                                var numericTarget = leftBase == SimdStraightLineBaseKind.Double || rightBase == SimdStraightLineBaseKind.Double
                                    ? SimdStraightLineBaseKind.Double : SimdStraightLineBaseKind.Float;
                                if (CanPromoteNumeric(leftBase, numericTarget) && CanPromoteNumeric(rightBase, numericTarget))
                                {
                                    left = ConvertNumericOperand(left, numericTarget);
                                    right = ConvertNumericOperand(right!, numericTarget);
                                    leftBase = left.Type.Base;
                                    rightBase = right.Type.Base;
                                }
                            }
                            var compatible = leftBase == rightBase
                                && (leftBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                                    or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair or SimdStraightLineBaseKind.FloatPair);
                            var unsignedShift = op is SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression
                                && left.Type.IsVector && left.Type.Base == SimdStraightLineBaseKind.UInt
                                && right.Type.IsScalar && right.Type.Base == SimdStraightLineBaseKind.Int;
                            var pairScalarMix = (op is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                                    or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression)
                                && ((leftBase == SimdStraightLineBaseKind.FloatPair && rightBase == SimdStraightLineBaseKind.Float && right.Type.IsScalar)
                                    || (rightBase == SimdStraightLineBaseKind.FloatPair && leftBase == SimdStraightLineBaseKind.Float && left.Type.IsScalar)
                                    || (leftBase == SimdStraightLineBaseKind.IntPair && rightBase == SimdStraightLineBaseKind.Int && right.Type.IsScalar)
                                    || (leftBase == SimdStraightLineBaseKind.Int && left.Type.IsScalar && rightBase == SimdStraightLineBaseKind.IntPair)
                                    || (op == SyntaxKind.MultiplyExpression && leftBase == SimdStraightLineBaseKind.UIntPair
                                        && rightBase == SimdStraightLineBaseKind.UInt && right.Type.IsScalar));
                            if (!compatible && !pairScalarMix && !unsignedShift)
                                return RejectExpression($"binary operands must share a supported numeric base or supported pair mix ({binary})");
                            var resultBase = pairScalarMix
                                ? (leftBase == SimdStraightLineBaseKind.FloatPair || rightBase == SimdStraightLineBaseKind.FloatPair
                                    ? SimdStraightLineBaseKind.FloatPair
                                    : leftBase == SimdStraightLineBaseKind.UIntPair || rightBase == SimdStraightLineBaseKind.UIntPair
                                        ? SimdStraightLineBaseKind.UIntPair : SimdStraightLineBaseKind.IntPair)
                                : leftBase;
                            var scalarResult = TypeForBase(resultBase);
                            var type = left.Type.IsVector || right.Type.IsVector ? scalarResult.ToVector() : scalarResult;
                            if (unsignedShift) type = left.Type;
                            if (type.IsScalar && op == SyntaxKind.ModuloExpression
                                && type.Base is (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                                return RejectExpression("scalar floating-point remainder is not supported by StraightLine");
                            if (type.IsVector && op is (SyntaxKind.ModuloExpression or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression))
                            {
                                if (left.Type.IsScalar)
                                    left = new SimdStraightLineBroadcast(type, left);
                            }
                            bool nonZeroLiteralDivisor = right is SimdStraightLineLiteral divisorLiteral
                                && divisorLiteral.Type.IsScalar
                                && divisorLiteral.Text is not ("0" or "0u" or "0U" or "0f" or "0F" or "0d" or "0D");
                            if (op is SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression
                                && resultBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                                && !SimdIntegerDivisionSafety.IsSafeDivisor(_model, binary.Right,
                                    resultBase == SimdStraightLineBaseKind.UInt ? SpecialType.System_UInt32 : SpecialType.System_Int32))
                                return RejectExpression("integer division/modulo with an unproven-safe divisor requires guarded scalar execution");
                            if (_laneGuard != null && type.IsVector && !nonZeroLiteralDivisor
                                && (op is SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression)
                                && resultBase is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt)
                            {
                                var guardedRight = right.Type.IsVector ? right : new SimdStraightLineBroadcast(type, right);
                                var one = new SimdStraightLineLiteral(scalarResult, "1");
                                right = new SimdStraightLineSelect(type, _laneGuard, guardedRight,
                                    new SimdStraightLineBroadcast(type, one));
                            }
                            return new SimdStraightLineBinary(type, op.ToString(), left, right);
                    }
                    if ((op is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression) && left.Type.IsMask)
                    {
                        var notLeft = new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", left);
                        var notRight = new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", right);
                        var equal = new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseOrExpression",
                            new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", left, right),
                            new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", notLeft, notRight));
                        if (op == SyntaxKind.EqualsExpression) return equal;
                        return new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", equal);
                    }
                    if (op is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                        or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
                        or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression)
                    {
                        var leftNumeric = SymbolHelper.GetBoundType(_model, binary.Left)?.SpecialType ?? SpecialType.None;
                        var rightNumeric = SymbolHelper.GetBoundType(_model, binary.Right)?.SpecialType ?? SpecialType.None;
                        bool leftUnsigned = leftNumeric == SpecialType.System_UInt32;
                        bool rightUnsigned = rightNumeric == SpecialType.System_UInt32;
                        bool leftSigned = leftNumeric is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte;
                        bool rightSigned = rightNumeric is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte;
                        if ((leftUnsigned && rightSigned) || (rightUnsigned && leftSigned))
                        {
                            var signedOperand = leftUnsigned ? binary.Right : binary.Left;
                            if (!IsNonNegativeIntegerConstant(signedOperand))
                                return RejectExpression("mixed signed/unsigned comparison promotes to 64-bit and requires the generic path");
                        }
                        var comparisonType = left.Type.IsScalar && right.Type.IsScalar ? SimdStraightLineType.Bool : SimdStraightLineType.Mask;
                        return new SimdStraightLineBinary(comparisonType, op.ToString(), left, right);
                    }
                    if (op is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
                    {
                        if (left.Type.IsScalar && left.Type.Base == SimdStraightLineBaseKind.Bool
                            && right.Type.IsScalar && right.Type.Base == SimdStraightLineBaseKind.Bool)
                            return new SimdStraightLineBinary(SimdStraightLineType.Bool, op.ToString(), left, right);
                        if ((left.Type.IsMask || (left.Type.IsScalar && left.Type.Base == SimdStraightLineBaseKind.Bool))
                            && (right.Type.IsMask || (right.Type.IsScalar && right.Type.Base == SimdStraightLineBaseKind.Bool)))
                            return new SimdStraightLineBinary(SimdStraightLineType.Mask, op.ToString(), left, right);
                        SimdStraightLineExpr l = left, r = right;
                        if (l is SimdStraightLineLiteral lLit && lLit.Type.IsScalar && lLit.Type.Base == SimdStraightLineBaseKind.Bool)
                            l = new SimdStraightLineLiteral(SimdStraightLineType.Mask, lLit.Text == "true" ? "simd_mask::all_true()" : "simd_mask::from_bool(false)");
                        if (r is SimdStraightLineLiteral rLit && rLit.Type.IsScalar && rLit.Type.Base == SimdStraightLineBaseKind.Bool)
                            r = new SimdStraightLineLiteral(SimdStraightLineType.Mask, rLit.Text == "true" ? "simd_mask::all_true()" : "simd_mask::from_bool(false)");
                        if (l.Type.IsMask && r.Type.IsMask)
                            return new SimdStraightLineBinary(SimdStraightLineType.Mask, op.ToString(), l, r);
                        return RejectExpression("logical &&/|| requires lane masks");
                    }
                    return RejectExpression($"binary operator {op} is not supported by M1 StraightLine");
                default:
                    return RejectExpression($"expression {expression.Kind()} is not supported by M1 StraightLine");
            }
        }

        private SimdStraightLineExpr? RejectExpression(string reason)
        {
            _reason = reason;
            return null;
        }

        private bool IsNonNegativeIntegerConstant(ExpressionSyntax expression)
        {
            var constant = _model.GetConstantValue(expression);
            if (!constant.HasValue) return false;
            return constant.Value switch
            {
                int value => value >= 0,
                uint _ => true,
                long value => value >= 0 && value <= uint.MaxValue,
                short value => value >= 0,
                ushort _ => true,
                byte _ => true,
                sbyte value => value >= 0,
                _ => false
            };
        }

        private SimdStraightLineExpr? LowerLocalIncrement(ExpressionSyntax operand, bool increment, bool prefix)
        {
                    if (operand is not IdentifierNameSyntax name || !TryGetLocal(name, out var localType))
                return RejectExpression("increment/decrement requires a local variable");
            if (!localType.IsVector || localType.Base != SimdStraightLineBaseKind.Int)
                return RejectExpression("increment/decrement requires a vector<int> local");
            if (_pendingStatements == null || _insideUnrolling || _maskedLoopLanesName != null || _entryMaskName != null
                || _laneGuard != null || _finishedLanesName != null || _uniformLoopDepth > 0)
                return RejectExpression("increment/decrement is supported only in a top-level statement expression");
            var emitted = EmittedName(name);
            var current = new SimdStraightLineName(localType, emitted);
            var updated = new SimdStraightLineBinary(localType, increment ? "AddExpression" : "SubtractExpression", current,
                new SimdStraightLineLiteral(SimdStraightLineType.Int, "1"));
            if (prefix)
            {
                _pendingStatements.Add(new SimdStraightLineAssign(current, updated));
                return current;
            }
            var tempName = $"__autosimd_expr_temp_{_expressionTempCounter++}";
            _pendingStatements.Add(new SimdStraightLineDeclaration(tempName, localType, current));
            _pendingStatements.Add(new SimdStraightLineAssign(current, updated));
            return new SimdStraightLineName(localType, tempName);
        }

        private SimdStraightLineStmt? RejectStatement(string reason)
        {
            _reason = reason;
            return null;
        }

    }
}
