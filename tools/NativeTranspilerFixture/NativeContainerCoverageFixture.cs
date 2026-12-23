using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

public static class NativeContainerStaticFixture
{
    [NativeTranspile]
    public static int ReadCpp(NativeReference<int> reference, NativeHashMap<int, int> map,
        NativeHashSet<int> set, NativeQueue<int> queue, NativeRingQueue<int> ring)
    {
        int value = 0;
        if (!map.TryGetValue(9, out value)) value = -1;
        int head = 0;
        if (!queue.TryPeek(out head)) head = -1;
        int ringHead = 0;
        if (!ring.TryPeek(out ringHead)) ringHead = -1;
        return reference.Value + value + (map.ContainsKey(17) ? map.Count : 0)
            + (set.Contains(2) ? set.Count : 0) + head + ringHead + (ring.IsFull ? 1 : 0);
    }

    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int ReadIspc(NativeReference<int> reference, NativeHashMap<int, int> map,
        NativeHashSet<int> set, NativeQueue<int> queue, NativeRingQueue<int> ring)
    {
        int value = 0;
        if (!map.TryGetValue(9, out value)) value = -1;
        int head = 0;
        if (!queue.TryPeek(out head)) head = -1;
        int ringHead = 0;
        if (!ring.TryPeek(out ringHead)) ringHead = -1;
        return reference.Value + value + (map.ContainsKey(17) ? map.Count : 0)
            + (set.Contains(2) ? set.Count : 0) + head + ringHead + (ring.IsFull ? 1 : 0);
    }

    [NativeTranspile]
    public static int ReadInCpp(in NativeHashMap<int, int> map, in NativeHashSet<int> set,
        in NativeQueue<int> queue, in NativeRingQueue<int> ring)
        => map.Count + set.Count + (map.ContainsKey(9) ? map.Capacity : 0)
            + queue.Count + (ring.IsFull ? 1 : 0);

    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static int ReadInIspc(in NativeHashMap<int, int> map, in NativeHashSet<int> set,
        in NativeQueue<int> queue, in NativeRingQueue<int> ring)
        => map.Count + set.Count + (map.ContainsKey(9) ? map.Capacity : 0)
            + queue.Count + (ring.IsFull ? 1 : 0);

    [NativeTranspile(Target = BackendTarget.Ispc, UseISPC_MT = true)]
    public static void TouchIspc(NativeHashMap<int, int> map, NativeHashSet<int> set, NativeArray<int> output)
    {
        output[0] = map.Count + set.Count + (map.ContainsKey(9) ? map.Capacity : 0)
            + (set.Contains(2) ? set.Capacity : 0);
    }

