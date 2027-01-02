using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;

public struct SoakPosition : IComponentData { public float X; }
public struct SoakVelocity : IComponentData { public float X; }
public struct SoakMarked : IComponentData { public int Value; }

public struct SoakAddJob : IJobParallelFor
{
    public NativeArray<int> Values;
    public int Delta;

    public void Execute(int index)
    {
        Values[index] += Delta;
    }
}

public static class Program
{
    // A completed native handle state can retire slightly after Complete returns; allow a small
    // transient window while still failing on any per-cycle growth.
    private const long HandleTolerance = 4;

    public static int Main(string[] args)
    {
        int seconds = 30;
        int maxGrowthMb = 128;
        string reportPath = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--seconds" && int.TryParse(args[i + 1], out int parsedSeconds)) seconds = parsedSeconds;
            if (args[i] == "--max-growth-mb" && int.TryParse(args[i + 1], out int parsedMb)) maxGrowthMb = parsedMb;
            if (args[i] == "--report") reportPath = args[i + 1];
        }
        seconds = Math.Max(1, seconds);
        maxGrowthMb = Math.Max(1, maxGrowthMb);

        bool failed = false;
        string failureReason = null;
        string backend = "unknown";
        int cycles = 0;
        double elapsedSeconds = 0;
        long handleBaseline = -1;
        long? liveHandlesFinal = null;
        long? liveHandlesAfterShutdown = null;
        long chunkReservedBeforeTrim = 0, chunkReservedAfterTrim = 0;
        long managedGrowth = 0, privateGrowth = 0, pooledBytes = 0, pooledAfterTrim = 0;
        int allocAllocs = 0, allocFrees = 0, allocForeign = 0, allocStale = 0;

        JobScheduler.Initialize();
        try
        {
            for (int i = 0; i < 3; i++) RunCycle(i, 256);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long managedBaseline = GC.GetTotalMemory(true);
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            long privateBaseline = process.PrivateMemorySize64;
            handleBaseline = JobScheduler.GetStatus().LiveNativeHandles ?? -1;

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                int entities = 512 + (cycles % 5) * 64;
                RunCycle(cycles + 3, entities);
                cycles++;

                JobRuntimeStatus status = JobScheduler.GetStatus();
                if (status.LiveNativeHandles.HasValue && handleBaseline >= 0 &&
                    status.LiveNativeHandles.Value > handleBaseline + HandleTolerance)
                {
                    failed = true;
                    failureReason = "live native handles grew above warmup baseline + tolerance";
                    Console.WriteLine("SOAK FAIL: live native handles after cycle " + cycles + " = " + status.LiveNativeHandles.Value +
                        " (warmup baseline " + handleBaseline + ", tolerance " + HandleTolerance + ")");
                    break;
                }
                if ((cycles & 15) == 0)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
            }
            elapsedSeconds = clock.Elapsed.TotalSeconds;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            long privateEnd = process.PrivateMemorySize64;
            long managedEnd = GC.GetTotalMemory(true);
            privateGrowth = privateEnd - privateBaseline;
            managedGrowth = managedEnd - managedBaseline;

