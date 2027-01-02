using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineIterationModelTests
    {
        private static (SimdStraightLineMethod? Lowered, string Reason, string Printed) Lower(
            string body, string fields = "public NativeArray<int> Counts, Output;")
        {
            string source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct IterationProbeJob : IJobParallelFor
{
    " + fields + @"
    public void Execute(int index)
    {
        " + body + @"
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("struct IterationProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            return (lowered, pipeline.RejectionReason ?? "", lowered == null
                ? "" : new SimdStraightLineCppPrinter().Print(lowered));
        }

        [Fact]
        public void FiniteTripCountAllowsCounterOffsetScatter()
        {
            var result = Lower("for (int i = index; i < index + 8; i++) Output[index * 8 + i] = i;");

            Assert.True(result.Lowered != null, result.Reason);
            Assert.Contains("// SIMD mask-loop:", result.Printed);
        }

        [Fact]
        public void UnknownTripCountRejectsCounterOffsetScatter()
        {
            var result = Lower("for (int i = 0; i < Counts[index]; i++) Output[index * 8 + i] = i;");

            Assert.Null(result.Lowered);
            Assert.Contains("non-injective write index", result.Reason);
        }

        [Fact]
        public void UnboundedDisjointIterationStrideIsAccepted()
        {
            var result = Lower("for (int i = 0; i < Counts[index]; i++) Output[index + i * 8] = i;");

            Assert.True(result.Lowered != null, result.Reason);
            Assert.Contains("// SIMD mask-loop:", result.Printed);
            Assert.Contains("(index + (simd_i * 8))", result.Printed);
        }

        [Fact]
        public void CounterIndexWithUnknownTripCountIsRejected()
        {
            var result = Lower("for (int i = index; i < Counts[index]; i++) Output[i] = 1;");

            Assert.Null(result.Lowered);
            Assert.Contains("non-injective write index", result.Reason);
        }

        [Fact]
        public void OneIterationIndexStartLoopIsAccepted()
        {
            var result = Lower("for (int i = index; i <= index; i++) Output[i] += 1;");

            Assert.True(result.Lowered != null, result.Reason);
            Assert.Contains("// SIMD mask-loop:", result.Printed);
        }

        [Fact]
        public void FiniteTripCountOverlappingWritePairIsRejected()
        {
            var result = Lower(
                "for (int i = index; i < index + 8; i++) { Output[index * 8 + i] = i; Output[index * 8 + i + 9] = i; }");

            Assert.Null(result.Lowered);
            Assert.Contains("overlapping writes", result.Reason);
        }

        [Fact]
        public void SameLaneSequentialOverlapIsAccepted()
        {
            var result = Lower(
                "for (int i = index; i < index + 8; i++) { Output[index * 8 + i] = i; Output[index * 8 + i + 1] = i; }");

            Assert.True(result.Lowered != null, result.Reason);
        }

        [Fact]
        public void SiblingSafeSameNameLoopsAreBothAccepted()
        {
            var result = Lower(
                "for (int i = 0; i < Counts[index]; i++) Output[index + i * 8] = i; " +
                "for (int i = 0; i < Counts[index]; i++) Other[index + i * 8] = i;",
                "public NativeArray<int> Counts, Output, Other;");

            Assert.True(result.Lowered != null, result.Reason);
            Assert.Equal(2, result.Printed.Split("// SIMD mask-loop:").Length - 1);
        }

    }
}
