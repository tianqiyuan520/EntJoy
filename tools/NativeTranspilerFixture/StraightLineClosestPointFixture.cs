using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdStraightLineClosestPointJob : IJobParallelFor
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

public static unsafe class StraightLineClosestPointFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            var grid = new int2(5, 4);
            var origin = new float2(-2.5f, -2.0f);
            const float resolutionInv = 1.0f;
            int cellCount = grid.x * grid.y;
            var buckets = new List<float2>[cellCount];
            var bucketIds = new List<int>[cellCount];
            for (int b = 0; b < cellCount; b++) { buckets[b] = new List<float2>(); bucketIds[b] = new List<int>(); }
            int[] populated = { 0, 1, 7, 8, 13, 19 };
            foreach (int hash in populated)
            {
                int cellX = hash % grid.x;
                int cellY = hash / grid.x;
                buckets[hash].Add(new float2(origin.x + cellX + 0.25f, origin.y + cellY + 0.25f));
                buckets[hash].Add(new float2(origin.x + cellX + 0.75f, origin.y + cellY + 0.60f));
                bucketIds[hash].Add(100 + hash * 2);
                bucketIds[hash].Add(101 + hash * 2);
            }
            int pointCount = populated.Length * 2;
            using var sorted = new NativeArray<float2>(pointCount, Allocator.Persistent);
            using var hashIndex = new NativeArray<int2>(pointCount, Allocator.Persistent);
            var cellStartEnd = new NativeList<int2>(cellCount);
            cellStartEnd.Resize(cellCount);
            float2* sortedPtr = (float2*)sorted.GetUnsafePtr();
            int2* hashPtr = (int2*)hashIndex.GetUnsafePtr();
            int cursor = 0;
            for (int hash = 0; hash < cellCount; hash++)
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

            foreach (bool ignoreSelf in new[] { false, true })
            foreach (float epsilon in new[] { 0f, 0.08f })
            {
                const int length = 33;
                using var queries = new NativeArray<float2>(length, Allocator.Persistent);
                using var results = new NativeArray<int>(length, Allocator.Persistent);
                float2* queriesPtr = (float2*)queries.GetUnsafePtr();
                int* resultsPtr = (int*)results.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    if (i < populated.Length)
                    {
                        int hash = populated[i];
                        int cellX = hash % grid.x;
                        int cellY = hash / grid.x;
                        queriesPtr[i] = sortedPtr[cellStartEnd[hash].x];
                    }
                    else
                    {
                        queriesPtr[i] = new float2(origin.x + ((i * 17) % 31) * 0.18f - 0.4f,
                            origin.y + ((i * 11) % 23) * 0.19f - 0.3f);
                    }
                }
                var expected = new int[length];
                int fallbackCount = 0;
                for (int index = 0; index < length; index++)
                {
                    float2 q = queriesPtr[index];
                    int2 cell = (int2)math.floor((q - origin) * resolutionInv);
                    cell = math.clamp(cell, int2.zero, grid - 1);
                    float bestDistSq = float.MaxValue;
                    int bestIdx = -1;
                    int minX = cell.x > 0 ? cell.x - 1 : 0;
                    int maxX = cell.x + 1 < grid.x ? cell.x + 1 : grid.x - 1;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = cell.y + dy;
                        if ((uint)ny >= (uint)grid.y) continue;
                        int row = ny * grid.x;
                        int2 left = cellStartEnd[row + minX];
                        int2 middle = cellStartEnd[row + cell.x];
                        int2 right = cellStartEnd[row + maxX];
                        int start = left.x;
                        if (start < 0) start = middle.x;
                        if (start < 0) start = right.x;
                        int end = Math.Max(left.y, middle.y);
                        end = Math.Max(end, right.y);
                        for (int i = start; i < end; i++)
                        {
                            float2 pos = sortedPtr[i];
                            float dx = q.x - pos.x;
                            float dyValue = q.y - pos.y;
                            float distSq = dx * dx + dyValue * dyValue;
                            if (ignoreSelf && distSq < epsilon) continue;
                            if (distSq < bestDistSq) { bestDistSq = distSq; bestIdx = i; }
                        }
                    }
                    if (bestIdx != -1)
                    {
                        expected[index] = hashPtr[bestIdx].y;
                    }
                    else
                    {
                        fallbackCount++;
                        for (int i = 0; i < pointCount; i++)
                        {
                            float2 pos = sortedPtr[i];
                            float dx = q.x - pos.x;
                            float dyValue = q.y - pos.y;
                            float distSq = dx * dx + dyValue * dyValue;
                            if (ignoreSelf && distSq < epsilon) continue;
                            if (distSq < bestDistSq) { bestDistSq = distSq; bestIdx = i; }
                        }
                        if (bestIdx != -1) expected[index] = hashPtr[bestIdx].y;
                    }
                }
                if (fallbackCount == 0) throw new InvalidOperationException("ClosestPoint fixture did not exercise fallback branch.");
                foreach (int chunk in new[] { 1, 3, 7, 8, 9, 17, 127 })
                {
                    for (int r = 0; r < length; r++) resultsPtr[r] = -999;
                    var job = new SimdStraightLineClosestPointJob
                    {
                        GridOrigin = origin, GridResolutionInv = resolutionInv, GridDimensions = grid,
                        QueryPositions = queries, SortedPositions = sorted, HashIndex = hashIndex,
                        CellStartEnd = cellStartEnd, SortedLength = pointCount,
                        IgnoreSelf = ignoreSelf, SquaredEpsilonSelf = epsilon, Results = results
                    };
                    RunRange(library, ref job, length, chunk);
                    for (int r = 0; r < length; r++)
                    {
                        if (resultsPtr[r] != expected[r])
                            throw new InvalidOperationException($"StraightLine ClosestPoint ignoreSelf={ignoreSelf} epsilon={epsilon} chunk={chunk} result[{r}]={resultsPtr[r]} expected={expected[r]}");
                        checks++;
                    }
                }
            }
            using (var localQueries = new NativeArray<float2>(8, Allocator.Persistent))
            using (var localResults = new NativeArray<int>(8, Allocator.Persistent))
            {
                float2* localQueriesPtr = (float2*)localQueries.GetUnsafePtr();
                int* localResultsPtr = (int*)localResults.GetUnsafePtr();
                for (int i = 0; i < 8; i++) { localQueriesPtr[i] = sortedPtr[0]; localResultsPtr[i] = -777; }
                var localJob = new SimdStraightLineClosestPointJob
                {
                    GridOrigin = origin, GridResolutionInv = resolutionInv, GridDimensions = grid,
                    QueryPositions = localQueries, SortedPositions = sorted, HashIndex = hashIndex,
                    CellStartEnd = cellStartEnd, SortedLength = 0,
                    IgnoreSelf = false, SquaredEpsilonSelf = 0f, Results = localResults
                };
                RunRange(library, ref localJob, 8, 8);
                for (int i = 0; i < 8; i++)
                {
                    if (localResultsPtr[i] != hashPtr[0].y)
                        throw new InvalidOperationException($"StraightLine ClosestPoint local-only lane {i}: {localResultsPtr[i]} != {hashPtr[0].y}");
                    checks++;
                }
            }
            cellStartEnd.Dispose();
            Console.WriteLine($"[PASS] StraightLine ClosestPointJobPointer local search, masked fallback and neighbor reduction: {checks} native comparisons");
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
