using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineIndexParameterNameTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct CustomIndexNameJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public void Execute(int slot)
    {
        Output[slot] = Input[slot] * 2f + 1f;
    }
}
";

        [Fact]
        public void CustomIndexNameLowersAsContiguousVectorLoadAndStore()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct CustomIndexNameJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
        Assert.Contains("simd_value<float>::load(__ej_view_Input.Data + autosimdOffset)", printed);
        Assert.Contains(".store(__ej_view_Output.Data + autosimdOffset)", printed);
        }
    }
}