            var alloc = PersistentAllocator.GetStats();
            allocAllocs = alloc.Allocs;
            allocFrees = alloc.Frees;
            allocForeign = alloc.Foreign;
            allocStale = alloc.Stale;
            pooledBytes = PersistentAllocator.PooledBytes;
            JobRuntimeStatus finalStatus = JobScheduler.GetStatus();
            backend = finalStatus.Backend.ToString();
            liveHandlesFinal = finalStatus.LiveNativeHandles;

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "SOAK backend={0} cycles={1} seconds={2} handleBaseline={3} handles={4} allocs={5} frees={6} foreign={7} stale={8} pooled={9} managedGrowth={10} privateGrowth={11}",
                finalStatus.Backend, cycles, (int)elapsedSeconds,
                handleBaseline,
                liveHandlesFinal.HasValue ? liveHandlesFinal.Value.ToString(CultureInfo.InvariantCulture) : "n/a",
                alloc.Allocs, alloc.Frees, alloc.Foreign, alloc.Stale, pooledBytes, managedGrowth, privateGrowth));

            if (!failed && liveHandlesFinal.HasValue && handleBaseline >= 0 &&
                liveHandlesFinal.Value > handleBaseline + HandleTolerance)
            {
                failed = true;
                failureReason = "final live native handles exceeded baseline + tolerance";
            }
            if (alloc.Foreign != 0 || alloc.Stale != 0)
            {
                failed = true;
                failureReason ??= "allocator reported foreign or stale frees";
            }
            if (alloc.Allocs != alloc.Frees)
            {
                failed = true;
                failureReason ??= $"PersistentAllocator live allocations remain: allocs={alloc.Allocs} frees={alloc.Frees}";
            }
            if (privateGrowth > (long)maxGrowthMb * 1024 * 1024)
            {
                failed = true;
                failureReason ??= "private memory growth exceeded budget";
            }
            if (managedGrowth > (long)maxGrowthMb * 1024 * 1024)
            {
                failed = true;
                failureReason ??= "managed memory growth exceeded budget";
            }
            if (failed) Console.WriteLine("SOAK FAIL: invariant or memory-growth budget violated");
        }
        finally
        {
            JobScheduler.Shutdown();
        }

        PersistentAllocator.TrimPooledMemory();
        pooledAfterTrim = PersistentAllocator.PooledBytes;
        chunkReservedBeforeTrim = ChunkMemoryPool.ReservedBytes;
        ChunkMemoryPool.Trim();
        chunkReservedAfterTrim = ChunkMemoryPool.ReservedBytes;
        JobRuntimeStatus afterShutdown = JobScheduler.GetStatus();
        liveHandlesAfterShutdown = afterShutdown.LiveNativeHandles;
        if (!failed && afterShutdown.Backend != JobRuntimeBackend.Uninitialized)
        {
            failed = true;
            failureReason = "scheduler still reports " + afterShutdown.Backend + " after shutdown";
            Console.WriteLine("SOAK FAIL: " + failureReason);
        }
        if (!failed && afterShutdown.LiveNativeHandles.HasValue && afterShutdown.LiveNativeHandles.Value != 0)
        {
            failed = true;
            failureReason = "live native handles remain after shutdown = " + afterShutdown.LiveNativeHandles.Value;
            Console.WriteLine("SOAK FAIL: " + failureReason);
        }
        if (!failed && pooledAfterTrim != 0)
        {
            failed = true;
            failureReason = "pooled native bytes remain after TrimPooledMemory = " + pooledAfterTrim;
            Console.WriteLine("SOAK FAIL: " + failureReason);
        }
        if (!failed && chunkReservedAfterTrim != 0)
        {
            failed = true;
            failureReason = "chunk memory remains after ChunkMemoryPool.Trim = " + chunkReservedAfterTrim;
            Console.WriteLine("SOAK FAIL: " + failureReason);
        }

        if (reportPath != null)
        {
            WriteReport(reportPath, failed ? "FAIL" : "PASS", failureReason, backend, elapsedSeconds, seconds, cycles,
                maxGrowthMb, handleBaseline, liveHandlesFinal, liveHandlesAfterShutdown,
                allocAllocs, allocFrees, allocForeign, allocStale, pooledBytes, pooledAfterTrim,
                managedGrowth, privateGrowth, chunkReservedBeforeTrim, chunkReservedAfterTrim);
        }
        if (failed) return 1;
        Console.WriteLine("SOAK PASS");
        return 0;
    }

    private static void WriteReport(string path, string result, string reason, string backend,
        double elapsedSeconds, int requestedSeconds, int cycles, int maxGrowthMb,
        long handleBaseline, long? liveHandlesFinal, long? liveHandlesAfterShutdown,
        int allocs, int frees, int foreign, int stale, long pooledBytes, long pooledAfterTrim,
        long managedGrowthBytes, long privateGrowthBytes,
        long chunkReservedBeforeTrim, long chunkReservedAfterTrim)
    {
        static string Esc(string value) => (value ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"timestampUtc\": \"").Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)).Append("\",\n");
        sb.Append("  \"result\": \"").Append(Esc(result)).Append("\",\n");
        sb.Append("  \"reason\": \"").Append(Esc(reason)).Append("\",\n");
        sb.Append("  \"backend\": \"").Append(Esc(backend)).Append("\",\n");
        sb.Append("  \"elapsedSeconds\": ").Append(elapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append(",\n");
        sb.Append("  \"requestedSeconds\": ").Append(requestedSeconds).Append(",\n");
        sb.Append("  \"cycles\": ").Append(cycles).Append(",\n");
        sb.Append("  \"maxGrowthMb\": ").Append(maxGrowthMb).Append(",\n");
        sb.Append("  \"handleBaseline\": ").Append(handleBaseline).Append(",\n");
        sb.Append("  \"liveNativeHandlesFinal\": ").Append(liveHandlesFinal.HasValue ? liveHandlesFinal.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",\n");
        sb.Append("  \"liveNativeHandlesAfterShutdown\": ").Append(liveHandlesAfterShutdown.HasValue ? liveHandlesAfterShutdown.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",\n");
        sb.Append("  \"allocs\": ").Append(allocs).Append(",\n");
        sb.Append("  \"frees\": ").Append(frees).Append(",\n");
        sb.Append("  \"foreign\": ").Append(foreign).Append(",\n");
        sb.Append("  \"stale\": ").Append(stale).Append(",\n");
        sb.Append("  \"pooledBytes\": ").Append(pooledBytes).Append(",\n");
        sb.Append("  \"pooledBytesAfterTrim\": ").Append(pooledAfterTrim).Append(",\n");
        sb.Append("  \"managedGrowthBytes\": ").Append(managedGrowthBytes).Append(",\n");
        sb.Append("  \"privateGrowthBytes\": ").Append(privateGrowthBytes).Append(",\n");
        sb.Append("  \"chunkReservedBytesBeforeTrim\": ").Append(chunkReservedBeforeTrim).Append(",\n");
        sb.Append("  \"chunkReservedBytesAfterTrim\": ").Append(chunkReservedAfterTrim).Append("\n");
        sb.Append("}\n");
        string directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void RunCycle(int iteration, int entityCount)
    {
        using var world = new World("SoakWorld" + iteration);
        var manager = world.EntityManager;
        var entities = new Entity[entityCount];
        for (int i = 0; i < entityCount; i++)
        {
            Entity entity = manager.NewEntity(typeof(SoakPosition), typeof(SoakVelocity));
            manager.Set(entity, new SoakPosition { X = i * 0.5f });
            manager.Set(entity, new SoakVelocity { X = 1.0f });
            entities[i] = entity;
        }

        foreach (var chunk in world.Query<SoakPosition, SoakVelocity>())
        {
            Span<SoakPosition> positions = chunk.GetSpan0();
            ReadOnlySpan<SoakVelocity> velocities = chunk.GetReadOnlySpan1();
            for (int i = 0; i < chunk.Length; i++)
                positions[i].X += velocities[i].X;
        }

        var marked = new List<Entity>();
        for (int i = 0; i < entityCount; i += 3)
        {
            manager.AddComponent(entities[i], new SoakMarked { Value = i });
            marked.Add(entities[i]);
        }
        for (int i = 0; i < marked.Count; i += 2)
            manager.RemoveComponent<SoakMarked>(marked[i]);

        WorldSnapshot snapshot = world.TakeSnapshot();
        using (var restored = new World("SoakRestore" + iteration))
            restored.Restore(snapshot);

        for (int i = 0; i < entityCount; i++)
            manager.DestroyEntity(entities[i]);

        var values = new NativeArray<int>(4096, Allocator.TempJob);
        try
        {
            for (int i = 0; i < values.Length; i++) values[i] = i;
            new SoakAddJob { Values = values, Delta = 3 }.Schedule(values.Length, 64).Complete();
        }
        finally
        {
            values.Dispose();
        }
        RunContainerChurn();
    }

    private static void RunContainerChurn()
    {
        var list = new NativeList<int>(16, Allocator.Persistent);
        try
        {
            for (int i = 0; i < 64; i++) list.Add(i);
            for (int i = 0; i < 32; i++) list.RemoveAt(list.Length - 1);
        }
        finally { list.Dispose(); }

        var map = new NativeHashMap<int, int>(16, Allocator.Persistent);
        try
        {
            for (int i = 0; i < 64; i++) map.TryAdd(i, i * 3);
            for (int i = 0; i < 32; i++) map.Remove(i);
        }
        finally { map.Dispose(); }

        var queue = new NativeQueue<int>(Allocator.Persistent);
        try
        {
            for (int i = 0; i < 32; i++) queue.Enqueue(i);
            while (queue.TryDequeue(out _)) { }
        }
        finally { queue.Dispose(); }

        var ring = new NativeRingQueue<int>(16, Allocator.Persistent);
        try
        {
            for (int i = 0; i < 16; i++) ring.TryEnqueue(i);
            for (int i = 0; i < 16; i++) ring.TryDequeue(out _);
        }
        finally { ring.Dispose(); }

        var reference = new NativeReference<int>(7, Allocator.Persistent);
        try { _ = reference.Value; }
        finally { reference.Dispose(); }
    }
}
