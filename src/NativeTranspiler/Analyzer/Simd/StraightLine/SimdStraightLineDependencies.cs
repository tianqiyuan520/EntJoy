using System.Collections.Generic;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>Rejects cross-index dependencies on a written collection before StraightLine lowers a method to C++.</summary>
    internal static class SimdStraightLineDependencies
    {
        private readonly struct ArrayAccess
        {
            public ArrayAccess(SimdStraightLineCollection collection, SimdStraightLineExpr index, bool isVector)
            {
                Collection = collection;
                Index = index;
                IsVector = isVector;
            }

            public SimdStraightLineCollection Collection { get; }
            public SimdStraightLineExpr Index { get; }
            public bool IsVector { get; }
        }

        public static bool TryValidate(SimdStraightLineStmt[] body, out string? reason)
        {
            var reads = new List<ArrayAccess>();
            var writes = new List<ArrayAccess>();
            if (!CollectStatements(body, reads, writes))
            {
                reason = "dependency analysis rejected an unknown StraightLine node";
                return false;
            }

            for (int i = 0; i < writes.Count; i++)
            {
                var write = writes[i];
                for (int j = 0; j < reads.Count; j++)
                {
                    var read = reads[j];
                    if (!read.Collection.Equals(write.Collection)) continue;
                    if (!read.IsVector || !IsSafeReadWrite(read.Index, write.Index))
                    {
                        reason = $"cross-index read/write dependency on {write.Collection.Emitted} requires scalar execution";
                        return false;
                    }
                }
            }

            reason = null;
            return true;
        }

        private static bool CollectStatements(IEnumerable<SimdStraightLineStmt> statements,
            List<ArrayAccess> reads, List<ArrayAccess> writes)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case SimdStraightLineBlock block:
                        if (!CollectStatements(block.Statements, reads, writes)) return false;
                        break;
                    case SimdStraightLineDeclaration declaration:
                        if (declaration.Initializer != null && !CollectExpression(declaration.Initializer, reads, writes)) return false;
                        break;
                    case SimdStraightLineAssign assignment:
                        if (!CollectAssignmentTarget(assignment.Target, reads, writes)) return false;
                        if (!CollectExpression(assignment.Value, reads, writes)) return false;
                        break;
                    case SimdStraightLineExpressionStatement expressionStatement:
                        if (!CollectExpression(expressionStatement.Expression, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedAssign masked:
                        if (!CollectAssignmentTarget(masked.Target, reads, writes)) return false;
                        if (!CollectExpression(masked.Mask, reads, writes)
                            || !CollectExpression(masked.Value, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedBlock block:
                        if (!CollectExpression(block.Mask, reads, writes) || !CollectStatements(block.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskAccumulate accumulate:
                        if (!CollectExpression(accumulate.AddedMask, reads, writes)) return false;
                        break;
                    case SimdStraightLineLaneRetire retire:
                        if (!CollectExpression(retire.Lanes, reads, writes)) return false;
                        break;
                    case SimdStraightLineLoopRetire retire:
                        if (!CollectExpression(retire.Lanes, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskLoop loop:
                        if (!CollectExpression(loop.Start, reads, writes) || !CollectExpression(loop.End, reads, writes)) return false;
                        if (loop.EntryMask != null && !CollectExpression(loop.EntryMask, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineUniformForLoop loop:
                        if (!CollectExpression(loop.Initializer, reads, writes) || !CollectExpression(loop.Condition, reads, writes)) return false;
                        if (loop.UpdateOperand != null && !CollectExpression(loop.UpdateOperand, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineIfElse branch:
                        if (!CollectExpression(branch.Condition, reads, writes)) return false;
                        if (!CollectStatements(branch.WhenTrue, reads, writes)) return false;
                        if (branch.WhenFalse != null && !CollectStatements(branch.WhenFalse, reads, writes)) return false;
                        break;
                    case SimdStraightLineMaskedLoop loop:
                        foreach (var declaration in loop.Declarations)
                            if (declaration.Initializer != null && !CollectExpression(declaration.Initializer, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineLaneLoop loop:
                        if (!CollectExpression(loop.LaneCount, reads, writes) || !CollectExpression(loop.Mask, reads, writes)) return false;
                        if (!CollectStatements(loop.Body, reads, writes)) return false;
                        break;
                    case SimdStraightLineLoopContinue:
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool CollectAssignmentTarget(SimdStraightLineExpr target, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            if (target is SimdStraightLineElementAccess element)
            {
                writes.Add(new ArrayAccess(element.Collection, element.Index, element.Type.IsVector));
                return CollectExpression(element.Index, reads, writes);
            }
            return CollectExpression(target, reads, writes);
        }

        private static bool CollectExpression(SimdStraightLineExpr expression, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral or SimdStraightLineName:
                    return true;
                case SimdStraightLineUnary unary:
                    return CollectExpression(unary.Operand, reads, writes);
                case SimdStraightLineBinary binary:
                    return CollectExpression(binary.Left, reads, writes) && CollectExpression(binary.Right, reads, writes);
                case SimdStraightLineConvert convert:
                    return CollectExpression(convert.Operand, reads, writes);
                case SimdStraightLineTieredMathCall call:
                    return CollectExpressions(call.Arguments, reads, writes);
                case SimdStraightLinePairConstruct construct:
                    return CollectExpression(construct.X, reads, writes) && CollectExpression(construct.Y, reads, writes);
                case SimdStraightLineGather gather:
                    reads.Add(new ArrayAccess(gather.Collection, gather.Index, true));
                    return CollectExpression(gather.Index, reads, writes)
                        && (gather.ActiveMask == null || CollectExpression(gather.ActiveMask, reads, writes));
                case SimdStraightLineSelect select:
                    return CollectExpression(select.Mask, reads, writes)
                        && CollectExpression(select.WhenTrue, reads, writes)
                        && CollectExpression(select.WhenFalse, reads, writes);
                case SimdStraightLineElementAccess element:
                    reads.Add(new ArrayAccess(element.Collection, element.Index, element.Type.IsVector));
                    return CollectExpression(element.Index, reads, writes);
                case SimdStraightLineBroadcast broadcast:
                    return CollectExpression(broadcast.Operand, reads, writes);
                case SimdStraightLineMathMinMax minMax:
                    return CollectExpression(minMax.Left, reads, writes) && CollectExpression(minMax.Right, reads, writes);
                case SimdStraightLineScalarLoad load:
                    reads.Add(new ArrayAccess(load.Collection, load.Index, false));
                    return CollectExpression(load.Index, reads, writes);
                case SimdStraightLineMathCall call:
                    return CollectExpression(call.Argument, reads, writes);
                case SimdStraightLineFunctionCall call:
                    return CollectExpressions(call.Arguments, reads, writes);
                case SimdStraightLineLaneExtract extract:
                    return CollectExpression(extract.Vector, reads, writes);
                default:
                    return false;
            }
        }

        private static bool CollectExpressions(SimdStraightLineExpr[] expressions, List<ArrayAccess> reads,
            List<ArrayAccess> writes)
        {
            foreach (var expression in expressions)
                if (!CollectExpression(expression, reads, writes)) return false;
            return true;
        }

        private static bool IsSafeReadWrite(SimdStraightLineExpr read, SimdStraightLineExpr write)
        {
            if (SameIndex(read, write)) return true;
            if (!TryAffine(read, out var readVariable, out var readSlope, out var readOffset)
                || !TryAffine(write, out var writeVariable, out var writeSlope, out var writeOffset)) return false;
            if (readVariable == null || writeVariable == null || readVariable != writeVariable) return false;
            if (readSlope == 0 || readSlope != writeSlope) return false;
            if (readOffset == writeOffset) return true;
            long stride = readSlope < 0 ? -readSlope : readSlope;
            long left = ((readOffset % stride) + stride) % stride;
            long right = ((writeOffset % stride) + stride) % stride;
            return left != right;
        }

        private static bool TryAffine(SimdStraightLineExpr expression, out string? variable, out long slope, out long offset)
        {
            variable = null;
            slope = 0;
            offset = 0;
            switch (expression)
            {
                case SimdStraightLineLiteral { NumericValue: int value }:
                    variable = null;
                    slope = 0;
                    offset = value;
                    return true;
                case SimdStraightLineName { Type.Base: SimdStraightLineBaseKind.Int, Type.IsVector: true } name:
                    variable = name.Name;
                    slope = 1;
                    offset = 0;
                    return true;
                case SimdStraightLineConvert convert:
                    return TryAffine(convert.Operand, out variable, out slope, out offset);
                case SimdStraightLineUnary unary when unary.Operator == "UnaryMinusExpression":
                    if (!TryAffine(unary.Operand, out variable, out slope, out offset)) return false;
                    slope = -slope;
                    offset = -offset;
                    return true;
                case SimdStraightLineBinary binary:
                    if (!TryAffine(binary.Right, out var rightVariable, out var rightSlope, out var rightOffset)) return false;
                    if (!TryAffine(binary.Left, out var leftVariable, out var leftSlope, out var leftOffset)) return false;
                    if (binary.Operator == "MultiplyExpression")
                    {
                        if (leftSlope == 0)
                        {
                            variable = rightVariable;
                            slope = rightSlope * leftOffset;
                            offset = rightOffset * leftOffset;
                            return true;
                        }
                        if (rightSlope == 0)
                        {
                            variable = leftVariable;
                            slope = leftSlope * rightOffset;
                            offset = leftOffset * rightOffset;
                            return true;
                        }
                        variable = null; slope = 0; offset = 0;
                        return false;
                    }
                    if (binary.Operator is not ("AddExpression" or "SubtractExpression")) break;
                    if (leftVariable != null && rightVariable != null && leftVariable != rightVariable) break;
                    variable = leftVariable ?? rightVariable;
                    bool subtract = binary.Operator == "SubtractExpression";
                    slope = leftSlope + (subtract ? -rightSlope : rightSlope);
                    offset = leftOffset + (subtract ? -rightOffset : rightOffset);
                    return true;
            }
            return false;
        }

        private static bool SameIndex(SimdStraightLineExpr left, SimdStraightLineExpr right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left.Type != right.Type) return false;
            return (left, right) switch
            {
                (SimdStraightLineLiteral l, SimdStraightLineLiteral r) => l.Text == r.Text,
                (SimdStraightLineName l, SimdStraightLineName r) => l.Name == r.Name,
                (SimdStraightLineUnary l, SimdStraightLineUnary r) => l.Operator == r.Operator && SameIndex(l.Operand, r.Operand),
                (SimdStraightLineBinary l, SimdStraightLineBinary r) => l.Operator == r.Operator
                    && SameIndex(l.Left, r.Left) && SameIndex(l.Right, r.Right),
                (SimdStraightLineConvert l, SimdStraightLineConvert r) => SameIndex(l.Operand, r.Operand),
                _ => false
            };
        }
    }
}
