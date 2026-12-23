namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>Independent type/lane re-check of a complete StraightLine method body. Construction never relies on it.</summary>
    internal static class SimdStraightLineValidator
    {
        public static bool TryValidate(SimdStraightLineStmt[] body, out string? reason)
        {
            for (var i = 0; i < body.Length; i++)
                if (!Validate(body[i], $"body[{i}]", out reason)) return false;
            reason = null;
            return true;
        }

        private static bool IsMaskOrBool(SimdStraightLineType type)
            => type.IsMask || (type.IsScalar && type.Base == SimdStraightLineBaseKind.Bool);

        private static bool Validate(SimdStraightLineStmt statement, string path, out string? reason)
        {
            switch (statement)
            {
                case SimdStraightLineBlock block:
                    for (var i = 0; i < block.Statements.Length; i++)
                        if (!Validate(block.Statements[i], $"{path}[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineDeclaration declaration:
                    if (declaration.Initializer != null)
                    {
                        if (declaration.Initializer.Type != declaration.Type)
                        {
                            reason = $"{path}: declaration initializer type mismatch";
                            return false;
                        }
                        return Validate(declaration.Initializer, $"{path}.initializer", out reason);
                    }
                    reason = null;
                    return true;
                case SimdStraightLineAssign assign:
                    if (assign.Target.Type != assign.Value.Type)
                    {
                        reason = $"{path}: assignment type mismatch {assign.Target.Type} = {assign.Value.Type}";
                        return false;
                    }
                    if (!Validate(assign.Target, $"{path}.target", out reason)) return false;
                    return Validate(assign.Value, $"{path}.value", out reason);
                case SimdStraightLineExpressionStatement expression:
                    return Validate(expression.Expression, $"{path}.expression", out reason);
                case SimdStraightLineLoopContinue:
                    reason = null;
                    return true;
                case SimdStraightLineMaskedAssign masked:
                    if (!masked.Target.Type.IsVector || !masked.Mask.Type.IsMask
                        || masked.Value.Type != masked.Target.Type)
                    {
                        reason = $"{path}: masked store requires vector target, mask condition and same-typed vector value";
                        return false;
                    }
                    if (!Validate(masked.Target, $"{path}.target", out reason)) return false;
                    if (!Validate(masked.Mask, $"{path}.mask", out reason)) return false;
                    return Validate(masked.Value, $"{path}.value", out reason);
                case SimdStraightLineMaskedBlock block:
                    if (!block.Mask.Type.IsMask)
                    {
                        reason = $"{path}: masked block requires a mask expression";
                        return false;
                    }
                    if (!Validate(block.Mask, $"{path}.mask", out reason)) return false;
                    for (var i = 0; i < block.Body.Length; i++)
                        if (!Validate(block.Body[i], $"{path}.body[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineMaskAccumulate accumulate:
                    if (!accumulate.AddedMask.Type.IsMask)
                    {
                        reason = $"{path}: mask accumulation requires a mask expression";
                        return false;
                    }
                    return Validate(accumulate.AddedMask, $"{path}.added", out reason);
                case SimdStraightLineLaneRetire retire:
                    if (!retire.Lanes.Type.IsMask)
                    {
                        reason = $"{path}: lane retirement requires a lane mask";
                        return false;
                    }
                    return Validate(retire.Lanes, $"{path}.lanes", out reason);
                case SimdStraightLineLoopRetire loopRetire:
                    if (loopRetire.Kind is not ("continue" or "break") || !loopRetire.Lanes.Type.IsMask)
                    {
                        reason = $"{path}: loop retirement requires continue/break and a lane mask";
                        return false;
                    }
                    return Validate(loopRetire.Lanes, $"{path}.lanes", out reason);
                case SimdStraightLineMaskLoop loop:
                    if (!loop.Start.Type.IsVector || loop.Start.Type.Base != SimdStraightLineBaseKind.Int
                        || !loop.End.Type.IsVector || loop.End.Type.Base != SimdStraightLineBaseKind.Int || loop.Step == 0
                        || (loop.EntryMask != null && !loop.EntryMask.Type.IsMask))
                    {
                        reason = $"{path}: masked loop needs vector<int> bounds, non-zero step and mask entry";
                        return false;
                    }
                    if (!Validate(loop.Start, $"{path}.start", out reason)) return false;
                    if (!Validate(loop.End, $"{path}.end", out reason)) return false;
                    if (loop.EntryMask != null && !Validate(loop.EntryMask, $"{path}.entry", out reason)) return false;
                    for (var i = 0; i < loop.Body.Length; i++)
                        if (!Validate(loop.Body[i], $"{path}.body[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineUniformForLoop loop:
                    if (!loop.Initializer.Type.IsScalar || loop.Initializer.Type.Base != SimdStraightLineBaseKind.Int
                        || loop.Condition.Type.Base != SimdStraightLineBaseKind.Bool)
                    {
                        reason = $"{path}: uniform for-loop needs an int initializer and bool condition";
                        return false;
                    }
                    if (loop.UpdateOperand != null && !loop.UpdateOperand.Type.IsScalar)
                    {
                        reason = $"{path}: uniform for-loop update operand must be scalar";
                        return false;
                    }
                    if (!Validate(loop.Initializer, $"{path}.init", out reason)) return false;
                    if (!Validate(loop.Condition, $"{path}.condition", out reason)) return false;
                    if (loop.UpdateOperand != null && !Validate(loop.UpdateOperand, $"{path}.update", out reason)) return false;
                    for (var i = 0; i < loop.Body.Length; i++)
                        if (!Validate(loop.Body[i], $"{path}.body[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineIfElse branch:
                    if (!branch.Condition.Type.IsScalar || branch.Condition.Type.Base != SimdStraightLineBaseKind.Bool)
                    {
                        reason = $"{path}.condition: expected scalar bool, got {branch.Condition.Type}";
                        return false;
                    }
                    for (var i = 0; i < branch.WhenTrue.Length; i++)
                        if (!Validate(branch.WhenTrue[i], $"{path}.then[{i}]", out reason)) return false;
                    if (branch.WhenFalse != null)
                        for (var i = 0; i < branch.WhenFalse.Length; i++)
                            if (!Validate(branch.WhenFalse[i], $"{path}.else[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineMaskedLoop loop:
                    for (var i = 0; i < loop.Declarations.Length; i++)
                        if (!Validate(loop.Declarations[i], $"{path}.declaration[{i}]", out reason)) return false;
                    for (var i = 0; i < loop.Body.Length; i++)
                        if (!Validate(loop.Body[i], $"{path}.body[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineLaneLoop laneLoop:
                    if (!laneLoop.Mask.Type.IsMask)
                    {
                        reason = $"{path}.mask: expected mask, got {laneLoop.Mask.Type}";
                        return false;
                    }
                    if (!Validate(laneLoop.LaneCount, $"{path}.laneCount", out reason)) return false;
                    for (var i = 0; i < laneLoop.Body.Length; i++)
                        if (!Validate(laneLoop.Body[i], $"{path}.body[{i}]", out reason)) return false;
                    reason = null;
                    return true;
                default:
                    reason = $"{path}: unknown StraightLine statement";
                    return false;
            }
        }

        private static bool Validate(SimdStraightLineExpr expression, string path, out string? reason)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral or SimdStraightLineName:
                    reason = null;
                    return true;
                case SimdStraightLineUnary unary:
                    if (unary.Operand.Type != unary.Type)
                    {
                        reason = $"{path}: unary type mismatch {unary.Type} <- {unary.Operand.Type}";
                        return false;
                    }
                    return Validate(unary.Operand, $"{path}.operand", out reason);
                case SimdStraightLineBinary binary:
                    var expectedLane = binary.Left.Type.IsVector || binary.Right.Type.IsVector
                        ? SimdStraightLineLane.Vector : SimdStraightLineLane.Scalar;
                    var leftBase = binary.Left.Type.Base;
                    var rightBase = binary.Right.Type.Base;
                    var sameBase = leftBase == rightBase;
                    var pairScalarMix = binary.Operator is "AddExpression" or "SubtractExpression" or "MultiplyExpression" or "DivideExpression"
                        && ((leftBase == SimdStraightLineBaseKind.FloatPair && rightBase == SimdStraightLineBaseKind.Float && binary.Right.Type.IsScalar)
                            || (rightBase == SimdStraightLineBaseKind.FloatPair && leftBase == SimdStraightLineBaseKind.Float && binary.Left.Type.IsScalar)
                            || (leftBase == SimdStraightLineBaseKind.IntPair && rightBase == SimdStraightLineBaseKind.Int && binary.Right.Type.IsScalar)
                            || (leftBase == SimdStraightLineBaseKind.Int && binary.Left.Type.IsScalar && rightBase == SimdStraightLineBaseKind.IntPair)
                            || (binary.Operator == "MultiplyExpression" && leftBase == SimdStraightLineBaseKind.UIntPair
                                && rightBase == SimdStraightLineBaseKind.UInt && binary.Right.Type.IsScalar));
                    var resultBase = pairScalarMix
                        ? (leftBase == SimdStraightLineBaseKind.FloatPair || rightBase == SimdStraightLineBaseKind.FloatPair
                            ? SimdStraightLineBaseKind.FloatPair
                            : leftBase == SimdStraightLineBaseKind.UIntPair || rightBase == SimdStraightLineBaseKind.UIntPair
                                ? SimdStraightLineBaseKind.UIntPair : SimdStraightLineBaseKind.IntPair)
                        : leftBase;
                    var scalarBoolComparison = binary.Type.IsScalar && binary.Type.Base == SimdStraightLineBaseKind.Bool
                        && binary.Operator is "LessThanExpression" or "LessThanOrEqualExpression" or "GreaterThanExpression"
                            or "GreaterThanOrEqualExpression" or "EqualsExpression" or "NotEqualsExpression"
                        && binary.Left.Type.IsScalar && binary.Right.Type.IsScalar && sameBase;
                    if (scalarBoolComparison)
                    {
                        if (!Validate(binary.Left, $"{path}.left", out reason)) return false;
                        return Validate(binary.Right, $"{path}.right", out reason);
                    }
                    var unsignedShift = binary.Operator is "LeftShiftExpression" or "RightShiftExpression"
                        && binary.Left.Type.IsVector && leftBase == SimdStraightLineBaseKind.UInt
                        && binary.Right.Type.IsScalar && rightBase == SimdStraightLineBaseKind.Int;
                    var logicalMix = binary.Type.IsMask && binary.Operator is "LogicalAndExpression" or "LogicalOrExpression"
                        && IsMaskOrBool(binary.Left.Type) && IsMaskOrBool(binary.Right.Type);
                    if ((!sameBase && !pairScalarMix && !unsignedShift && !logicalMix)
                        || (!binary.Type.IsMask && binary.Type.Base != resultBase)
                        || (!binary.Type.IsMask && binary.Type.Lane != expectedLane))
                    {
                        reason = $"{path}: binary type mismatch {binary.Type} <- {binary.Left.Type}, {binary.Right.Type}";
                        return false;
                    }
                    if (!Validate(binary.Left, $"{path}.left", out reason)) return false;
                    return Validate(binary.Right, $"{path}.right", out reason);
                case SimdStraightLineConvert convert:
                    if (convert.Type.Base is SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair
                        && convert.Operand.Type.Base is SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair
                        && convert.Type.IsVector != convert.Operand.Type.IsVector)
                    {
                        reason = $"{path}: pair conversion must preserve vector lane shape";
                        return false;
                    }
                    return Validate(convert.Operand, $"{path}.operand", out reason);
                case SimdStraightLineSelect select:
                    if (!select.Mask.Type.IsMask || select.WhenTrue.Type != select.WhenFalse.Type
                        || select.WhenTrue.Type != select.Type)
                    {
                        reason = $"{path}: select type mismatch {select.Type}";
                        return false;
                    }
                    if (!Validate(select.Mask, $"{path}.mask", out reason)) return false;
                    if (!Validate(select.WhenTrue, $"{path}.whenTrue", out reason)) return false;
                    return Validate(select.WhenFalse, $"{path}.whenFalse", out reason);
                case SimdStraightLineElementAccess element:
                    if (!element.Type.IsVector || !element.Index.Type.IsVector
                        || element.Index.Type.Base != SimdStraightLineBaseKind.Int)
                    {
                        reason = $"{path}: element access needs a vector<int> index";
                        return false;
                    }
                    return Validate(element.Index, $"{path}.index", out reason);
                case SimdStraightLineLaneExtract lane:
                    var componentBase = lane.Vector.Type.Base == SimdStraightLineBaseKind.FloatPair ? SimdStraightLineBaseKind.Float
                        : lane.Vector.Type.Base == SimdStraightLineBaseKind.IntPair ? SimdStraightLineBaseKind.Int
                        : lane.Vector.Type.Base == SimdStraightLineBaseKind.UIntPair ? SimdStraightLineBaseKind.UInt
                        : SimdStraightLineBaseKind.Void;
                    if (!lane.Vector.Type.IsVector || componentBase == SimdStraightLineBaseKind.Void
                        || lane.Lane is not ("x" or "y") || lane.Type.Base != componentBase
                        || lane.Type.IsVector != lane.Vector.Type.IsVector)
                    {
                        reason = $"{path}: pair component extraction requires vector pair input and vector x/y component result";
                        return false;
                    }
                    return Validate(lane.Vector, $"{path}.vector", out reason);
                case SimdStraightLineTieredMathCall call:
                    if (call.Arguments.Length != 2 || !call.Type.IsVector
                        || call.Type.Base is not (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                    {
                        reason = $"{path}: tiered binary math requires vector float/double result and two arguments";
                        return false;
                    }
                    for (var argumentIndex = 0; argumentIndex < call.Arguments.Length; argumentIndex++)
                    {
                        if (call.Arguments[argumentIndex].Type != call.Type)
                        {
                            reason = $"{path}: tiered binary math arguments must match the result vector type";
                            return false;
                        }
                        if (!Validate(call.Arguments[argumentIndex], $"{path}.argument[{argumentIndex}]", out reason)) return false;
                    }
                    reason = null;
                    return true;
                case SimdStraightLineFunctionCall call:
                    if (call.Arguments.Length == 0 || !(call.Type.IsVector || call.Type.IsMask))
                    {
                        reason = $"{path}: function call needs explicit vector/mask result and at least one argument";
                        return false;
                    }
                    for (var argumentIndex = 0; argumentIndex < call.Arguments.Length; argumentIndex++)
                        if (!Validate(call.Arguments[argumentIndex], $"{path}.argument[{argumentIndex}]", out reason)) return false;
                    reason = null;
                    return true;
                case SimdStraightLineMathMinMax call:
                    if (!call.Type.IsVector || call.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)
                        || call.Left.Type != call.Type || call.Right.Type != call.Type)
                    {
                        reason = $"{path}: simd_min/max requires matching vector numeric operands";
                        return false;
                    }
                    if (!Validate(call.Left, $"{path}.left", out reason)) return false;
                    return Validate(call.Right, $"{path}.right", out reason);
                case SimdStraightLineScalarLoad load:
                    if (!load.Type.IsScalar || load.Type.Base is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double
                            or SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair or SimdStraightLineBaseKind.FloatPair)
                        || !load.Index.Type.IsScalar || load.Index.Type.Base != SimdStraightLineBaseKind.Int)
                    {
                        reason = $"{path}: scalar array load needs an int scalar index and scalar numeric result";
                        return false;
                    }
                    return Validate(load.Index, $"{path}.index", out reason);
                case SimdStraightLineMathCall call:
                    if (!call.Type.IsVector || call.Type.Base is not (SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)
                        || call.Argument.Type != call.Type)
                    {
                        reason = $"{path}: math call needs a vector float/double type matching its argument";
                        return false;
                    }
                    return Validate(call.Argument, $"{path}.argument", out reason);
                case SimdStraightLineBroadcast broadcast:
                    if (!broadcast.Type.IsVector || broadcast.Operand.Type.IsVector
                        || broadcast.Type.Base != broadcast.Operand.Type.Base)
                    {
                        reason = $"{path}: broadcast needs a scalar operand with the same base type";
                        return false;
                    }
                    return Validate(broadcast.Operand, $"{path}.operand", out reason);
                case SimdStraightLinePairConstruct construct:
                    var pairComponentBase = construct.Type.Base == SimdStraightLineBaseKind.FloatPair ? SimdStraightLineBaseKind.Float
                        : construct.Type.Base == SimdStraightLineBaseKind.IntPair ? SimdStraightLineBaseKind.Int
                        : construct.Type.Base == SimdStraightLineBaseKind.UIntPair ? SimdStraightLineBaseKind.UInt : SimdStraightLineBaseKind.Void;
                    if (!construct.Type.IsVector || pairComponentBase == SimdStraightLineBaseKind.Void
                        || !construct.X.Type.IsVector || !construct.Y.Type.IsVector
                        || construct.X.Type.Base != pairComponentBase || construct.Y.Type.Base != pairComponentBase)
                    {
                        reason = $"{path}: pair construct requires a vector pair and matching vector components";
                        return false;
                    }
                    if (!Validate(construct.X, $"{path}.x", out reason)) return false;
                    return Validate(construct.Y, $"{path}.y", out reason);
                case SimdStraightLineGather gather:
                    if (!gather.Type.IsVector || !gather.Index.Type.IsVector || gather.Type.Base != gather.LaneType.Base)
                    {
                        reason = $"{path}: gather must read a vector with a vector index of the same base type";
                        return false;
                    }
                    if (gather.ActiveMask != null)
                    {
                        if (!gather.ActiveMask.Type.IsMask)
                        {
                            reason = $"{path}: gather active mask must be a lane mask";
                            return false;
                        }
                        if (!Validate(gather.ActiveMask, $"{path}.activeMask", out reason)) return false;
                    }
                    return Validate(gather.Index, $"{path}.index", out reason);
                default:
                    reason = $"{path}: unknown StraightLine expression";
                    return false;
            }
        }
    }
}
