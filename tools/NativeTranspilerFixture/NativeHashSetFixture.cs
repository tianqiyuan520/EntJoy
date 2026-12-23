using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeHashSetReadJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Set.Count;
        Output[1] = Set.Capacity;
        Output[2] = Set.Contains(17) ? 1 : 0;
        Output[3] = Set.Contains(1) ? 1 : 0;
        Output[4] = Set.Contains(9) ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetIspcReadJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Set.Count;
        Output[1] = Set.Capacity;
        Output[2] = Set.Contains(17) ? 1 : 0;
        Output[3] = Set.Contains(1) ? 1 : 0;
        Output[4] = Set.Contains(9) ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetIspcVaryingJob : IJobFor
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Keys;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        Output[index] = Set.Contains(Keys[index]) ? 1 : 0;
    }
}

internal static class NativeHashSetFixture
{
    public static void Run()
    {
        var set = new NativeHashSet<int>(8, Allocator.Persistent);
        try
        {
            if (!set.Add(1) || !set.Add(2) || !set.Add(3) || !set.Add(9) || !set.Add(17))
                throw new InvalidOperationException("NativeHashSet fixture setup failed.");
            if (!set.Remove(1) || !set.Remove(3))
                throw new InvalidOperationException("NativeHashSet fixture tombstone setup failed.");

            using var output = new NativeArray<int>(5, Allocator.Persistent);
            var job = new NativeHashSetReadJob { Set = set, Output = output };
            job.Schedule().Complete();
            int[] expected = { 3, 8, 1, 0, 1 };
            for (int i = 0; i < expected.Length; i++)
            {
                if (output[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeHashSet native read mismatch at {i}: {output[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeHashSet native read handles count, capacity, membership, tombstone and missing key.");

            using var ispcOutput = new NativeArray<int>(5, Allocator.Persistent);
            new NativeHashSetIspcReadJob { Set = set, Output = ispcOutput }.Schedule().Complete();
            for (int i = 0; i < expected.Length; i++)
            {
                if (ispcOutput[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeHashSet ISPC read mismatch at {i}: {ispcOutput[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeHashSet ISPC read-only helpers handle count, capacity, membership, tombstone and missing key.");

            var keys = new NativeArray<int>(3, Allocator.Persistent);
            keys[0] = 17;
            keys[1] = 1;
            keys[2] = 9;
            try
            {
                using var varyingOutput = new NativeArray<int>(3, Allocator.Persistent);
                new NativeHashSetIspcVaryingJob { Set = set, Keys = keys, Output = varyingOutput }.Schedule(3).Complete();
                int[] varyingExpected = { 1, 0, 1 };
                for (int i = 0; i < varyingExpected.Length; i++)
                {
                    if (varyingOutput[i] != varyingExpected[i])
                        throw new InvalidOperationException(
                            $"NativeHashSet ISPC varying-key mismatch at {i}: {varyingOutput[i]} != {varyingExpected[i]}");
                }
                Console.WriteLine("PASS: NativeHashSet ISPC varying-key queries handle live and tombstoned keys.");
            }
            finally
            {
                keys.Dispose();
            }
        }
        finally
        {
            set.Dispose();
        }
    }
}
