using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineMathLoweringTests
    {
        private static string Print(string body, NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision precision = NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest)
        {
            string source = @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MathProbeJob : IJobParallelFor
{
    public NativeArray<float> Input, Output;
    public void Execute(int index)
    {
        float x = Input[index];
        " + body + @"
    }
}
";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct MathProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree), precision);
            Assert.True(lowered != null, pipeline.RejectionReason);
            return new SimdStraightLineCppPrinter().Print(lowered!);
        }

        [Theory]
        [InlineData(NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, "Fastest")]
        [InlineData(NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.High, "High")]
        [InlineData(NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.IEEE, "IEEE")]
        public void UnaryMathUsesJobPrecisionTier(NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision precision, string tier)
        {
            string printed = Print("Output[index] = MathF.Sin(x);", precision);
        Assert.Contains($"simd_value<float>{{ EntJoy::Mathematics::Simd::{tier}::sin(x.v) }}.store(__ej_view_Output.Data + autosimdOffset);", printed);
        }

        [Fact]
        public void MathLibraryCoverageLowersToTieredRuntimeCalls()
        {
            string printed = Print(@"
        Output[index] = MathF.Sin(x) + MathF.Cos(x) + MathF.Tan(x) + MathF.Asin(x) + MathF.Acos(x) + MathF.Atan(x)
            + MathF.Sinh(x) + MathF.Cosh(x) + MathF.Tanh(x) + MathF.Exp(x) + MathF.Log(x) + MathF.Log10(x);");
            foreach (string fn in new[] { "sin", "cos", "tan", "asin", "acos", "atan", "sinh", "cosh", "tanh", "exp", "log", "log10" })
                Assert.Contains($"EntJoy::Mathematics::Simd::Fastest::{fn}(x.v)", printed);
        }

        [Fact]
        public void BinaryMathBroadcastsScalarOperandAndPreservesPrecision()
        {
            string printed = Print("Output[index] = MathF.Pow(x, 2.0f) + MathF.Atan2(x, Input[index]);", NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.High);
            Assert.Contains("EntJoy::Mathematics::Simd::High::pow(x.v, simd_value<float>::broadcast(2.0f).v)", printed);
            Assert.Contains("EntJoy::Mathematics::Simd::High::atan2(x.v,", printed);
        }

        [Fact]
        public void SqrtAbsFloorCeilingUseRuntimeVectorHelpers()
        {
            string printed = Print("Output[index] = MathF.Sqrt(x) + MathF.Abs(x) + MathF.Floor(x) + MathF.Ceiling(x);");
            Assert.Contains("simd_value<float>{ n_sqrt_ps(x.v) }", printed);
            Assert.Contains("simd_value<float>{ n_fabs_ps(x.v) }", printed);
            Assert.Contains("EntJoy::Mathematics::floor(x)", printed);
            Assert.Contains("EntJoy::Mathematics::ceil(x)", printed);
        }

        [Fact]
        public void DoubleVectorUnaryMathUsesPairedLibmHelpers()
        {
            string source = @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DoubleMathProbeJob : IJobParallelFor
{
    public NativeArray<double> Input, Output, Root, Exp;
    public void Execute(int index)
    {
        double x = Input[index];
        Output[index] = Math.Sin(x) + Math.Cos(x);
        Root[index] = Math.Sqrt(x);
        Exp[index] = Math.Exp(x);
    }
}
";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct DoubleMathProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree), NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest);
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<double>{ n_sin_pd(x.v.lower), n_sin_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_cos_pd(x.v.lower), n_cos_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_sqrt_pd(x.v.lower), n_sqrt_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_exp_pd(x.v.lower), n_exp_pd(x.v.high()) }", printed);
        }

        [Fact]
        public void DoubleVectorTanLogAndBinaryMathUsePairedLibmHelpers()
        {
            string source = @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DoubleMathExtraProbeJob : IJobParallelFor
{
    public NativeArray<double> Input, Tan, Log, Log10, Pow, Atan2;
    public void Execute(int index)
    {
        double x = Input[index];
        Tan[index] = Math.Tan(x);
        Log[index] = Math.Log(x);
        Log10[index] = Math.Log10(x);
        Pow[index] = Math.Pow(x, 2.5d);
        Atan2[index] = Math.Atan2(x, 0.5d);
    }
}
";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct DoubleMathExtraProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree), NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.High);
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<double>{ n_tan_pd(x.v.lower), n_tan_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_log_pd(x.v.lower), n_log_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_log10_pd(x.v.lower), n_log10_pd(x.v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_pow_pd(x.v.lower, simd_value<double>::broadcast(2.5).v.lower), n_pow_pd(x.v.high(), simd_value<double>::broadcast(2.5).v.high()) }", printed);
            Assert.Contains("simd_value<double>{ n_atan2_pd(x.v.lower, simd_value<double>::broadcast(0.5).v.lower), n_atan2_pd(x.v.high(), simd_value<double>::broadcast(0.5).v.high()) }", printed);
        }

        [Fact]
        public void RoundTruncateAndCustomBaseLogUseRuntimeVectorHelpers()
        {
            string printed = Print("Output[index] = MathF.Round(x) + MathF.Truncate(x) + MathF.Log(x, 2.0f);", NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.High);
            Assert.Contains("simd_value<float>{ n_round_ps(x.v) }", printed);
            Assert.Contains("simd_value<float>{ n_trunc_ps(x.v) }", printed);
            Assert.Contains("EntJoy::Mathematics::logBase(x, simd_value<float>::broadcast(2.0f))", printed);
        }
    }
}
