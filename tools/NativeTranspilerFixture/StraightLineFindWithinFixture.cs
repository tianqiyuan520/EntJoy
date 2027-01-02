using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineFindWithinJob : IJobParallelFor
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
        int baseIdx = index * 2;
        Results[baseIdx] = -1;
        Results[baseIdx + 1] = -1;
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
                if (math.distancesq(q, pos) > SquaredRadius) continue;
                found += 0;
                if (found == 0) Results[baseIdx] = HashIndex[iCell].y;
                else Results[baseIdx + 1] = HashIndex[iCell].y;
                found++;
                if (found == 2) return;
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
                    if (math.distancesq(q, pos) > SquaredRadius) continue;
                    found += 0;
                    if (found == 0) Results[baseIdx] = HashIndex[iCell].y;
                    else Results[baseIdx + 1] = HashIndex[iCell].y;
                    found++;
                    if (found == 2) return;
                }
            }
        }
    }
}

public static unsafe class StraightLineFindWithinFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            const int maxNeighbor = 2;
            const int cellsToLoop = 1;
            var grid = new int2(4, 4);
            var origin = new float2(0f, 0f);
            const float radiusSq = 1.2f;
            var buckets = new List<float2>[16];
            var bucketIds = new List<int>[16];
            for (int b = 0; b < 16; b++) { buckets[b] = new List<float2>(); bucketIds[b] = new List<int>(); }
            int pointCount = 40;
            for (int p = 0; p < pointCount; p++)
            {
                float x = (p % 8) * 0.5f - 1.0f;
                float y = (p / 8) * 0.5f - 0.75f;
                int cx = Math.Clamp((int)MathF.Floor(x), 0, grid.x - 1);
                int cy = Math.Clamp((int)MathF.Floor(y), 0, grid.y - 1);
                int hash = cy * grid.x + cx;
                buckets[hash].Add(new float2(x, y));
                bucketIds[hash].Add(p + 100);
            }
            using var sorted = new NativeArray<float2>(pointCount, Allocator.Persistent);
            using var hashIndex = new NativeArray<int2>(pointCount, Allocator.Persistent);
            var cellStartEnd = new NativeList<int2>(16);
            cellStartEnd.Resize(16);
            float2* sortedPtr = (float2*)sorted.GetUnsafePtr();
            int2* hashPtr = (int2*)hashIndex.GetUnsafePtr();
            int cursor = 0;
            for (int hash = 0; hash < 16; hash++)
            {
                int count = buckets[hash].Count;
                cellStartEnd[hash] = count > 0 ? new int2(cursor, cursor + count) : new int2(-1, -1);
                for (int j = 0; j < count; j++)
                {
                    sortedPtr[cursor] = buckets[hash][j];
                    hashPtr[cursor] = new int2(hash, bucketIds[hash][j]);
                    cursor++;
                }
            }

            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var queries = new NativeArray<float2>(length, Allocator.Persistent);
                using var results = new NativeArray<int>(length * maxNeighbor, Allocator.Persistent);
                float2* queriesPtr = (float2*)queries.GetUnsafePtr();
                int* resultsPtr = (int*)results.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                    queriesPtr[i] = new float2(((i * 37) % 23) * 0.17f - 1.8f, ((i * 53) % 19) * 0.19f - 1.1f);
                int[] expected = new int[length * maxNeighbor];
                for (int index = 0; index < length; index++)
                {
                    int baseIdx = index * maxNeighbor;
                    for (int k = 0; k < maxNeighbor; k++) expected[baseIdx + k] = -1;
                    float2 q = queriesPtr[index];
                    int2 centerCell = (int2)math.floor((q - origin) * 1.0f);
                    centerCell = math.clamp(centerCell, int2.zero, grid - new int2(1, 1));
                    int found = 0;
                    bool returned = false;
                    int2 centerRange = cellStartEnd[centerCell.y * grid.x + centerCell.x];
                    if (centerRange.x >= 0)
                    {
                        for (int iCell = centerRange.x; iCell < centerRange.y; iCell++)
                        {
                            if (math.distancesq(q, sortedPtr[iCell]) <= radiusSq)
                            {
                                expected[baseIdx + found] = hashPtr[iCell].y;
                                found++;
                                if (found == maxNeighbor) { returned = true; break; }
                            }
                        }
                    }
                    if (!returned)
                    {
                        for (int dx = -cellsToLoop; dx <= cellsToLoop && !returned; dx++)
                        {
                            int nx = centerCell.x + dx;
                            if ((uint)nx >= (uint)grid.x) continue;
                            for (int dy = -cellsToLoop; dy <= cellsToLoop && !returned; dy++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int ny = centerCell.y + dy;
                                if ((uint)ny >= (uint)grid.y) continue;
                                int2 range = cellStartEnd[ny * grid.x + nx];
                                if (range.x < 0) continue;
                                for (int iCell = range.x; iCell < range.y; iCell++)
                                {
                                    if (math.distancesq(q, sortedPtr[iCell]) <= radiusSq)
                                    {
                                        expected[baseIdx + found] = hashPtr[iCell].y;
                                        found++;
                                        if (found == maxNeighbor) { returned = true; break; }
                                    }
                                }
                            }
                        }
                    }
                }
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int r = 0; r < results.Length; r++) resultsPtr[r] = -999;
                    var job = new SimdStraightLineFindWithinJob
                    {
                        SquaredRadius = radiusSq, MaxNeighbor = maxNeighbor, CellsToLoop = cellsToLoop,
                        GridOrigin = origin, GridResolutionInv = 1.0f, GridDimensions = grid,
                        QueryPositions = queries, SortedPositions = sorted, HashIndex = hashIndex,
                        CellStartEnd = cellStartEnd, Results = results
                    };
                    RunRange(library, ref job, length, chunk);
                    for (int r = 0; r < results.Length; r++)
                    {
                        if (resultsPtr[r] != expected[r])
                            throw new InvalidOperationException($"StraightLine FindWithin {r}: {resultsPtr[r]} != {expected[r]}");
                        checks++;
                    }
                }
            }
            cellStartEnd.Dispose();
            Console.WriteLine($"[PASS] StraightLine FindWithinJobPointer full mask-loop search: {checks} native comparisons");
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void RunRange<T>(nint library, ref T job, int length, int chunk) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(
            library, $"SharpNative_Job_NativeTranspilerFixture_{typeof(T).Name}_Execute");
        fixed (T* context = &job)
            for (int start = 0; start < length; start += chunk)
                kernel(context, start, Math.Min(chunk, length - start));
    }
}
