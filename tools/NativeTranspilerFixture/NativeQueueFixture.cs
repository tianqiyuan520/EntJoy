using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeQueueReadOnlyJob : IJob
{
    public NativeQueue<int> Queue;
    public NativeRingQueue<int> Ring;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Queue.Count;
        Output[1] = Queue.Capacity;
        int peek = -1;
        Output[2] = Queue.TryPeek(out peek) ? 1 : 0;
        Output[3] = peek;
        Output[4] = Queue.IsEmpty ? 1 : 0;
        Output[5] = Queue.IsCreated ? 1 : 0;

        Output[6] = Ring.Count;
        Output[7] = Ring.Capacity;
        int ringPeek = -1;
        Output[8] = Ring.TryPeek(out ringPeek) ? 1 : 0;
        Output[9] = ringPeek;
        Output[10] = Ring.IsEmpty ? 1 : 0;
        Output[11] = Ring.IsFull ? 1 : 0;
        Output[12] = Ring.IsCreated ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeQueueIspcReadJob : IJob
{
    public NativeQueue<int> Queue;
    public NativeRingQueue<int> Ring;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Queue.Count;
        Output[1] = Queue.Capacity;
        int peek = -1;
        Output[2] = Queue.TryPeek(out peek) ? 1 : 0;
        Output[3] = peek;
        Output[4] = Queue.IsEmpty ? 1 : 0;
        Output[5] = Queue.IsCreated ? 1 : 0;
        Output[6] = Ring.Count;
        Output[7] = Ring.Capacity;
        int ringPeek = -1;
        Output[8] = Ring.TryPeek(out ringPeek) ? 1 : 0;
        Output[9] = ringPeek;
        Output[10] = Ring.IsEmpty ? 1 : 0;
        Output[11] = Ring.IsFull ? 1 : 0;
        Output[12] = Ring.IsCreated ? 1 : 0;
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeQueueIspcVaryingJob : IJobFor
{
    public NativeQueue<int> Queue;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int value = 7;
        Output[index * 2] = Queue.TryPeek(out value) ? 1 : 0;
        Output[index * 2 + 1] = value;
    }
}

internal static class NativeQueueFixture
{
    public static void Run()
    {
        var queue = new NativeQueue<int>(4, Allocator.Persistent);
        var ring = new NativeRingQueue<int>(4, Allocator.Persistent);
        try
        {
            queue.Enqueue(10);
            queue.Enqueue(20);
            queue.Enqueue(30);
            if (!ring.TryEnqueue(5) || !ring.TryEnqueue(6))
                throw new InvalidOperationException("NativeQueue fixture setup failed.");

            using var output = new NativeArray<int>(13, Allocator.Persistent);
            var job = new NativeQueueReadOnlyJob { Queue = queue, Ring = ring, Output = output };
            job.Schedule().Complete();
            int[] expected = { 3, 4, 1, 10, 0, 1, 2, 4, 1, 5, 0, 0, 1 };
            for (int i = 0; i < expected.Length; i++)
            {
                if (output[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeQueue native read mismatch at {i}: {output[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeQueue/NativeRingQueue native read-only views expose count, capacity, status and peek without mutation.");

            using var ispcOutput = new NativeArray<int>(13, Allocator.Persistent);
            new NativeQueueIspcReadJob { Queue = queue, Ring = ring, Output = ispcOutput }.Schedule().Complete();
            for (int i = 0; i < expected.Length; i++)
            {
                if (ispcOutput[i] != expected[i])
                    throw new InvalidOperationException(
                        $"NativeQueue ISPC read mismatch at {i}: {ispcOutput[i]} != {expected[i]}");
            }
            Console.WriteLine("PASS: NativeQueue/NativeRingQueue ISPC read-only helpers expose count, capacity, status and peek without mutation.");

            using var varyingOutput = new NativeArray<int>(4, Allocator.Persistent);
            new NativeQueueIspcVaryingJob { Queue = queue, Output = varyingOutput }.Schedule(2).Complete();
            int[] varyingExpected = { 1, 10, 1, 10 };
            for (int i = 0; i < varyingExpected.Length; i++)
            {
                if (varyingOutput[i] != varyingExpected[i])
                    throw new InvalidOperationException(
                        $"NativeQueue ISPC varying-peek mismatch at {i}: {varyingOutput[i]} != {varyingExpected[i]}");
            }

            using var emptyQueue = new NativeQueue<int>(4, Allocator.Persistent);
            using var emptyOutput = new NativeArray<int>(4, Allocator.Persistent);
            new NativeQueueIspcVaryingJob { Queue = emptyQueue, Output = emptyOutput }.Schedule(2).Complete();
            int[] emptyExpected = { 0, 7, 0, 7 };
            for (int i = 0; i < emptyExpected.Length; i++)
            {
                if (emptyOutput[i] != emptyExpected[i])
                    throw new InvalidOperationException(
                        $"NativeQueue ISPC empty-peek mismatch at {i}: {emptyOutput[i]} != {emptyExpected[i]}");
            }
            Console.WriteLine("PASS: NativeQueue ISPC varying TryPeek preserves out values when empty.");
        }
        finally
        {
            ring.Dispose();
            queue.Dispose();
        }
    }
}
