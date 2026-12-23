using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineFindWithinLoweringTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
using EntJoy.Mathematics;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FindWithinJobPointer : IJobParallelFor
{
    public float SquaredRadius;
    public int MaxNeighbor, CellsToLoop;
    public float2 GridOrigin;
    public float GridResolutionInv;
    public int2 GridDimensions;
    public NativeArray<float2> QueryPositions, SortedPositions;
    public NativeArray<int2> HashIndex;
    public NativeList<int2> CellStartEnd;
    public NativeArray<int> Results;

    public void Execute(int index)
    {
        int baseIdx = index * MaxNeighbor;
        for (int i = 0; i < MaxNeighbor; i++) Results[baseIdx + i] = -1;

        float2 q = QueryPositions[index];
        int2 centerCell = (int2)math.floor((q - GridOrigin) * GridResolutionInv);
        centerCell = math.clamp(centerCell, int2.zero, GridDimensions - new int2(1, 1));
        int found = 0;
        int centerHash = centerCell.y * GridDimensions.x + centerCell.x;
        int2 centerRange = CellStartEnd[centerHash];
        int start = centerRange.x;
        int end = centerRange.y;
        if (start >= 0)
        {
            for (int iCell = start; iCell < end; iCell++)
            {
                float2 pos = SortedPositions[iCell];
                if (math.distancesq(q, pos) <= SquaredRadius)
                {
                    Results[baseIdx + found] = HashIndex[iCell].y;
                    found++;
                    if (found == MaxNeighbor) return;
                }
            }
        }

        for (int dx = -CellsToLoop; dx <= CellsToLoop; dx++)
        {
            int nx = centerCell.x + dx;
            if ((uint)nx >= (uint)GridDimensions.x) continue;
            for (int dy = -CellsToLoop; dy <= CellsToLoop; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                int ny = centerCell.y + dy;
                if ((uint)ny >= (uint)GridDimensions.y) continue;
                int hash = ny * GridDimensions.x + nx;
                int2 range = CellStartEnd[hash];
                int s = range.x;
                int e = range.y;
                if (s < 0) continue;
                for (int iCell = s; iCell < e; iCell++)
                {
                    float2 pos = SortedPositions[iCell];
                    if (math.distancesq(q, pos) <= SquaredRadius)
                    {
                        Results[baseIdx + found] = HashIndex[iCell].y;
                        found++;
                        if (found == MaxNeighbor) return;
                    }
                }
            }
        }
    }
}
";

        [Fact]
        public void FindWithinJobPointerLowersToStraightLineWithGuardedLoopsAndUnsignedBounds()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct FindWithinJobPointer"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<EntJoy::Mathematics::float2> q = simd_value<EntJoy::Mathematics::float2>::gather(__ej_view_QueryPositions.Data, index);", printed);
            Assert.Contains("simd_value<EntJoy::Mathematics::int2> centerCell = simd_value<EntJoy::Mathematics::int2>::convert(", printed);
            Assert.Contains("EntJoy::Mathematics::clamp(", printed);
            Assert.Contains("simd_value<EntJoy::Mathematics::int2>::gather(CellStartEnd.Ptr,", printed);
            Assert.Contains("EntJoy::Mathematics::distancesq(q, pos)", printed);
            Assert.Contains("simd_ge_u32(nx, simd_value<int>::broadcast(GridDimensions.x))", printed);
            Assert.Contains("__autosimd_finished_lanes = __autosimd_finished_lanes |", printed);
            Assert.Contains("& ~__autosimd_finished_lanes;", printed);
            Assert.Contains("__ej_view_Results.Data[(baseIdx + found).lane(__l)] =", printed);
        }
    }
}
