using EntJoy.Mathematics;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 数学辅助函数的边界行为：溢出不得静默变成错误结果，同一运算的两种写法必须同规则。
    /// </summary>
    public unsafe class MathematicsBoundaryTests
    {
        [Fact]
        public void Normalize_LargeFiniteComponents_KeepsDirectionInsteadOfCollapsingToZero()
        {
            var normalized = math.normalize(new float2(3e38f, 0f));

            // 分量 1、方向 +X：float 域平方会溢出成 Inf，double 域不会。
            Assert.Equal(1f, normalized.x);
            Assert.Equal(0f, normalized.y);
        }

        [Fact]
        public void Normalize_ZeroVector_StaysZero()
        {
            var normalized = math.normalize(new float2(0f, 0f));
            Assert.Equal(0f, normalized.x);
            Assert.Equal(0f, normalized.y);
        }

        [Fact]
        public void Abs_NegatesMinValueLikeOperatorDoes()
        {
            var value = new int2(int.MinValue, 3);

            Assert.Equal(unchecked(-int.MinValue), math.abs(value).x);
            Assert.Equal(3, math.abs(value).y);
        }

        [Fact]
        public void BitMask_RejectsRangeThatOverflowsIndexArithmetic()
        {
            ulong* bits = stackalloc ulong[1];
            Assert.Throws<System.ArgumentOutOfRangeException>(() => new BitMask(bits, 64, int.MaxValue));
            Assert.Throws<System.ArgumentOutOfRangeException>(() => new BitMask(bits, -1, 0));
        }
    }
}
