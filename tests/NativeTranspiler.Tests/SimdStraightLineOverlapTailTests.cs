using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineOverlapTailTests
    {
        private const string Independent = @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct OverlapProbeStraightLineJob : IJobParallelFor
{
    public NativeArray<float> Src;
    public NativeArray<float> Dst;
    public void Execute(int index)
    {
        Dst[index] = MathF.Sin(Src[index]);
    }
}
";

        private const string ReadModifyWrite = @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct OverlapSameArrayJob : IJobParallelFor
{
    public NativeArray<float> Value;
    public float Low;
    public void Execute(int index)
    {
        Value[index] = MathF.Max(Value[index], Low);
    }
}
";

        [Fact]
        public void IndependentElementwiseStoreUsesMaskedOverlapTail()
        {
            var result = GeneratorHarness.EmitFor(Independent);
            string printed = result.Cpp;
            Assert.Contains("// AutoSIMD: vectorized", printed);
            Assert.Contains("// AutoSIMD overlap-tail", printed);
            Assert.Contains("__startIndex + __count - g_simdWidthInt", printed);
        Assert.Contains("simd_mask __autosimd_finished_lanes = index < autosimdVectorEnd;", printed);
            Assert.Contains("if (!((~__autosimd_finished_lanes)).test(__l)) continue;", printed);
        Assert.Contains("if (!autosimdFullWidth || __count < g_simdWidthInt)", printed);
        }

        [Fact]
        public void SameArrayReadModifyWriteKeepsScalarTail()
        {
            var result = GeneratorHarness.EmitFor(ReadModifyWrite);
            string printed = result.Cpp;
            Assert.Contains("// AutoSIMD: vectorized", printed);
            Assert.DoesNotContain("// AutoSIMD overlap-tail", printed);
            Assert.DoesNotContain("__startIndex + __count - g_simdWidthInt", printed);
        Assert.Contains("for (int index = autosimdVectorEnd; index < __startIndex + __count; ++index)", printed);
        }
    }
}
