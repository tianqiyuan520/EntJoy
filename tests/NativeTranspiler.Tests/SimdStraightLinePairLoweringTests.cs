using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLinePairLoweringTests
    {
        private const string PairProbeSource = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
using EntJoy.Mathematics;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PairProbeJob : IJobParallelFor
{
    public int2 Scale;
    public float GridResolutionInv;
    public NativeArray<float2> Input;
    public NativeArray<int2> Offsets;
    public NativeArray<float> Output;
    public NativeArray<int> IntOutput;

    public void Execute(int index)
    {
        float2 q = Input[index];
        int2 cell = (int2)q;
        cell = cell + Offsets[index];
        float scaled = q.x * GridResolutionInv;
        int hash = cell.x + cell.y + Scale.x;
        Output[index] = scaled + q.y;
        IntOutput[index] = hash;
    }
}
";

        [Fact]
        public void PairGatherConvertArithmeticAndComponentsPrintTypedCpp()
        {
            var compilation = GeneratorHarness.CreateCompilation(PairProbeSource, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct PairProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var semanticModel = compilation.GetSemanticModel(tree);
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, semanticModel);
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);

            Assert.Contains("simd_value<EntJoy::Mathematics::float2> q = simd_value<EntJoy::Mathematics::float2>::gather(__ej_view_Input.Data, index);", printed);
            Assert.Contains("simd_value<EntJoy::Mathematics::int2> cell = simd_value<EntJoy::Mathematics::int2>::convert(q);", printed);
            Assert.Contains("simd_value<EntJoy::Mathematics::int2>::gather(__ej_view_Offsets.Data, index)", printed);
            Assert.Contains("simd_value<float> scaled = (q.x * GridResolutionInv);", printed);
            Assert.Contains("simd_value<int> hash = ((cell.x + cell.y) + simd_value<int>::broadcast(Scale.x));", printed);
        Assert.Contains("(scaled + q.y).store(__ej_view_Output.Data + autosimdOffset);", printed);
        Assert.Contains("hash.store(__ej_view_IntOutput.Data + autosimdOffset);", printed);
        }
    }
}
