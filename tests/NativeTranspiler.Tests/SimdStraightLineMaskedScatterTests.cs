using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineMaskedScatterTests
    {
        [Fact]
        public void ConditionalStoreInsideVaryingMaskLoopIntersectsActiveLanes()
        {
            const string source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ScatterProbeJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;
    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        for (int i = start; i < end; i++)
        {
            int value = Values[i];
            if (value > 0) Output[index * 8 + i] = value * 2;
        }
    }
}
";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct ScatterProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("// SIMD mask-loop: step 1", printed);
            Assert.Contains("__autosimd_lanes", printed);
            Assert.Contains("__autosimd_lanes & ~__autosimd_skipped", printed);
            Assert.Contains("if (!(", printed);
            Assert.Contains(".test(__l)) continue;", printed);
            Assert.Contains("simd_value<int> __autosimd_store_value_0 = (value * 2);", printed);
            Assert.Contains("__ej_view_Output.Data[((index * 8) + simd_i).lane(__l)] = __autosimd_store_value_0.lane(__l);", printed);
        }
    }
}
