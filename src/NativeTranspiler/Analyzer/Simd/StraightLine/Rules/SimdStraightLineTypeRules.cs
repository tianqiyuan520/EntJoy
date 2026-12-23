using System;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>StraightLine 的类型名、显式数值转换与隐式提升规则；不持有分析或发射状态。</summary>
    internal static class SimdStraightLineTypeRules
    {
        internal static SimdStraightLineBaseKind? DeclaredBase(string declared)
        {
            if (declared == "int") return SimdStraightLineBaseKind.Int;
            if (declared == "uint") return SimdStraightLineBaseKind.UInt;
            if (declared == "float") return SimdStraightLineBaseKind.Float;
            if (declared == "double") return SimdStraightLineBaseKind.Double;
            if (declared == "bool") return SimdStraightLineBaseKind.Bool;
            if (TryPairBase(declared, out var pairBase)) return pairBase;
            return null;
        }

        internal static bool TryConvertLiteral(SimdStraightLineLiteral literal,
            SimdStraightLineBaseKind target, out SimdStraightLineLiteral converted)
        {
            converted = literal;
            if (!literal.Type.IsScalar || literal.Type.IsMask) return false;
            var source = literal.Type.Base;
            if (source is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt
                or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double)) return false;
            if (source == target) return true;
            if (source is not (SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt)
                || target is not (SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float or SimdStraightLineBaseKind.Double))
                return false;
            decimal number;
            try
            {
                object? raw = literal.NumericValue;
                if (raw is uint u) number = u;
                else if (raw is int i) number = i;
                else if (raw is long l) number = l;
                else if (!decimal.TryParse(literal.Text, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out number)) return false;
            }
            catch (InvalidCastException) { return false; }
            if (source == SimdStraightLineBaseKind.Int && target == SimdStraightLineBaseKind.UInt)
            {
                if (number < 0 || number > uint.MaxValue) return false;
                converted = new SimdStraightLineLiteral(
                    new SimdStraightLineType(target, SimdStraightLineLane.Scalar),
                    number.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u", (uint)number);
                return true;
            }
            if (target == SimdStraightLineBaseKind.UInt) return false;
            string real = number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (target == SimdStraightLineBaseKind.Float ? ".0f" : ".0");
            converted = new SimdStraightLineLiteral(
                new SimdStraightLineType(target, SimdStraightLineLane.Scalar), real,
                target == SimdStraightLineBaseKind.Float ? (float)number : (double)number);
            return true;
        }

        internal static bool TryPairBase(string name, out SimdStraightLineBaseKind pairBase)
        {
            switch (name)
            {
                case "float2": pairBase = SimdStraightLineBaseKind.FloatPair; return true;
                case "int2": pairBase = SimdStraightLineBaseKind.IntPair; return true;
                case "uint2": pairBase = SimdStraightLineBaseKind.UIntPair; return true;
                default: pairBase = SimdStraightLineBaseKind.Void; return false;
            }
        }

        internal static bool TryPairComponentBase(SimdStraightLineBaseKind pairBase, out SimdStraightLineBaseKind componentBase)
        {
            switch (pairBase)
            {
                case SimdStraightLineBaseKind.FloatPair: componentBase = SimdStraightLineBaseKind.Float; return true;
                case SimdStraightLineBaseKind.IntPair: componentBase = SimdStraightLineBaseKind.Int; return true;
                case SimdStraightLineBaseKind.UIntPair: componentBase = SimdStraightLineBaseKind.UInt; return true;
                default: componentBase = SimdStraightLineBaseKind.Void; return false;
            }
        }

        internal static SimdStraightLineType TypeForBase(SimdStraightLineBaseKind pairBase) => pairBase switch
        {
            SimdStraightLineBaseKind.Int => SimdStraightLineType.Int,
            SimdStraightLineBaseKind.UInt => SimdStraightLineType.UInt,
            SimdStraightLineBaseKind.Float => SimdStraightLineType.Float,
            SimdStraightLineBaseKind.Double => SimdStraightLineType.Double,
            SimdStraightLineBaseKind.IntPair => SimdStraightLineType.IntPair,
            SimdStraightLineBaseKind.UIntPair => SimdStraightLineType.UIntPair,
            SimdStraightLineBaseKind.FloatPair => SimdStraightLineType.FloatPair,
            _ => SimdStraightLineType.Int
        };

        internal static bool IsSupportedNumericConversion(SimdStraightLineBaseKind target, SimdStraightLineBaseKind source)
            => (target, source) is
                (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Int)
                or (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.UInt)
                or (SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Float)
                or (SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Int)
                or (SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Double)
                or (SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Float)
                or (SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Double)
                or (SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Double)
                or (SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.UInt)
                or (SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Int);

        internal static bool CanPromoteNumeric(SimdStraightLineBaseKind source, SimdStraightLineBaseKind target)
            => source == target
                || (target == SimdStraightLineBaseKind.Double
                    && source is SimdStraightLineBaseKind.Int or SimdStraightLineBaseKind.UInt or SimdStraightLineBaseKind.Float)
                || (target == SimdStraightLineBaseKind.Float && source == SimdStraightLineBaseKind.Int);

        internal static SimdStraightLineExpr ConvertNumericOperand(SimdStraightLineExpr operand, SimdStraightLineBaseKind targetBase)
        {
            if (operand.Type.Base == targetBase) return operand;
            var target = TypeForBase(targetBase);
            return new SimdStraightLineConvert(operand.Type.IsVector ? target.ToVector() : target, operand);
        }
    }
}
