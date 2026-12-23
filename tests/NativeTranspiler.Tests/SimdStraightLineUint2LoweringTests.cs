using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineUint2LoweringTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
using EntJoy.Mathematics;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct Uint2ProbeJob : IJobParallelFor
{
    public NativeArray<uint2> Input, Result;
    public NativeArray<int> Output;
    public int Mode;
    public void Execute(int index)
    {
        uint2 a = Input[index];
        uint2 b = a * 2u;
        uint dx = a.x / 3u;
        uint mx = a.x % 3u;
        uint sy = a.y >> 2;
        uint r = b.x * 3u + sy;
        if (Mode == 1) r = r / 7u;
        else if (Mode == 2 && a.x > 0x80000000u) r = a.x % 5u + 1u;
        Result[index] = new uint2(r, a.y ^ a.x);
        Output[index] = (int)(dx + mx + r);
    }
}
";

        [Fact]
        public void Uint2PairGatherArithmeticStoreAndUnsignedHelpersLower()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct Uint2ProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<EntJoy::Mathematics::int2> a = simd_value<EntJoy::Mathematics::int2>::gather(reinterpret_cast<const EntJoy::Mathematics::int2*>(__ej_view_Input.Data), index);", printed);
            Assert.Contains("simd_div_u32(a.x, 3u)", printed);
            Assert.Contains("simd_mod_u32(a.x, 3u)", printed);
            Assert.Contains("simd_shr_u32(a.y, 2)", printed);
            Assert.Contains("simd_gt_u32(a.x, simd_value<int>::broadcast(static_cast<int>(0x80000000u)))", printed);
            Assert.Contains("EntJoy::Mathematics::uint2(static_cast<unsigned int>(", printed);
            Assert.Contains("__ej_view_Result.Data[index.lane(__l)] = EntJoy::Mathematics::uint2(", printed);
        }
    }
}
