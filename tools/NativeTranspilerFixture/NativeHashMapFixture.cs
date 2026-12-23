using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeHashMapReadJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Map.Count;
        Output[1] = Map.Capacity;
        int found = 0;
        if (Map.TryGetValue(9, out found))
            Output[2] = found;
        else
            Output[2] = -1;
        Output[3] = Map.ContainsKey(17) ? 1 : 0;
        Output[4] = Map.ContainsKey(1) ? 1 : 0;
        int missing = 7;
        Output[5] = Map.TryGetValue(7, out missing) ? 1 : 0;
        Output[6] = missing;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapIspcReadJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Map.Count;
        Output[1] = Map.Capacity;
        int found = 0;
        if (Map.TryGetValue(9, out found))
            Output[2] = found;
        else
            Output[2] = -1;
        Output[3] = Map.ContainsKey(17) ? 1 : 0;
        Output[4] = Map.ContainsKey(1) ? 1 : 0;
        int missing = 7;
        Output[5] = Map.TryGetValue(7, out missing) ? 1 : 0;
        Output[6] = missing;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapIspcVaryingJob : IJobFor
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Keys;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int key = Keys[index];
        int found = 7;
        Output[index * 3] = Map.ContainsKey(key) ? 1 : 0;
        Output[index * 3 + 1] = Map.TryGetValue(key, out found) ? 1 : 0;
        Output[index * 3 + 2] = found;
    }
}

internal static class NativeHashMapFixture
{
    public static void Run()
    {
        var map = new NativeHashMap<int, int>(8, Allocator.Persistent);
        try
        {
            if (!map.TryAdd(1, 10) || !map.TryAdd(2, 20) || !map.TryAdd(3, 30)
                || !map.TryAdd(9, 90) || !map.TryAdd(17, 170))
                throw new InvalidOperationException("NativeHashMap fixture setup failed.");
            if (!map.Remove(1) || !map.Remove(3))
                throw new InvalidOperationException("NativeHashMap fixture tombstone setup failed.");

            using var output = new NativeArray<int>(7, Allocator.Persistent);
            var job = new NativeHashMapReadJob { Map = map, Output = output };
            job.Schedule().Complete();
            int[] expected = { 3, 8, 90, 1, 0, 0, 7 };
            for (int i = 0; i < expected.Length; i++)
            {
                if (output[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeHashMap native read mismatch at {i}: {output[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeHashMap native read handles count, capacity, lookup, tombstone and missing key.");

            using var ispcOutput = new NativeArray<int>(7, Allocator.Persistent);
            new NativeHashMapIspcReadJob { Map = map, Output = ispcOutput }.Schedule().Complete();
            for (int i = 0; i < expected.Length; i++)
            {
                if (ispcOutput[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeHashMap ISPC read mismatch at {i}: {ispcOutput[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeHashMap ISPC read-only helpers handle count, capacity, lookup, tombstone and missing key.");

            var keys = new NativeArray<int>(3, Allocator.Persistent);
            keys[0] = 9;
            keys[1] = 1;
            keys[2] = 7;
            try
            {
                using var varyingOutput = new NativeArray<int>(9, Allocator.Persistent);
                new NativeHashMapIspcVaryingJob { Map = map, Keys = keys, Output = varyingOutput }.Schedule(3).Complete();
                int[] varyingExpected = { 1, 1, 90, 0, 0, 7, 0, 0, 7 };
                for (int i = 0; i < varyingExpected.Length; i++)
                {
                    if (varyingOutput[i] != varyingExpected[i])
                        throw new InvalidOperationException(
                            $"NativeHashMap ISPC varying-key mismatch at {i}: {varyingOutput[i]} != {varyingExpected[i]}");
                }
                Console.WriteLine("PASS: NativeHashMap ISPC varying-key queries preserve out values for missing keys.");
            }
            finally
            {
                keys.Dispose();
            }
        }
        finally
        {
            map.Dispose();
        }
    }
}
