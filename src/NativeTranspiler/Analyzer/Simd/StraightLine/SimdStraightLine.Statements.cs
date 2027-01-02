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

        private SimdStraightLineStmt? LowerStatement(StatementSyntax statement)
        {
            switch (statement)
            {
                case LocalDeclarationStatementSyntax declaration:
                    return LowerLocalDeclaration(declaration.Declaration.Type, declaration.Declaration.Variables[0]);
                case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax fieldAssignment }
                    when GetStructFieldTarget(fieldAssignment.Left) is { } fieldAssignmentTarget:
                    return LowerStructFieldAssignment(fieldAssignment, fieldAssignmentTarget);
                case ExpressionStatementSyntax { Expression: PrefixUnaryExpressionSyntax fieldIncrement }
                    when fieldIncrement.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        && GetStructFieldTarget(fieldIncrement.Operand) is { } fieldIncrementTarget:
                    return LowerStructFieldIncrement(fieldIncrementTarget,
                        fieldIncrement.IsKind(SyntaxKind.PreIncrementExpression));
                case ExpressionStatementSyntax { Expression: PostfixUnaryExpressionSyntax fieldIncrement }
                    when fieldIncrement.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                        && GetStructFieldTarget(fieldIncrement.Operand) is { } fieldIncrementTarget:
                    return LowerStructFieldIncrement(fieldIncrementTarget,
                        fieldIncrement.IsKind(SyntaxKind.PostIncrementExpression));
                case ExpressionStatementSyntax localUpdate when IsLocalUpdate(localUpdate.Expression):
                    var laneMaskedUpdate = _maskedLoopLanesName != null || _entryMaskName != null || _finishedLanesName != null
                        || _laneGuard != null;
                    var localValue = LowerLocalUpdate(localUpdate.Expression, laneVarying: laneMaskedUpdate,
                        out _, out var localTarget, out var localTargetType);
                    if (localValue == null) return null;
                    var localTargetName = new SimdStraightLineName(localTargetType, EmittedName(localTarget));
                    var activeLanes = CurrentValidLanes();
                    if (activeLanes != null)
                        localValue = new SimdStraightLineSelect(localTargetType, activeLanes, localValue, localTargetName);
                    return new SimdStraightLineAssign(localTargetName, localValue);
                case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                    when assignment.Left is ElementAccessExpressionSyntax
                        && (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                            || CompoundBinaryKind(assignment.Kind()) != SyntaxKind.None):
                    if (assignment.Left is not ElementAccessExpressionSyntax element
                        || element.Expression is not IdentifierNameSyntax collection
                        || element.ArgumentList.Arguments.Count != 1) return RejectStatement("only Array[index] assignments are supported by StraightLine");
                    var index = LowerExpression(element.ArgumentList.Arguments[0].Expression, allowMask: false);
                    if (index == null) return null;
                    if (!index.Type.IsVector || index.Type.Base != SimdStraightLineBaseKind.Int)
                        return RejectStatement("array index must be a vector int expression");
                    if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        && assignment.Right is IdentifierNameSyntax structWriteBack
                        && SymbolHelper.GetBoundSymbol(_model, structWriteBack) is ILocalSymbol structWriteBackSymbol
                        && _structLocals.TryGetValue(structWriteBackSymbol, out var structWriteBackInfo)
                        && _model?.GetTypeInfo(element).Type is INamedTypeSymbol writeBackElementType
                        && SymbolEqualityComparer.Default.Equals(writeBackElementType, structWriteBackInfo.StructType))
                        return LowerStructLocalWriteBack(collection, index, structWriteBackInfo);
                    SimdStraightLineType? pairStoreType = null;
                    if (_model?.GetTypeInfo(element).Type is INamedTypeSymbol storeElementSymbol
                        && TryPairBase(storeElementSymbol.Name, out var storePairBase))
                        pairStoreType = TypeForBase(storePairBase).ToVector();
                    SimdStraightLineBaseKind? storeBase = pairStoreType?.Base;
                    if (storeBase == null && _model?.GetTypeInfo(element).Type is { } storeElementType)
                    {
                        storeBase = storeElementType.SpecialType switch
                        {
                            SpecialType.System_Int32 => SimdStraightLineBaseKind.Int,
                            SpecialType.System_UInt32 => SimdStraightLineBaseKind.UInt,
                            SpecialType.System_Single => SimdStraightLineBaseKind.Float,
                            SpecialType.System_Double => SimdStraightLineBaseKind.Double,
                            _ => null
                        };
                    }
                    if (storeBase == null)
                        return RejectStatement("array element type is not int, uint, float, double or supported pair");
                    var value = LowerExpression(assignment.Right, allowMask: false);
                    if (value == null) return null;
                    if (pairStoreType != null)
                    {
                        if (value.Type != pairStoreType)
                            return RejectStatement("assigned pair value must match the array pair element type");
                    }
                    else
                    {
                        if (value.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                            or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                            return RejectStatement("assigned value must be int, uint, float or double");
                        if (!value.Type.IsVector)
                        {
                            MarkScalarReadsBeforePromotion(assignment.Right);
                            value = new SimdStraightLineBroadcast(value.Type.ToVector(), value);
                        }
                        if (value.Type.Base != storeBase.Value)
                        {
                            if (!CanPromoteNumeric(value.Type.Base, storeBase.Value))
                                return RejectStatement("assigned value requires an unsupported numeric conversion");
                            value = ConvertNumericOperand(value, storeBase.Value);
                        }
                    }
                    var storeType = pairStoreType ?? TypeForBase(storeBase.Value).ToVector();
                    var collectionAccess = ResolveCollection(collection);
                    if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
                    {
                        var compoundKind = CompoundBinaryKind(assignment.Kind());
                        if (compoundKind is not (SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                            or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression))
                            return RejectStatement("unsupported compound array assignment operator");
                        var current = new SimdStraightLineGather(storeType, collectionAccess, index,
                            new SimdStraightLineType(storeBase.Value, SimdStraightLineLane.Scalar), CurrentValidLanes());
                        value = new SimdStraightLineBinary(storeType, compoundKind.ToString(), current, value);
                    }
                    var target = new SimdStraightLineElementAccess(storeType, collectionAccess, index);
                    var assignmentLanes = CurrentValidLanes();
                    if (assignmentLanes != null)
                        return new SimdStraightLineMaskedAssign(target, assignmentLanes, value);
                    return new SimdStraightLineAssign(target, value);
                case ContinueStatementSyntax continueStatement when _uniformLoopDepth > 0 && _scalarBranchDepth > 0:
                    return new SimdStraightLineLoopContinue();
                case ContinueStatementSyntax when _maskedLoopLanesName != null && _iterationExitMaskName != null:
                    return LowerLoopControl("continue");
                case BreakStatementSyntax when _maskedLoopLanesName != null && _iterationExitMaskName != null:
                    return LowerLoopControl("break");
                case ReturnStatementSyntax returnStatement when returnStatement.Expression == null:
                    return LowerReturnStatement();
                case EmptyStatementSyntax:
                    return new SimdStraightLineBlock(System.Array.Empty<SimdStraightLineStmt>());
                case ForStatementSyntax forLoop:
                    // Nested loops inside an unrolled body stay as runtime loops, bounding total unrolling.
                    if (_insideUnrolling) return LowerUniformRuntimeForLoop(forLoop);
                    return LowerFixedForLoop(forLoop) ?? LowerUniformRuntimeForLoop(forLoop) ?? LowerMaskedForLoop(forLoop);
                case IfStatementSyntax branch:
                    var condition = LowerExpression(branch.Condition, allowMask: true);
                    if (condition == null) return null;
                    if (condition.Type.IsScalar && condition.Type.Base == SimdStraightLineBaseKind.Bool)
                        MarkScalarReadsBeforePromotion(branch.Condition);
                    if (condition.Type.IsScalar && condition.Type.Base == SimdStraightLineBaseKind.Bool)
                    {
                        var savedLocals = new Dictionary<ILocalSymbol, SimdStraightLineType>(_locals, SymbolEqualityComparer.Default);
                        _scalarBranchDepth++;
                        SimdStraightLineStmt[]? thenStatements = null;
                        SimdStraightLineStmt[]? elseStatements = null;
                        try
                        {
                            thenStatements = LowerBranchStatements(branch.Statement);
                            if (thenStatements != null)
                            {
                                foreach (var pair in _locals)
                                    if (savedLocals.TryGetValue(pair.Key, out var prior) && prior != pair.Value && pair.Value.IsVector)
                                        savedLocals[pair.Key] = pair.Value;
                                if (branch.Else != null)
                                {
                                    RestoreLocals(savedLocals);
                                    elseStatements = LowerBranchStatements(branch.Else.Statement);
                                }
                            }
                        }
                        finally { _scalarBranchDepth--; }
                        if (thenStatements == null) return null;
                        if (branch.Else != null && elseStatements == null) return null;
                        foreach (var pair in _locals)
                            if (savedLocals.TryGetValue(pair.Key, out var prior) && prior != pair.Value && pair.Value.IsVector)
                                savedLocals[pair.Key] = pair.Value;
                        RestoreLocals(savedLocals);
                        return new SimdStraightLineIfElse(condition, thenStatements, elseStatements);
                    }
                    if (!condition.Type.IsMask)
                        return RejectStatement("if condition must be a lane mask or uniform bool");
                    bool complexGuardedElse = branch.Else != null
                        && (!IsSingleExpressionBranch(branch.Statement) || !IsSingleExpressionBranch(branch.Else.Statement))
                        && (_maskedLoopLanesName != null || _laneGuard != null || _entryMaskName != null);
                    bool complexGuardedSingle = branch.Else == null
                        && (_maskedLoopLanesName != null || _laneGuard != null)
                        && !IsSingleExpressionBranch(branch.Statement)
                        && !(_maskedLoopLanesName == null && branch.DescendantNodes().Any(node =>
                            node is BreakStatementSyntax || node is ContinueStatementSyntax));
                    if (branch.DescendantNodes().OfType<ReturnStatementSyntax>()
                            .Any(returnStatement => returnStatement.Expression == null)
                        || (_maskedLoopLanesName != null && branch.DescendantNodes().Any(node =>
                            node is BreakStatementSyntax || node is ContinueStatementSyntax))
                        || complexGuardedElse || complexGuardedSingle)
                        return LowerLaneGuardedBranch(branch, condition);
                    if (branch.Else == null && _uniformLoopDepth > 0 && _maskedLoopLanesName == null)
                    {
                        var guardBody = branch.Statement is BlockSyntax continueGuardBlock && continueGuardBlock.Statements.Count == 1
                            ? continueGuardBlock.Statements[0] : branch.Statement;
                        if (guardBody is ContinueStatementSyntax)
                        {
                            var keepLanes = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression", condition);
                            _laneGuard = _laneGuard == null ? keepLanes
                                : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", _laneGuard, keepLanes);
                            return new SimdStraightLineBlock(System.Array.Empty<SimdStraightLineStmt>());
                        }
                    }
                    if (branch.Else == null && _maskedLoopLanesName == null
                        && TryGetLoopTerminatedBlock(branch.Statement, out var exitPrefix, out var isBreak)
                        && (isBreak
                            ? _insideUnrolling && _uniformLoopDepth == 0 && _unrollBreakMaskName != null
                            : _insideUnrolling || _uniformLoopDepth > 0))
                    {
                        var savedGuard = _laneGuard;
                        var guardName = $"__autosimd_guard_{_laneGuardCounter++}";
                        var guardRef = new SimdStraightLineName(SimdStraightLineType.Mask, guardName);
                        var guarded = new List<SimdStraightLineStmt>
                        {
                            new SimdStraightLineDeclaration(guardName, SimdStraightLineType.Mask, condition)
                        };
                        _laneGuard = savedGuard == null ? guardRef
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, guardRef);
                        var prefixStatements = LowerStatements(exitPrefix);
                        if (prefixStatements == null) { _laneGuard = savedGuard; return null; }
                        guarded.AddRange(prefixStatements);
                        var keptLanes = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression", guardRef);
                        _laneGuard = savedGuard == null ? keptLanes
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, keptLanes);
                        if (isBreak) guarded.Add(new SimdStraightLineMaskAccumulate(_unrollBreakMaskName!, guardRef));
                        return new SimdStraightLineBlock(guarded.ToArray());
                    }
                    if (branch.Else != null && _maskedLoopLanesName == null && _entryMaskName == null && _laneGuard == null
                        && (!IsSingleExpressionBranch(branch.Statement) || !IsSingleExpressionBranch(branch.Else.Statement)))
                    {
                        var savedEntryMask = _entryMaskName;
                        _entryMaskName = "__autosimd_entry";
                        var thenStatements = LowerBranchStatements(branch.Statement);
                        if (thenStatements == null)
                        {
                            _entryMaskName = savedEntryMask;
                            return null;
                        }
                        _entryMaskName = "__autosimd_entry";
                        var elseStatements = LowerBranchStatements(branch.Else.Statement);
                        _entryMaskName = savedEntryMask;
                        if (elseStatements == null) return null;
                        var elseMask = new SimdStraightLineUnary(SimdStraightLineType.Mask, "BitwiseNotExpression", condition);
                        return new SimdStraightLineBlock(new SimdStraightLineStmt[]
                        {
                            new SimdStraightLineMaskedBlock(condition, thenStatements),
                            new SimdStraightLineMaskedBlock(elseMask, elseStatements)
                        });
                    }
                    if (branch.Else == null && _maskedLoopLanesName != null
                        && branch.Statement is BlockSyntax laneBlock && laneBlock.Statements.Count > 1)
                        return LowerLaneGuardedBlock(laneBlock, condition);
                    if (branch.Else == null && (_entryMaskName != null || _laneGuard != null)
                        && branch.Statement is BlockSyntax guardedBlock && guardedBlock.Statements.Count > 1)
                    {
                        return LowerLaneGuardedBlock(guardedBlock, condition);
                    }
                    if (branch.Else == null && _maskedLoopLanesName == null && _entryMaskName == null
                        && !IsSingleExpressionBranch(branch.Statement))
                    {
                        var savedEntryMask = _entryMaskName;
                        _entryMaskName = "__autosimd_entry";
                        var entryStatements = LowerBranchStatements(branch.Statement);
                        _entryMaskName = savedEntryMask;
                        if (entryStatements == null) return null;
                        return new SimdStraightLineMaskedBlock(condition, entryStatements);
                    }
                    var branchBody = branch.Statement is BlockSyntax thenBlock && thenBlock.Statements.Count == 1
                        ? thenBlock.Statements[0] : branch.Statement;
                    if (branchBody is not ExpressionStatementSyntax branchExpression)
                        return RejectStatement("only single local updates are supported in lane-mask if by StraightLine");
                    if (!IsLocalUpdate(branchExpression.Expression))
                    {
                        var branchValidLanes = CurrentValidLanes();
                        var thenMask = branchValidLanes == null ? condition
                            : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", condition, branchValidLanes);
                        var thenStore = LowerLaneStore(branchExpression.Expression, thenMask);
                        if (thenStore == null) return null;
                        if (branch.Else == null)
                            return new SimdStraightLineMaskedAssign(thenStore.Value.Target, thenMask, thenStore.Value.Value);
                        var elseStoreBody = branch.Else.Statement is BlockSyntax elseStoreBlock && elseStoreBlock.Statements.Count == 1
                            ? elseStoreBlock.Statements[0] : branch.Else.Statement;
                        if (elseStoreBody is not ExpressionStatementSyntax elseStoreExpression)
                            return RejectStatement("lane-mask if/else store branches must be single statements");
                        SimdStraightLineExpr inverted = new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", condition);
                        if (branchValidLanes != null)
                            inverted = new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", inverted, branchValidLanes);
                        var elseStore = LowerLaneStore(elseStoreExpression.Expression, inverted);
                        if (elseStore == null) return null;
                        return new SimdStraightLineBlock(new SimdStraightLineStmt[]
                        {
                            new SimdStraightLineMaskedAssign(thenStore.Value.Target, thenMask, thenStore.Value.Value),
                            new SimdStraightLineMaskedAssign(elseStore.Value.Target, inverted, elseStore.Value.Value)
                        });
                    }
                    var branchActive = CurrentValidLanes();
                    var thenGuard = branchActive == null ? condition
                        : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", condition, branchActive);
                    var updated = LowerLocalUpdate(branchExpression.Expression, laneVarying: true,
                        out var maskTarget, out var maskTargetIdentifier, out var maskTargetType, thenGuard);
                    if (updated == null) return null;
                    var currentName = new SimdStraightLineName(maskTargetType, EmittedName(maskTargetIdentifier));
                    condition = thenGuard;
                    if (branch.Else == null)
                        return new SimdStraightLineAssign(currentName,
                            new SimdStraightLineSelect(maskTargetType, condition, updated, currentName));
                    var elseBody = branch.Else.Statement is BlockSyntax elseBlock && elseBlock.Statements.Count == 1
                        ? elseBlock.Statements[0] : branch.Else.Statement;
                    if (elseBody is not ExpressionStatementSyntax elseExpression)
                        return RejectStatement("only single local updates are supported in lane-mask if/else by StraightLine");
                    SimdStraightLineExpr elseGuard = new SimdStraightLineUnary(SimdStraightLineType.Mask, "LogicalNotExpression", condition);
                    if (branchActive != null)
                        elseGuard = new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", elseGuard, branchActive);
                    var elseUpdated = LowerLocalUpdate(elseExpression.Expression, laneVarying: true,
                        out var elseTarget, out var elseTargetIdentifier, out var elseTargetType, elseGuard);
                    if (elseUpdated == null) return null;
                    if (!SymbolEqualityComparer.Default.Equals(
                        BoundLocal(_model, elseTargetIdentifier), BoundLocal(_model, maskTargetIdentifier)))
                        return RejectStatement("lane-mask if/else branches must update the same local");
                    if (elseUpdated.Type != maskTargetType)
                        elseUpdated = new SimdStraightLineBroadcast(maskTargetType, elseUpdated);
                    var selected = new SimdStraightLineSelect(maskTargetType, condition, updated, elseUpdated);
                    if (branchActive != null)
                        selected = new SimdStraightLineSelect(maskTargetType, branchActive, selected, currentName);
                    return new SimdStraightLineAssign(currentName, selected);
                default:
                    return RejectStatement($"statement {statement.Kind()} is not supported by M1 StraightLine");
            }
        }

        private SimdStraightLineStmt[]? LowerBranchStatements(StatementSyntax statement)
            => statement is BlockSyntax block ? LowerStatements(block.Statements) : LowerStatements(new[] { statement });

        private SimdStraightLineStmt? LowerLaneGuardedBlock(BlockSyntax block, SimdStraightLineExpr condition)
        {
            var savedGuard = _laneGuard;
            var guardName = $"__autosimd_guard_{_laneGuardCounter++}";
            var guardDeclaration = new SimdStraightLineDeclaration(guardName, SimdStraightLineType.Mask, condition);
            var guardRef = new SimdStraightLineName(SimdStraightLineType.Mask, guardName);
            _laneGuard = savedGuard == null ? guardRef
                : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, guardRef);
            var guardedStatements = LowerBranchStatements(block);
            _laneGuard = savedGuard;
            if (guardedStatements == null) return null;
            var guarded = new List<SimdStraightLineStmt>(guardedStatements.Length + 1) { guardDeclaration };
            guarded.AddRange(guardedStatements);
            return new SimdStraightLineBlock(guarded.ToArray());
        }

        private SimdStraightLineStmt? LowerReturnStatement()
        {
            var retireLanes = CurrentValidLanes()
                ?? new SimdStraightLineName(SimdStraightLineType.Mask, SimdMask.AllTrueText);
            _finishedLanesName = "__autosimd_finished_lanes";
            return new SimdStraightLineLaneRetire(retireLanes, _maskedLoopLanesName != null);
        }

        private SimdStraightLineStmt? LowerLoopControl(string kind)
        {
            var lanes = CurrentValidLanes()
                ?? new SimdStraightLineName(SimdStraightLineType.Mask, SimdMask.AllTrueText);
            return new SimdStraightLineLoopRetire(kind, lanes);
        }

        private SimdStraightLineStmt? LowerLaneGuardedBranch(IfStatementSyntax branch, SimdStraightLineExpr condition)
        {
            var savedGuard = _laneGuard;
            var guardName = $"__autosimd_guard_{_laneGuardCounter++}";
            var guardRef = new SimdStraightLineName(SimdStraightLineType.Mask, guardName);
            var statements = new List<SimdStraightLineStmt>
            {
                new SimdStraightLineDeclaration(guardName, SimdStraightLineType.Mask, condition)
            };

            _laneGuard = savedGuard == null ? guardRef
                : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, guardRef);
            var thenStatements = LowerBranchStatements(branch.Statement);
            _laneGuard = savedGuard;
            if (thenStatements == null) return null;
            statements.AddRange(thenStatements);

            if (branch.Else != null)
            {
                var elseCondition = new SimdStraightLineUnary(SimdStraightLineType.Mask,
                    "LogicalNotExpression", condition);
                _laneGuard = savedGuard == null ? elseCondition
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression",
                        savedGuard, elseCondition);
                var elseStatements = LowerBranchStatements(branch.Else.Statement);
                _laneGuard = savedGuard;
                if (elseStatements == null) return null;
                statements.AddRange(elseStatements);
            }
            return new SimdStraightLineBlock(statements.ToArray());
        }

        private static bool IsSingleExpressionBranch(StatementSyntax statement)
            => statement is ExpressionStatementSyntax
                || (statement is BlockSyntax block && block.Statements.Count == 1 && block.Statements[0] is ExpressionStatementSyntax);

        private void RestoreLocals(Dictionary<ILocalSymbol, SimdStraightLineType> saved)
        {
            _locals.Clear();
            foreach (var pair in saved) _locals[pair.Key] = pair.Value;
        }

        private static bool IsLocalUpdate(ExpressionSyntax expression)
            => (expression is AssignmentExpressionSyntax assignment && assignment.Left is IdentifierNameSyntax)
                || (expression is PrefixUnaryExpressionSyntax prefix && prefix.Operand is IdentifierNameSyntax
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                || (expression is PostfixUnaryExpressionSyntax postfix && postfix.Operand is IdentifierNameSyntax
                    && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)));

        private static SyntaxKind CompoundBinaryKind(SyntaxKind kind) => kind switch
        {
            SyntaxKind.AddAssignmentExpression => SyntaxKind.AddExpression,
            SyntaxKind.SubtractAssignmentExpression => SyntaxKind.SubtractExpression,
            SyntaxKind.MultiplyAssignmentExpression => SyntaxKind.MultiplyExpression,
            SyntaxKind.DivideAssignmentExpression => SyntaxKind.DivideExpression,
            SyntaxKind.ModuloAssignmentExpression => SyntaxKind.ModuloExpression,
            SyntaxKind.AndAssignmentExpression => SyntaxKind.BitwiseAndExpression,
            SyntaxKind.OrAssignmentExpression => SyntaxKind.BitwiseOrExpression,
            SyntaxKind.ExclusiveOrAssignmentExpression => SyntaxKind.ExclusiveOrExpression,
            SyntaxKind.LeftShiftAssignmentExpression => SyntaxKind.LeftShiftExpression,
            SyntaxKind.RightShiftAssignmentExpression => SyntaxKind.RightShiftExpression,
            _ => SyntaxKind.None
        };

        private SimdStraightLineExpr? LowerLocalUpdate(ExpressionSyntax expression, bool laneVarying,
            out string targetName, out IdentifierNameSyntax targetIdentifier, out SimdStraightLineType targetType,
            SimdStraightLineExpr? guard = null)
        {
            var savedGuard = _laneGuard;
            if (guard != null)
                _laneGuard = savedGuard == null ? guard
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, guard);
            try
            {
                return LowerLocalUpdateCore(expression, laneVarying, out targetName, out targetIdentifier, out targetType);
            }
            finally
            {
                _laneGuard = savedGuard;
            }
        }

        private SimdStraightLineExpr? LowerLocalUpdateCore(ExpressionSyntax expression, bool laneVarying,
            out string targetName, out IdentifierNameSyntax targetIdentifier, out SimdStraightLineType targetType)
        {
            targetName = "";
            targetType = default;
            targetIdentifier = null!;
            bool simple = false, plusOne = false, minusOne = false;
            SyntaxKind binaryKind = SyntaxKind.None;
            ExpressionSyntax? rightSyntax = null;

            if (expression is AssignmentExpressionSyntax assignment && assignment.Left is IdentifierNameSyntax assignmentTarget)
            {
                targetName = assignmentTarget.Identifier.Text;
                targetIdentifier = assignmentTarget;
                if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)) simple = true;
                else
                {
                    binaryKind = CompoundBinaryKind(assignment.Kind());
                    if (binaryKind == SyntaxKind.None)
                    {
                        _reason = "unsupported assignment operator in StraightLine local update";
                        return null;
                    }
                }
                rightSyntax = assignment.Right;
            }
            else if (expression is PrefixUnaryExpressionSyntax prefix && prefix.Operand is IdentifierNameSyntax prefixTarget
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
            {
                targetName = prefixTarget.Identifier.Text;
                targetIdentifier = prefixTarget;
                plusOne = prefix.IsKind(SyntaxKind.PreIncrementExpression);
                minusOne = !plusOne;
            }
            else if (expression is PostfixUnaryExpressionSyntax postfix && postfix.Operand is IdentifierNameSyntax postfixTarget
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
            {
                targetName = postfixTarget.Identifier.Text;
                targetIdentifier = postfixTarget;
                plusOne = postfix.IsKind(SyntaxKind.PostIncrementExpression);
                minusOne = !plusOne;
            }
            else
            {
                _reason = "unsupported local update expression in StraightLine";
                return null;
            }

            if (BoundLocal(_model, targetIdentifier) is not { } targetLocal
                || !_locals.TryGetValue(targetLocal, out var localType))
            {
                _reason = $"local update targets unknown local {targetName}";
                return null;
            }
            if (laneVarying && !localType.IsVector)
            {
                if (localType.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double) || !localType.IsScalar)
                {
                    _reason = "only scalar numeric locals can be promoted by a lane-mask update";
                    return null;
                }
                localType = PromoteLocalToVector(targetName, targetIdentifier);
            }
            targetType = localType;
            var current = new SimdStraightLineName(localType, targetName);

            if (simple)
            {
                var value = LowerExpression(rightSyntax!, false);
                if (value == null) return null;
                if (laneVarying && !value.Type.IsVector && value.Type.Base == localType.Base)
                    value = new SimdStraightLineBroadcast(localType, value);
                if (value.Type != localType)
                {
                    _reason = "local assignment type mismatch";
                    return null;
                }
                return value;
            }
            if (plusOne || minusOne)
            {
                var scalar = localType.Base == SimdStraightLineBaseKind.Float ? SimdStraightLineType.Float
                    : localType.Base == SimdStraightLineBaseKind.Double ? SimdStraightLineType.Double : SimdStraightLineType.Int;
                var one = new SimdStraightLineLiteral(scalar, "1");
                return new SimdStraightLineBinary(localType,
                    (plusOne ? SyntaxKind.AddExpression : SyntaxKind.SubtractExpression).ToString(), current, one);
            }
            var right = LowerExpression(rightSyntax!, false);
            if (right == null) return null;
            if (right.Type.Base != localType.Base)
            {
                _reason = "compound assignment operand base type mismatch";
                return null;
            }
            return new SimdStraightLineBinary(localType, binaryKind.ToString(), current, right);
        }

        private (SimdStraightLineElementAccess Target, SimdStraightLineExpr Value)? LowerLaneStore(ExpressionSyntax expression,
            SimdStraightLineExpr? guard = null)
        {
            var savedGuard = _laneGuard;
            if (guard != null)
                _laneGuard = savedGuard == null ? guard
                    : new SimdStraightLineBinary(SimdStraightLineType.Mask, "BitwiseAndExpression", savedGuard, guard);
            try
            {
                return LowerLaneStoreCore(expression);
            }
            finally
            {
                _laneGuard = savedGuard;
            }
        }

        private (SimdStraightLineElementAccess Target, SimdStraightLineExpr Value)? LowerLaneStoreCore(ExpressionSyntax expression)
        {
            if (expression is not AssignmentExpressionSyntax assignment
                || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || assignment.Left is not ElementAccessExpressionSyntax element
                || element.Expression is not IdentifierNameSyntax collection
                || element.ArgumentList.Arguments.Count != 1)
            {
                _reason = "lane-mask if branch must be a local update or array element store";
                return null;
            }
            var index = LowerExpression(element.ArgumentList.Arguments[0].Expression, false);
            if (index == null) return null;
            if (!index.Type.IsVector || index.Type.Base != SimdStraightLineBaseKind.Int)
            {
                _reason = "lane-mask store index must be a vector int expression";
                return null;
            }
            var value = LowerExpression(assignment.Right, false);
            if (value == null) return null;
            if (value.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
            {
                _reason = "lane-mask store value must be int, uint, float or double";
                return null;
            }
            if (!value.Type.IsVector)
            {
                MarkScalarReadsBeforePromotion(assignment.Right);
                value = new SimdStraightLineBroadcast(value.Type.ToVector(), value);
            }
            SimdStraightLineBaseKind? storeBase = _model?.GetTypeInfo(element).Type is { } storeElementType
                ? storeElementType.SpecialType switch
                {
                    SpecialType.System_Int32 => SimdStraightLineBaseKind.Int,
                    SpecialType.System_UInt32 => SimdStraightLineBaseKind.UInt,
                    SpecialType.System_Single => SimdStraightLineBaseKind.Float,
                    SpecialType.System_Double => SimdStraightLineBaseKind.Double,
                    _ => null
                }
                : null;
            if (storeBase == null)
            {
                _reason = "lane-mask store element type is not int, uint, float or double";
                return null;
            }
            if (value.Type.Base != storeBase.Value)
            {
                if (!CanPromoteNumeric(value.Type.Base, storeBase.Value))
                {
                    _reason = "lane-mask store value requires an unsupported numeric conversion";
                    return null;
                }
                value = ConvertNumericOperand(value, storeBase.Value);
            }
            var target = new SimdStraightLineElementAccess(TypeForBase(storeBase.Value).ToVector(),
                ResolveCollection(collection), index);
            return (target, value);
        }

        private void MarkScalarReadsBeforePromotion(ExpressionSyntax expression)
        {
            foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                if (TryGetLocal(identifier, out var localType) && localType.IsScalar
                    && BoundLocal(_model, identifier) is { } readLocal)
                    _localUsedBeforePromotion.Add(readLocal);
        }

        private static bool TryGetIdentifier(ExpressionSyntax expression, out string name)
        {
            name = "";
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            if (expression is IdentifierNameSyntax identifier)
            {
                name = identifier.Identifier.Text;
                return true;
            }
            return false;
        }

        private static bool TryGetIntConstant(ExpressionSyntax expression, out int value)
        {
            value = 0;
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return TryGetIntConstant(parenthesized.Expression, out value);
                case PrefixUnaryExpressionSyntax minus when minus.IsKind(SyntaxKind.UnaryMinusExpression)
                    && TryGetIntConstant(minus.Operand, out var inner):
                    value = -inner;
                    return true;
                case PrefixUnaryExpressionSyntax plus when plus.IsKind(SyntaxKind.UnaryPlusExpression):
                    return TryGetIntConstant(plus.Operand, out value);
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NumericLiteralExpression):
                    return int.TryParse(literal.Token.Text, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out value);
                case BinaryExpressionSyntax binary:
                    if (!TryGetIntConstant(binary.Left, out var left) || !TryGetIntConstant(binary.Right, out var right))
                        return false;
                    long computed;
                    if (binary.IsKind(SyntaxKind.AddExpression)) computed = (long)left + right;
                    else if (binary.IsKind(SyntaxKind.SubtractExpression)) computed = (long)left - right;
                    else if (binary.IsKind(SyntaxKind.MultiplyExpression)) computed = (long)left * right;
                    else return false;
                    if (computed < int.MinValue || computed > int.MaxValue) return false;
                    value = (int)computed;
                    return true;
                default:
                    return false;
            }
        }

    }
}