    public static void Run()
    {
        var reference = new NativeReference<int>(40, Allocator.Persistent);
        var map = new NativeHashMap<int, int>(8, Allocator.Persistent);
        var set = new NativeHashSet<int>(8, Allocator.Persistent);
        var queue = new NativeQueue<int>(4, Allocator.Persistent);
        var ring = new NativeRingQueue<int>(2, Allocator.Persistent);
        try
        {
            if (!map.TryAdd(9, 90) || !map.TryAdd(17, 170))
                throw new InvalidOperationException("NativeContainerStaticFixture map setup failed.");
            if (!set.Add(2) || !set.Add(17))
                throw new InvalidOperationException("NativeContainerStaticFixture set setup failed.");
            queue.Enqueue(5);
            queue.Enqueue(6);
            if (!ring.TryEnqueue(7) || !ring.TryEnqueue(8))
                throw new InvalidOperationException("NativeContainerStaticFixture ring setup failed.");

            int readCpp = NativeExports.ReadCpp(reference, map, set, queue, ring);
            if (readCpp != 147)
                throw new InvalidOperationException($"NativeContainerStaticFixture C++ read mismatch: {readCpp} != 147");
            int readIspc = NativeExports.ReadIspc(reference, map, set, queue, ring);
            if (readIspc != 147)
                throw new InvalidOperationException($"NativeContainerStaticFixture ISPC read mismatch: {readIspc} != 147");
            int readInCpp = NativeExports.ReadInCpp(map, set, queue, ring);
            if (readInCpp != 15)
                throw new InvalidOperationException($"NativeContainerStaticFixture C++ in read mismatch: {readInCpp} != 15");
            int readInIspc = NativeExports.ReadInIspc(map, set, queue, ring);
            if (readInIspc != 15)
                throw new InvalidOperationException($"NativeContainerStaticFixture ISPC in read mismatch: {readInIspc} != 15");
            using var touched = new NativeArray<int>(1, Allocator.Persistent);
            NativeExports.TouchIspc(map, set, touched);
            if (touched[0] != 20)
                throw new InvalidOperationException($"NativeContainerStaticFixture ISPC MT read mismatch: {touched[0]} != 20");
            Console.WriteLine("PASS: C++ and ISPC static methods read all resource containers by value and in, including UseISPC_MT.");
        }
        finally
        {
            ring.Dispose();
            queue.Dispose();
            set.Dispose();
            map.Dispose();
            reference.Dispose();
        }
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeReferenceDoubleIspcJob : IJob
{
    public NativeReference<double> Reference;
    public NativeArray<double> Output;

    public void Execute()
    {
        Output[0] = Reference.Value;
        Output[1] = Reference.Value * 2.5;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapLongDoubleIspcJob : IJob
{
    public NativeHashMap<long, double> Map;
    public NativeArray<int> Flags;
    public NativeArray<double> Values;

    public void Execute()
    {
        Flags[0] = Map.Count;
        Flags[1] = Map.Capacity;
        Flags[2] = Map.ContainsKey(9000000000L) ? 1 : 0;
        Flags[3] = Map.ContainsKey(17L) ? 1 : 0;
        double found = 2.5;
        Flags[4] = Map.TryGetValue(1234567890123L, out found) ? 1 : 0;
        Values[0] = found;
        double missing = 7.25;
        Flags[5] = Map.TryGetValue(42L, out missing) ? 1 : 0;
        Values[1] = missing;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapLongDoubleIspcVaryingJob : IJobFor
{
    public NativeHashMap<long, double> Map;
    public NativeArray<long> Keys;
    public NativeArray<int> Flags;
    public NativeArray<double> Values;

    public void Execute(int index)
    {
        long key = Keys[index];
        double value = 9.5;
        Flags[index * 2] = Map.ContainsKey(key) ? 1 : 0;
        Flags[index * 2 + 1] = Map.TryGetValue(key, out value) ? 1 : 0;
        Values[index] = value;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetLongIspcJob : IJob
{
    public NativeHashSet<long> Set;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Set.Count;
        Output[1] = Set.Capacity;
        Output[2] = Set.Contains(9000000000L) ? 1 : 0;
        Output[3] = Set.Contains(17L) ? 1 : 0;
        Output[4] = Set.Contains(1234567890123L) ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetLongIspcVaryingJob : IJobFor
{
    public NativeHashSet<long> Set;
    public NativeArray<long> Keys;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        Output[index] = Set.Contains(Keys[index]) ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeQueueFloatRingLongIspcJob : IJob
{
    public NativeQueue<float> Queue;
    public NativeRingQueue<long> Ring;
    public NativeArray<float> FloatOutput;
    public NativeArray<long> LongOutput;
    public NativeArray<int> Flags;

    public void Execute()
    {
        Flags[0] = Queue.Count;
        Flags[1] = Queue.Capacity;
        Flags[2] = Queue.IsEmpty ? 1 : 0;
        float head = -1.5f;
        Flags[3] = Queue.TryPeek(out head) ? 1 : 0;
        FloatOutput[0] = head;
        Flags[4] = Ring.Count;
        Flags[5] = Ring.Capacity;
        Flags[6] = Ring.IsFull ? 1 : 0;
        long ringHead = 0;
        Flags[7] = Ring.TryPeek(out ringHead) ? 1 : 0;
        LongOutput[0] = ringHead;
        Flags[8] = Ring.IsCreated ? 1 : 0;
    }
}

internal static class NativeContainerScalarFixture
{
    public static void Run()
    {
        var reference = new NativeReference<double>(12.5, Allocator.Persistent);
        var map = new NativeHashMap<long, double>(8, Allocator.Persistent);
        var set = new NativeHashSet<long>(8, Allocator.Persistent);
        var queue = new NativeQueue<float>(4, Allocator.Persistent);
        var ring = new NativeRingQueue<long>(2, Allocator.Persistent);
        try
        {
            if (!map.TryAdd(9000000000L, 123.75) || !map.TryAdd(17L, 17.5)
                || !map.TryAdd(1234567890123L, -4.5) || !map.Remove(17L))
                throw new InvalidOperationException("NativeContainerScalarFixture map setup failed.");
            if (!set.Add(9000000000L) || !set.Add(17L) || !set.Add(1234567890123L) || !set.Remove(17L))
                throw new InvalidOperationException("NativeContainerScalarFixture set setup failed.");
            queue.Enqueue(1.25f);
            queue.Enqueue(2.5f);
            if (!ring.TryEnqueue(5000000000L) || !ring.TryEnqueue(6000000000L))
                throw new InvalidOperationException("NativeContainerScalarFixture ring setup failed.");

            using var referenceOutput = new NativeArray<double>(2, Allocator.Persistent);
            new NativeReferenceDoubleIspcJob { Reference = reference, Output = referenceOutput }.Schedule().Complete();
            if (referenceOutput[0] != 12.5 || referenceOutput[1] != 31.25)
                throw new InvalidOperationException(
                    $"NativeReference<double> ISPC mismatch: {referenceOutput[0]}, {referenceOutput[1]}");

            using var mapFlags = new NativeArray<int>(6, Allocator.Persistent);
            using var mapValues = new NativeArray<double>(2, Allocator.Persistent);
            new NativeHashMapLongDoubleIspcJob { Map = map, Flags = mapFlags, Values = mapValues }.Schedule().Complete();
            int[] uniformMapFlags = { 2, 8, 1, 0, 1, 0 };
            AssertMap(mapFlags, uniformMapFlags, mapValues[0], -4.5, mapValues[1], 7.25);
            using var mapKeys = new NativeArray<long>(new long[] { 9000000000L, 17L, 42L }, Allocator.Persistent);
            using var varyingFlags = new NativeArray<int>(6, Allocator.Persistent);
            using var varyingValues = new NativeArray<double>(3, Allocator.Persistent);
            new NativeHashMapLongDoubleIspcVaryingJob { Map = map, Keys = mapKeys, Flags = varyingFlags, Values = varyingValues }
                .Schedule(3).Complete();
            int[] varyingMapFlags = { 1, 1, 0, 0, 0, 0 };
            for (int i = 0; i < varyingMapFlags.Length; i++)
                if (varyingFlags[i] != varyingMapFlags[i])
                    throw new InvalidOperationException(
                        $"NativeHashMap<long,double> varying flag mismatch at {i}: {varyingFlags[i]}");
            double[] varyingMapValues = { 123.75, 9.5, 9.5 };
            for (int i = 0; i < varyingMapValues.Length; i++)
                if (varyingValues[i] != varyingMapValues[i])
                    throw new InvalidOperationException(
                        $"NativeHashMap<long,double> varying value mismatch at {i}: {varyingValues[i]}");

            using var setOutput = new NativeArray<int>(5, Allocator.Persistent);
            new NativeHashSetLongIspcJob { Set = set, Output = setOutput }.Schedule().Complete();
            int[] expectedSet = { 2, 8, 1, 0, 1 };
            for (int i = 0; i < expectedSet.Length; i++)
                if (setOutput[i] != expectedSet[i])
                    throw new InvalidOperationException(
                        $"NativeHashSet<long> ISPC mismatch at {i}: {setOutput[i]} != {expectedSet[i]}");
            using var setKeys = new NativeArray<long>(new long[] { 9000000000L, 17L, 42L }, Allocator.Persistent);
            using var varyingSetOutput = new NativeArray<int>(3, Allocator.Persistent);
            new NativeHashSetLongIspcVaryingJob { Set = set, Keys = setKeys, Output = varyingSetOutput }.Schedule(3).Complete();
            int[] expectedVaryingSet = { 1, 0, 0 };
            for (int i = 0; i < expectedVaryingSet.Length; i++)
                if (varyingSetOutput[i] != expectedVaryingSet[i])
                    throw new InvalidOperationException(
                        $"NativeHashSet<long> varying ISPC mismatch at {i}: {varyingSetOutput[i]}");

            using var floatOutput = new NativeArray<float>(1, Allocator.Persistent);
            using var longOutput = new NativeArray<long>(1, Allocator.Persistent);
            using var queueFlags = new NativeArray<int>(9, Allocator.Persistent);
            new NativeQueueFloatRingLongIspcJob
            {
                Queue = queue, Ring = ring, FloatOutput = floatOutput, LongOutput = longOutput, Flags = queueFlags
            }.Schedule().Complete();
            int[] expectedQueueFlags = { 2, 4, 0, 1, 2, 2, 1, 1, 1 };
            for (int i = 0; i < expectedQueueFlags.Length; i++)
                if (queueFlags[i] != expectedQueueFlags[i])
                    throw new InvalidOperationException(
                        $"NativeQueue<float>/NativeRingQueue<long> ISPC flag mismatch at {i}: {queueFlags[i]}");
            if (floatOutput[0] != 1.25f || longOutput[0] != 5000000000L)
                throw new InvalidOperationException(
                    $"NativeQueue<float>/NativeRingQueue<long> ISPC peek mismatch: {floatOutput[0]}, {longOutput[0]}");

            Console.WriteLine("PASS: ISPC resource containers read non-int keys, values and elements.");
        }
        finally
        {
            ring.Dispose();
            queue.Dispose();
            set.Dispose();
            map.Dispose();
            reference.Dispose();
        }
    }

    private static void AssertMap(NativeArray<int> flags, int[] expectedFlags, double first, double expectedFirst,
        double second, double expectedSecond)
    {
        for (int i = 0; i < expectedFlags.Length; i++)
            if (flags[i] != expectedFlags[i])
                throw new InvalidOperationException(
                    $"NativeHashMap<long,double> ISPC flag mismatch at {i}: {flags[i]} != {expectedFlags[i]}");
        if (first != expectedFirst || second != expectedSecond)
            throw new InvalidOperationException(
                $"NativeHashMap<long,double> ISPC value mismatch: {first}/{second} != {expectedFirst}/{expectedSecond}");
    }
}
