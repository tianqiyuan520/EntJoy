using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineClosestPointLoweringTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
using EntJoy.Mathematics;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ClosestPointJobPointer : IJobParallelFor
{
    public float2 GridOrigin;
    public float GridResolutionInv;
    public int2 GridDimensions;
    public NativeArray<float2> QueryPositions;
    public NativeArray<float2> SortedPositions;
    public NativeArray<int2> HashIndex;
    public NativeList<int2> CellStartEnd;
    public int SortedLength;
    public bool IgnoreSelf;
    public float SquaredEpsilonSelf;
    public NativeArray<int> Results;

    public void Execute(int index)
    {
        Results[index] = -1;
        float2 q = QueryPositions[index];
        int2 cell = (int2)math.floor((q - GridOrigin) * GridResolutionInv);
        cell = math.clamp(cell, int2.zero, GridDimensions - 1);

        float bestDistSq = float.MaxValue;
        int bestIdx = -1;

        int minX = cell.x > 0 ? cell.x - 1 : 0;
        int maxX = cell.x + 1 < GridDimensions.x ? cell.x + 1 : GridDimensions.x - 1;
        for (int dy = -1; dy <= 1; dy++)
        {
            int ny = cell.y + dy;
            if ((uint)ny >= (uint)GridDimensions.y) continue;
            int row = ny * GridDimensions.x;
            int2 left = CellStartEnd[row + minX];
            int2 middle = CellStartEnd[row + cell.x];
            int2 right = CellStartEnd[row + maxX];
            int start = left.x;
            if (start < 0) start = middle.x;
            if (start < 0) start = right.x;
            int end = math.max(left.y, middle.y);
            end = math.max(end, right.y);
            for (int i = start; i < end; i++)
            {
                float2 pos = SortedPositions[i];
                float distSq = math.distancesq(q, pos);
                if (IgnoreSelf && distSq < SquaredEpsilonSelf) continue;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }
        }
        if (bestIdx != -1)
        {
            Results[index] = HashIndex[bestIdx].y;
        }
        else
        {
            for (int i = 0; i < SortedLength; i++)
            {
                float2 pos = SortedPositions[i];
                float distSq = math.distancesq(q, pos);
                if (IgnoreSelf && distSq < SquaredEpsilonSelf) continue;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }
            if (bestIdx != -1) Results[index] = HashIndex[bestIdx].y;
        }
    }
}
";

        [Fact]
        public void ClosestPointJobPointerLowersMaskedFallbackAndSnapshotsGuard()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct ClosestPointJobPointer"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<int> bestIdx = simd_value<int>::broadcast(-1);", printed);
            Assert.Contains("simd_max(left.y, middle.y)", printed);
            Assert.Contains("simd_mask __autosimd_guard_", printed);
            Assert.Contains("(distSq < bestDistSq)", printed);
            Assert.Contains("bestDistSq = blend(bestDistSq, distSq,", printed);
            Assert.Contains("bestIdx = blend(bestIdx, simd_i,", printed);
            Assert.Contains("simd_mask __autosimd_entry = ~", printed);
            Assert.Contains("__autosimd_entry", printed);
            Assert.Contains(".any_true())", printed);
            Assert.Contains("EntJoy::Mathematics::distancesq(q, simd_value<EntJoy::Mathematics::float2>::broadcast(pos))", printed);
            Assert.Contains("bestIdx = blend(bestIdx, simd_value<int>::broadcast(i),", printed);
            Assert.Contains("& __autosimd_entry", printed);
            Assert.Contains("~__autosimd_skipped", printed);
            Assert.Contains(".test(__l)) continue;", printed);
        }
    }
}
