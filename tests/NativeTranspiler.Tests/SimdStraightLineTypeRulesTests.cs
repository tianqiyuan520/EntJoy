using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineTypeRulesTests
    {
        [Fact]
        public void DeclaredBaseRecognizesScalarsAndPairsOnly()
        {
            var expected = new (string Name, SimdStraightLineBaseKind Base)[]
            {
                ("int", SimdStraightLineBaseKind.Int),
                ("uint", SimdStraightLineBaseKind.UInt),
                ("float", SimdStraightLineBaseKind.Float),
                ("double", SimdStraightLineBaseKind.Double),
                ("bool", SimdStraightLineBaseKind.Bool),
                ("int2", SimdStraightLineBaseKind.IntPair),
                ("uint2", SimdStraightLineBaseKind.UIntPair),
                ("float2", SimdStraightLineBaseKind.FloatPair),
            };
            foreach (var item in expected)
                Assert.Equal(item.Base, SimdStraightLineTypeRules.DeclaredBase(item.Name));

            Assert.Null(SimdStraightLineTypeRules.DeclaredBase("long"));
            Assert.Null(SimdStraightLineTypeRules.DeclaredBase("double2"));
            Assert.Null(SimdStraightLineTypeRules.DeclaredBase("System.Int32"));
        }

        [Fact]
        public void PairKindsMapToTheirScalarComponentsAndRejectOtherKinds()
        {
            var expected = new (string Name, SimdStraightLineBaseKind Pair, SimdStraightLineBaseKind Component)[]
            {
                ("int2", SimdStraightLineBaseKind.IntPair, SimdStraightLineBaseKind.Int),
                ("uint2", SimdStraightLineBaseKind.UIntPair, SimdStraightLineBaseKind.UInt),
                ("float2", SimdStraightLineBaseKind.FloatPair, SimdStraightLineBaseKind.Float),
            };
            foreach (var item in expected)
            {
                Assert.True(SimdStraightLineTypeRules.TryPairComponentBase(item.Pair, out var component));
                Assert.Equal(item.Component, component);
                Assert.Equal(item.Pair, SimdStraightLineTypeRules.DeclaredBase(item.Name)!.Value);
            }

            Assert.False(SimdStraightLineTypeRules.TryPairComponentBase(SimdStraightLineBaseKind.Int, out var rejected));
            Assert.Equal(SimdStraightLineBaseKind.Void, rejected);
            Assert.False(SimdStraightLineTypeRules.TryPairBase("double2", out var missing));
            Assert.Equal(SimdStraightLineBaseKind.Void, missing);
        }

        [Fact]
        public void TypeForBaseKeepsScalarAndPairTypesDistinct()
        {
            Assert.Equal(SimdStraightLineType.Int, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.Int));
            Assert.Equal(SimdStraightLineType.UInt, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.UInt));
            Assert.Equal(SimdStraightLineType.Float, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.Float));
            Assert.Equal(SimdStraightLineType.Double, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.Double));
            Assert.Equal(SimdStraightLineType.IntPair, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.IntPair));
            Assert.Equal(SimdStraightLineType.UIntPair, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.UIntPair));
            Assert.Equal(SimdStraightLineType.FloatPair, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.FloatPair));
            Assert.Equal(SimdStraightLineType.Int, SimdStraightLineTypeRules.TypeForBase(SimdStraightLineBaseKind.Void));
        }

        [Fact]
        public void NumericPromotionAllowsWideningButNotNarrowing()
        {
            Assert.True(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Int));
            Assert.True(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Float));
            Assert.True(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Double));
            Assert.True(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Double));
            Assert.True(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Double));

            Assert.False(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Float));
            Assert.False(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Int));
            Assert.False(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Float));
            Assert.False(SimdStraightLineTypeRules.CanPromoteNumeric(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.UInt));
        }

        [Fact]
        public void ExplicitNumericConversionMatchesSupportedPairs()
        {
            Assert.True(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Int));
            Assert.True(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.Float, SimdStraightLineBaseKind.Double));
            Assert.True(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.UInt));
            Assert.True(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Int));

            Assert.True(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.Double, SimdStraightLineBaseKind.Float));
            Assert.False(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.UInt, SimdStraightLineBaseKind.Float));
            Assert.False(SimdStraightLineTypeRules.IsSupportedNumericConversion(SimdStraightLineBaseKind.Int, SimdStraightLineBaseKind.Bool));
        }

        [Fact]
        public void ConvertNumericOperandPreservesLaneShapeAndSkipsMatchingBase()
        {
            var scalar = new SimdStraightLineLiteral(SimdStraightLineType.Int, "7", 7);
            Assert.Same(scalar, SimdStraightLineTypeRules.ConvertNumericOperand(scalar, SimdStraightLineBaseKind.Int));
            var scalarConvert = Assert.IsType<SimdStraightLineConvert>(
                SimdStraightLineTypeRules.ConvertNumericOperand(scalar, SimdStraightLineBaseKind.Double));
            Assert.Equal(SimdStraightLineType.Double, scalarConvert.Type);
            Assert.Same(scalar, scalarConvert.Operand);

            var vector = new SimdStraightLineLiteral(SimdStraightLineType.Int.ToVector(), "input");
            var vectorConvert = Assert.IsType<SimdStraightLineConvert>(
                SimdStraightLineTypeRules.ConvertNumericOperand(vector, SimdStraightLineBaseKind.Float));
            Assert.Equal(SimdStraightLineType.Float.ToVector(), vectorConvert.Type);
            Assert.Same(vector, vectorConvert.Operand);
        }

        [Fact]
        public void LiteralConversionUsesTypedNumericTextAndRejectsOutOfRangeValues()
        {
            var signed = new SimdStraightLineLiteral(SimdStraightLineType.Int, "7", 7);
            Assert.True(SimdStraightLineTypeRules.TryConvertLiteral(signed, SimdStraightLineBaseKind.Int, out var same));
            Assert.Same(signed, same);

            Assert.True(SimdStraightLineTypeRules.TryConvertLiteral(signed, SimdStraightLineBaseKind.Float, out var asFloat));
            Assert.Equal(SimdStraightLineType.Float, asFloat.Type);
            Assert.Equal("7.0f", asFloat.Text);
            Assert.Equal(7d, Assert.IsType<double>(asFloat.NumericValue));

            Assert.True(SimdStraightLineTypeRules.TryConvertLiteral(signed, SimdStraightLineBaseKind.Double, out var asDouble));
            Assert.Equal("7.0", asDouble.Text);
            Assert.Equal(7d, Assert.IsType<double>(asDouble.NumericValue));

            Assert.True(SimdStraightLineTypeRules.TryConvertLiteral(signed, SimdStraightLineBaseKind.UInt, out var asUInt));
            Assert.Equal("7u", asUInt.Text);
            Assert.Equal(7u, Assert.IsType<uint>(asUInt.NumericValue));

            var unsigned = new SimdStraightLineLiteral(SimdStraightLineType.UInt, "9", 9u);
            Assert.True(SimdStraightLineTypeRules.TryConvertLiteral(unsigned, SimdStraightLineBaseKind.Double, out var unsignedDouble));
            Assert.Equal("9.0", unsignedDouble.Text);
            Assert.Equal(9d, Assert.IsType<double>(unsignedDouble.NumericValue));

            var negative = new SimdStraightLineLiteral(SimdStraightLineType.Int, "-1", -1);
            Assert.False(SimdStraightLineTypeRules.TryConvertLiteral(negative, SimdStraightLineBaseKind.UInt, out var rejected));
            Assert.Same(negative, rejected);
            var mask = new SimdStraightLineLiteral(SimdStraightLineType.Mask, "true");
            Assert.False(SimdStraightLineTypeRules.TryConvertLiteral(mask, SimdStraightLineBaseKind.Float, out _));
        }
    }
}
