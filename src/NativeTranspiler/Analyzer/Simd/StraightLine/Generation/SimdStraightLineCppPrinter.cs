using System;
using System.Text;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>Prints a validated StraightLine method body. No textual post-processing of the result is allowed.</summary>
    internal sealed class SimdStraightLineCppPrinter
    {
        private readonly StringBuilder _text = new();
        private int _indent;

        private string? _initialFinishedMask;
        private int _storeValueCounter;
        private string _indexName = "index";

        public string Print(SimdStraightLineMethod method, string? initialFinishedMask = null)
        {
            _initialFinishedMask = initialFinishedMask;
            _indexName = method.IndexName;
            _storeValueCounter = 0;
            _text.Clear();
            _indent = 0;
            Line(_initialFinishedMask == null
                ? "simd_mask __autosimd_finished_lanes = simd_mask::from_bool(false);"
                : $"simd_mask __autosimd_finished_lanes = {_initialFinishedMask};");
            foreach (var statement in method.Body) PrintStatement(statement);
            return _text.ToString();
        }

        private void PrintStatement(SimdStraightLineStmt statement)
        {
            switch (statement)
            {
                case SimdStraightLineBlock block:
                    if (block.Annotation != null) Line("// " + block.Annotation);
                    if (block.IsScope)
                    {
                        Line("{");
                        _indent++;
                        foreach (var child in block.Statements) PrintStatement(child);
                        _indent--;
                        Line("}");
                    }
                    else
                        foreach (var child in block.Statements) PrintStatement(child);
                    return;
                case SimdStraightLineDeclaration declaration:
                    if (declaration.Initializer == null) throw new InvalidOperationException("StraightLine declaration without initializer");
                    Line($"{TypeName(declaration.Type)} {declaration.Name} = {Expression(declaration.Initializer)};");
                    return;
                case SimdStraightLineAssign { Target: SimdStraightLineElementAccess element } assignment when element.Type.IsVector:
                    PrintVectorStore(element, assignment.Value);
                    return;
                case SimdStraightLineAssign assignment:
                    Line($"{Expression(assignment.Target)} = {Expression(assignment.Value)};");
                    return;
                case SimdStraightLineMaskedAssign masked:
                    PrintMaskedStore(masked.Target, masked.Mask, masked.Value);
                    return;
                case SimdStraightLineMaskedBlock maskedBlock:
                    Line("{");
                    _indent++;
                    Line($"simd_mask __autosimd_entry = {Expression(maskedBlock.Mask)};");
                    Line("if (__autosimd_entry.any_true())");
                    Line("{");
                    _indent++;
                    foreach (var child in maskedBlock.Body) PrintStatement(child);
                    _indent--;
                    Line("}");
                    _indent--;
                    Line("}");
                    return;
                case SimdStraightLineMaskAccumulate accumulate:
                    Line($"{accumulate.MaskName} = {accumulate.MaskName} | {Expression(accumulate.AddedMask)};");
                    return;
                case SimdStraightLineLaneRetire retire:
                    Line($"__autosimd_finished_lanes = __autosimd_finished_lanes | {Expression(retire.Lanes)};");
                    if (retire.UpdateLoopLanes)
                    {
                        var keptLanes = new SimdStraightLineUnary(SimdStraightLineType.Mask,
                            "BitwiseNotExpression", retire.Lanes);
                        foreach (var loopMask in new[] { "__autosimd_active", "__autosimd_lanes" })
                        {
                            var narrowed = new SimdStraightLineBinary(SimdStraightLineType.Mask,
                                "BitwiseAndExpression",
                                new SimdStraightLineName(SimdStraightLineType.Mask, loopMask), keptLanes);
                            Line($"{loopMask} = {Expression(narrowed)};");
                        }
                    }
                    return;
                case SimdStraightLineLoopRetire loopRetire:
                    {
                        string lanes = $"__autosimd_control_{_storeValueCounter++}";
                        Line($"simd_mask {lanes} = {Expression(loopRetire.Lanes)};");
                        Line($"__autosimd_skipped = __autosimd_skipped | {lanes};");
                        Line($"__autosimd_lanes = __autosimd_lanes & ~{lanes};");
                        if (loopRetire.Kind == "break")
                            Line($"__autosimd_active = __autosimd_active & ~{lanes};");
                        return;
                    }
                case SimdStraightLineMaskLoop loop:
                    // Own scope keeps the fixed lane-loop helper names reusable across sequential loops.
                    Line("{");
                    _indent++;
                    Line($"// SIMD mask-loop: step {loop.Step}");
                    Line($"simd_value<int> {loop.CounterName} = {Expression(loop.Start)};");
                    Line($"simd_value<int> {loop.EndName} = {Expression(loop.End)};");
                    Line($"simd_mask __autosimd_active = ({(loop.EntryMask != null ? Expression(loop.EntryMask) : "simd_mask::all_true()")}) & ~__autosimd_finished_lanes;");
                    Line("while (true)");
                    Line("{");
                    _indent++;
                    Line("simd_mask __autosimd_skipped = {};");
                    Line("__autosimd_active = __autosimd_active & ~__autosimd_finished_lanes;");
                    Line($"{loop.EndName} = {Expression(loop.End)};");
                    Line($"__autosimd_active = __autosimd_active & ({loop.CounterName} {loop.Comparison} {loop.EndName});");
                    Line("if (!__autosimd_active.any_true()) break;");
                    Line("simd_mask __autosimd_lanes = __autosimd_active;");
                    foreach (var child in loop.Body) PrintStatement(child);
                    Line($"{loop.CounterName} = {loop.CounterName} + {loop.Step};");
                    _indent--;
                    Line("}");
                    _indent--;
                    Line("}");
                    return;
                case SimdStraightLineUniformForLoop loop:
                    var update = loop.UpdateOperator is "++" or "--"
                        ? loop.UpdateOperator + loop.Counter
                        : $"{loop.Counter} {loop.UpdateOperator} {Expression(loop.UpdateOperand!)}";
                    Line($"for (int {loop.Counter} = {Expression(loop.Initializer)}; {Expression(loop.Condition)}; {update})");
                    PrintBlock(loop.Body);
                    return;
                case SimdStraightLineIfElse branch:
                    Line($"if ({Expression(branch.Condition)})");
                    PrintBlock(branch.WhenTrue);
                    if (branch.WhenFalse != null)
                    {
                        Line("else");
                        PrintBlock(branch.WhenFalse);
                    }
                    return;
                case SimdStraightLineLoopContinue:
                    Line("continue;");
                    return;
                default:
                    throw new InvalidOperationException("StraightLine printer: unsupported statement " + statement.GetType().Name);
            }
        }

        private void PrintMaskedStore(SimdStraightLineElementAccess element, SimdStraightLineExpr mask, SimdStraightLineExpr value)
        {
            value = MaterializeStoreValue(value);
            Line("for (int __l = 0; __l < g_simdWidthInt; ++__l)");
            Line("{");
            _indent++;
            if (_initialFinishedMask == null)
                Line($"if (!({Expression(mask)}).test(__l)) continue;");
            else
                Line($"if (!(({Expression(mask)}) & ~__autosimd_finished_lanes).test(__l)) continue;");
            Line($"{element.Collection}[{Expression(element.Index)}.lane(__l)] = {LaneValue(value)};");
            _indent--;
            Line("}");
        }

        // A vector-valued store RHS is evaluated once per full-width vector; reading .lane(__l)
        // from the temporary must not repeat gathers or vector math for every lane.
        private SimdStraightLineExpr MaterializeStoreValue(SimdStraightLineExpr value)
        {
            if (value is SimdStraightLineName or SimdStraightLineLiteral or SimdStraightLineGather) return value;
            string name = "__autosimd_store_value_" + _storeValueCounter++;
            Line($"{TypeName(value.Type)} {name} = {Expression(value)};");
            return new SimdStraightLineName(value.Type, name);
        }

        private string LaneValue(SimdStraightLineExpr value)
        {
            if (value is SimdStraightLineGather gather)
                return $"{gather.Collection}[{Expression(gather.Index)}.lane(__l)]";
            if (value.Type.IsVector && value.Type.Base is (SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair or SimdStraightLineBaseKind.FloatPair))
            {
                var pairName = value.Type.Base == SimdStraightLineBaseKind.FloatPair ? "float2"
                    : value.Type.Base == SimdStraightLineBaseKind.UIntPair ? "uint2" : "int2";
                var x = $"{Expression(value)}.x.lane(__l)";
                var y = $"{Expression(value)}.y.lane(__l)";
                if (value.Type.Base == SimdStraightLineBaseKind.UIntPair)
                {
                    x = $"static_cast<unsigned int>({x})";
                    y = $"static_cast<unsigned int>({y})";
                }
                return $"EntJoy::Mathematics::{pairName}({x}, {y})";
            }
            return Expression(value) + ".lane(__l)";
        }

        private void PrintBlock(SimdStraightLineStmt[] statements)
        {
            Line("{");
            _indent++;
            foreach (var statement in statements) PrintStatement(statement);
            _indent--;
            Line("}");
        }

        private void PrintVectorStore(SimdStraightLineElementAccess element, SimdStraightLineExpr value)
        {
            // The batch index names the contiguous full-width range starting at si. Value types
            // with a native pointer store write all lanes at once; gather lanes keep the scalar load path.
            if (_initialFinishedMask == null && element.Index is SimdStraightLineName
                && ((SimdStraightLineName)element.Index).Name == _indexName)
            {
                if (value is SimdStraightLineBroadcast
                    || (value is not SimdStraightLineGather && value.Type.IsVector
                        && value.Type.Base is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Double))
                {
                    Line($"{Expression(value)}.store({element.Collection.Emitted} + autosimdOffset);");
                    return;
                }
            }
            value = MaterializeStoreValue(value);
            Line("for (int __l = 0; __l < g_simdWidthInt; ++__l)");
            Line("{");
            _indent++;
            Line(_initialFinishedMask == null
                ? "if (!(simd_mask::all_true()).test(__l)) continue;"
                : "if (!((~__autosimd_finished_lanes)).test(__l)) continue;");
            Line($"{element.Collection}[{Expression(element.Index)}.lane(__l)] = {LaneValue(value)};");
            _indent--;
            Line("}");
        }

        private string Expression(SimdStraightLineExpr expression)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral literal: return literal.Text;
                case SimdStraightLineName name: return name.Name;
                case SimdStraightLineUnary unary:
                    if (unary.Operator == "LogicalNotExpression" && unary.Operand.Type.IsMask)
                        return "~" + Expression(unary.Operand);
                    if (unary.Operator == "BitwiseNotExpression" && unary.Operand.Type.IsVector
                        && unary.Operand.Type.Base is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt)
                        return $"({Expression(unary.Operand)} ^ simd_value<int>::broadcast(-1))";
                    return unary.Operator switch
                    {
                        "LogicalNotExpression" => "!" + Expression(unary.Operand),
                        "BitwiseNotExpression" => "~" + Expression(unary.Operand),
                        "UnaryMinusExpression" => "-" + Expression(unary.Operand),
                        _ => throw new InvalidOperationException("StraightLine printer: unsupported unary " + unary.Operator)
                    };
                case SimdStraightLinePairConstruct construct:
                    return $"{TypeName(construct.Type)}{{ {Expression(construct.X)}, {Expression(construct.Y)} }}";
                case SimdStraightLineBinary binary:
                    if (binary.Type.IsVector && (binary.Type.Base == SimdStraightLineBaseKind.UInt
                        || binary.Type.Base == SimdStraightLineBaseKind.UIntPair))
                    {
                        string? unsignedBinary = binary.Operator switch
                        {
                            "DivideExpression" => "simd_div_u32",
                            "ModuloExpression" => "simd_mod_u32",
                            "RightShiftExpression" => "simd_shr_u32",
                            _ => null
                        };
                        if (unsignedBinary != null)
                            return $"{unsignedBinary}({Expression(binary.Left)}, {Expression(binary.Right)})";
                    }
                    if (binary.Type.IsMask && binary.Operator is "LogicalAndExpression" or "LogicalOrExpression")
                    {
                        var logicalLeft = binary.Left.Type.IsScalar ? $"simd_mask::from_bool({Expression(binary.Left)})" : Expression(binary.Left);
                        var logicalRight = binary.Right.Type.IsScalar ? $"simd_mask::from_bool({Expression(binary.Right)})" : Expression(binary.Right);
                        return $"({logicalLeft} {(binary.Operator == "LogicalAndExpression" ? "&" : "|")} {logicalRight})";
                    }
                    if (binary.Type.IsMask && binary.Left.Type.Base == SimdStraightLineBaseKind.UInt
                        && binary.Right.Type.Base == SimdStraightLineBaseKind.UInt
                        && (binary.Left.Type.IsVector || binary.Right.Type.IsVector))
                    {
                        string? unsignedHelper = binary.Operator switch
                        {
                            "LessThanExpression" => "simd_lt_u32",
                            "LessThanOrEqualExpression" => "simd_le_u32",
                            "GreaterThanExpression" => "simd_gt_u32",
                            "GreaterThanOrEqualExpression" => "simd_ge_u32",
                            _ => null
                        };
                        if (unsignedHelper != null)
                        {
                            var unsignedLeft = binary.Left.Type.IsVector ? Expression(binary.Left)
                                : $"simd_value<int>::broadcast(static_cast<int>({Expression(binary.Left)}))";
                            var unsignedRight = binary.Right.Type.IsVector ? Expression(binary.Right)
                                : $"simd_value<int>::broadcast(static_cast<int>({Expression(binary.Right)}))";
                            return $"{unsignedHelper}({unsignedLeft}, {unsignedRight})";
                        }
                    }
                    string opText = binary.Operator switch
                    {
                        "LogicalAndExpression" when binary.Type.IsMask => "&",
                        "LogicalOrExpression" when binary.Type.IsMask => "|",
                        _ => Operator(binary.Operator)
                    };
                    return "(" + Expression(binary.Left) + " " + opText + " " + Expression(binary.Right) + ")";
                case SimdStraightLineMathMinMax call:
                    return $"{call.Function}({Expression(call.Left)}, {Expression(call.Right)})";
                case SimdStraightLineScalarLoad load:
                    return $"{load.Collection}[{Expression(load.Index)}]";
                case SimdStraightLineMathCall call:
                    if (call.Type.IsVector && call.Type.Base == SimdStraightLineBaseKind.Double)
                        return $"{TypeName(call.Type)}{{ {call.Callee}({Expression(call.Argument)}.v.lower), {call.Callee}({Expression(call.Argument)}.v.high()) }}";
                    return $"{TypeName(call.Type)}{{ {call.Callee}({Expression(call.Argument)}.v) }}";
                case SimdStraightLineTieredMathCall call:
                    if (call.Type.IsVector && call.Type.Base == SimdStraightLineBaseKind.Double)
                    {
                        var paired = $"n_{call.Function}_pd";
                        var left = Expression(call.Arguments[0]);
                        var right = Expression(call.Arguments[1]);
                        return $"{TypeName(call.Type)}{{ {paired}({left}.v.lower, {right}.v.lower), {paired}({left}.v.high(), {right}.v.high()) }}";
                    }
                    return $"{TypeName(call.Type)}{{ EntJoy::Mathematics::Simd::{call.Tier}::{call.Function}({string.Join(", ", System.Array.ConvertAll(call.Arguments, argument => Expression(argument) + ".v"))}) }}";
                case SimdStraightLineFunctionCall call:
                    return $"{call.Function}({string.Join(", ", System.Array.ConvertAll(call.Arguments, Expression))})";
                case SimdStraightLineLaneExtract extract:
                    return $"{Expression(extract.Vector)}.{extract.Lane}";
                case SimdStraightLineBroadcast broadcast:
                    return TypeName(broadcast.Type) + "::broadcast(" + Expression(broadcast.Operand) + ")";
                case SimdStraightLineConvert convert:
                    if (convert.Type.IsVector && convert.Type.Base is (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt)
                        && convert.Operand.Type.IsVector && convert.Operand.Type.Base is (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt))
                        return Expression(convert.Operand);
                    if (convert.Type.IsVector && convert.Type.Base is SimdStraightLineBaseKind.IntPair or SimdStraightLineBaseKind.UIntPair or SimdStraightLineBaseKind.FloatPair)
                        return $"simd_value<{TypeName(new SimdStraightLineType(convert.Type.Base, SimdStraightLineLane.Scalar))}>::convert({Expression(convert.Operand)})";
                    if (convert.Type.IsVector && convert.Operand.Type.IsVector)
                    {
                        var numericOperand = Expression(convert.Operand);
                        return (convert.Type.Base, convert.Operand.Type.Base) switch
                        {
                            (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Int) => $"simd_value<double>::from_int<int>({numericOperand})",
                            (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.UInt) => $"simd_value<double>::from_int<uint>({numericOperand})",
                            (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Float) => $"simd_value<double>::from_float({numericOperand})",
                            (SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Double) => $"{numericOperand}.to_float()",
                            (SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Int) => $"simd_value<float>({numericOperand})",
                            (SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Float) => $"simd_value<int>::convert({numericOperand})",
                            (SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Double) => $"{numericOperand}.to_int<int>()",
                            (SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Double) => $"{numericOperand}.to_int<uint>()",
                            _ => throw new InvalidOperationException(
                                $"StraightLine printer: unsupported numeric conversion {convert.Operand.Type} to {convert.Type}")
                        };
                    }
                    return $"static_cast<{TypeName(convert.Type)}>({Expression(convert.Operand)})";
                case SimdStraightLineElementAccess element:
                    return $"{element.Collection}[{Expression(element.Index)}]";
                case SimdStraightLineGather gather:
                    // A full-width slice of the batch index is a contiguous vector load, not a per-lane gather.
                    if (_initialFinishedMask == null && gather.ActiveMask == null
                && gather.Index is SimdStraightLineName
                && ((SimdStraightLineName)gather.Index).Name == _indexName
                        && gather.Type.Base is SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.Double)
                return $"simd_value<{TypeName(new SimdStraightLineType(gather.Type.Base, SimdStraightLineLane.Scalar))}>::load({gather.Collection.Emitted} + autosimdOffset)";
                    var gatherIndex = Expression(gather.Index);
                    if (gather.ActiveMask != null)
                    {
                        var active = Expression(gather.ActiveMask);
                        if (gather.Type.Base == SimdStraightLineBaseKind.UIntPair)
                            return $"simd_value<EntJoy::Mathematics::int2>::gather(reinterpret_cast<const EntJoy::Mathematics::int2*>({gather.Collection}), {gatherIndex}, {active})";
                        if (gather.Type.Base is SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair)
                            return $"{TypeName(gather.Type)}::gather({gather.Collection}, {gatherIndex}, {active})";
                        if (gather.Type.Base == SimdStraightLineBaseKind.Float)
                            return $"simd_value<float>::gather({gather.Collection}, {gatherIndex}.v, {active})";
                        if (gather.Type.Base == SimdStraightLineBaseKind.Double)
                            return $"simd_value<double>::gather({gather.Collection}, {gatherIndex}, {active})";
                        return $"simd_value<int>::gather({gather.Collection}, {gatherIndex}, {active})";
                    }
                    if (gather.Type.Base == SimdStraightLineBaseKind.UIntPair)
                        return $"simd_value<EntJoy::Mathematics::int2>::gather(reinterpret_cast<const EntJoy::Mathematics::int2*>({gather.Collection}), {gatherIndex})";
                    if (gather.Type.Base is SimdStraightLineBaseKind.FloatPair or SimdStraightLineBaseKind.IntPair)
                        return $"{TypeName(gather.Type)}::gather({gather.Collection}, {gatherIndex})";
                    if (gather.Type.Base == SimdStraightLineBaseKind.Float)
                        return $"simd_value<float>::gathf({gather.Collection}, {gatherIndex}.v)";
                    if (gather.Type.Base == SimdStraightLineBaseKind.Double)
                        return $"simd_value<double>::gather({gather.Collection}, {gatherIndex}, simd_mask::all_true())";
                    return $"simd_value<int>::gather({gather.Collection}, {gatherIndex})";
                case SimdStraightLineSelect select:
                    if (!select.Mask.Type.IsMask)
                        return $"({Expression(select.Mask)} ? {Expression(select.WhenTrue)} : {Expression(select.WhenFalse)})";
                    if (select.Type.IsMask)
                        return $"((({Expression(select.Mask)} & {Expression(select.WhenTrue)}) | (~({Expression(select.Mask)}) & {Expression(select.WhenFalse)})))";
                    return $"blend({Expression(select.WhenFalse)}, {Expression(select.WhenTrue)}, {Expression(select.Mask)})";
                default:
                    throw new InvalidOperationException("StraightLine printer: unsupported expression " + expression.GetType().Name);
            }
        }

        private static string Operator(string operatorName) => operatorName switch
        {
            "AddExpression" => "+",
            "SubtractExpression" => "-",
            "MultiplyExpression" => "*",
            "DivideExpression" => "/",
            "ModuloExpression" => "%",
            "BitwiseAndExpression" => "&",
            "BitwiseOrExpression" => "|",
            "ExclusiveOrExpression" => "^",
            "LeftShiftExpression" => "<<",
            "RightShiftExpression" => ">>",
            "LessThanExpression" => "<",
            "LessThanOrEqualExpression" => "<=",
            "GreaterThanExpression" => ">",
            "GreaterThanOrEqualExpression" => ">=",
            "EqualsExpression" => "==",
            "NotEqualsExpression" => "!=",
            "LogicalAndExpression" => "&&",
            "LogicalOrExpression" => "||",
            _ => throw new InvalidOperationException("StraightLine printer: unsupported operator " + operatorName)
        };

        private static string TypeName(SimdStraightLineType type) => type.Lane switch
        {
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.Int => "simd_value<int>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.UInt => "simd_value<int>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.Float => "simd_value<float>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.Double => "simd_value<double>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.FloatPair => "simd_value<EntJoy::Mathematics::float2>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.IntPair => "simd_value<EntJoy::Mathematics::int2>",
            SimdStraightLineLane.Vector when type.Base == SimdStraightLineBaseKind.UIntPair => "simd_value<EntJoy::Mathematics::int2>",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.Double => "double",
            SimdStraightLineLane.MaskedLane when type.Base == SimdStraightLineBaseKind.FloatPair => "simd_value<EntJoy::Mathematics::float2>",
            SimdStraightLineLane.MaskedLane when type.Base == SimdStraightLineBaseKind.IntPair => "simd_value<EntJoy::Mathematics::int2>",
            SimdStraightLineLane.MaskedLane when type.Base == SimdStraightLineBaseKind.UIntPair => "simd_value<EntJoy::Mathematics::uint2>",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.FloatPair => "EntJoy::Mathematics::float2",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.IntPair => "EntJoy::Mathematics::int2",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.UIntPair => "EntJoy::Mathematics::uint2",
            SimdStraightLineLane.Mask => "simd_mask",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.Int => "int",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.UInt => "unsigned int",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.Float => "float",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.Bool => "bool",
            SimdStraightLineLane.Scalar when type.Base == SimdStraightLineBaseKind.Void => "void",
            _ => throw new InvalidOperationException("StraightLine printer: unsupported type " + type)
        };

        private void Line(string text)
        {
            _text.Append(' ', _indent * 4);
            _text.Append(text);
            _text.Append('\n');
        }
    }
}
