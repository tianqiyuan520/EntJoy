using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

internal static class BackendDispatchFixture
{
    internal static void Run(string expected)
    {
        string actual = NativeJobScheduler.CanUseTranspiledJobs ? "generated" : JobScheduler.IsNative ? "core" : "managed";
        if (actual != expected) throw new InvalidOperationException($"Expected {expected}, got {actual}.");

        using var world = new World("BackendDispatch");
        var em = world.EntityManager;
        var entity = em.NewEntity(typeof(ReadLinkOutput));
        var entityQuery = new QueryBuilder().WithAll<ReadLinkOutput>();
        var entityJob = new RelationMaskEntityCpp();
        entityJob.Run(entityQuery, world);
        var first = entityJob.Schedule(entityQuery, world);
        var second = entityJob.ScheduleWithWorkerCap(entityQuery, 1, world, first);
        entityJob.ScheduleWithWorkerCapAndRangeSize(entityQuery, 1, 2, world, second).Complete();
        Require(4, em.GetComponent<ReadLinkOutput>(entity).Value, "IJobEntity");

        var chunkEntity = em.NewEntity(typeof(MaskValue));
        var chunkQuery = new QueryBuilder().WithAll<MaskValue>();
        var chunkJob = new ChunkMaskJob();
        NativeExports.RunImmediate_ChunkMaskJob_ED86F1CB0AB658C8(ref chunkJob, chunkQuery, world);
        CheckChunk("IJobChunk.Run");
        NativeExports.Schedule_ChunkMaskJob_ED86F1CB0AB658C8(ref chunkJob, chunkQuery, world: world).Complete();
        CheckChunk("IJobChunk.Schedule");
        NativeExports.ScheduleWithWorkerCap_ChunkMaskJob_ED86F1CB0AB658C8(ref chunkJob, chunkQuery, 1, world: world).Complete();
        CheckChunk("IJobChunk.ScheduleWithWorkerCap");
        NativeExports.ScheduleWithWorkerCapAndRangeSize_ChunkMaskJob_ED86F1CB0AB658C8(ref chunkJob, chunkQuery, 1, 2, world: world).Complete();
        CheckChunk("IJobChunk.ScheduleWithWorkerCapAndRangeSize");
        CheckEmptyChunkDependency(world, chunkJob);
        if (actual == "generated") CheckEmptyChunkDependency(world, chunkJob, compact: true);

        using var output = new NativeArray<int>(9, Allocator.Persistent);
        using var visits = new NativeArray<int>(9, Allocator.Persistent);
        var single = new UserFieldMutationJob { Output = output };
        single.Run();
        Require(3, output[0], "IJob.Run");
        single.Schedule().Complete();
        Require(27, output[8], "IJob.Schedule");

        var batch = new BatchFillJob { Out = output, Visits = visits };
        batch.Run(output.Length);
        Require(9, output[8], "IJobParallelForBatch.Run");
        batch.Schedule(output.Length, 3).Complete();
        for (int i = 0; i < visits.Length; i++) Require(2, visits[i], "IJobParallelForBatch.Schedule");
        CheckShutdown();
        if (actual == "managed") CheckRetiredDependencies();
        Console.WriteLine($"PASS: generated entry points on {actual}");

        void CheckChunk(string operation)
        {
            Require(110, em.GetComponent<MaskValue>(chunkEntity).Number, operation);
            em.SetComponent(chunkEntity, new MaskValue());
        }
    }

    private static void CheckShutdown()
    {
        JobScheduler.Shutdown();
        if (JobScheduler.IsInitialized) throw new InvalidOperationException("Shutdown did not stop the scheduler.");
        bool rejected = false;
        try { JobScheduler.EnsureInitialized(); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("Submission implicitly restarted the scheduler.");
        JobScheduler.Initialize(2);
        if (!JobScheduler.IsInitialized) throw new InvalidOperationException("Explicit initialization did not restart the scheduler.");
    }

    private static void Require(int expected, int actual, string operation)
    {
        if (expected != actual) throw new InvalidOperationException($"{operation}: expected {expected}, got {actual}.");
    }

    private static void CheckEmptyChunkDependency(World world, ChunkMaskJob job, bool compact = false)
    {
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var gate = new GateJob { Started = started, Release = release };
        var input = JobScheduler.Schedule(ref gate);
        JobHandle output = default;
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Dependency did not start.");
            var empty = new QueryBuilder().WithAll<MaskValue, ReadLinkOutput>();
            output = compact
                ? new JobHandle(ChunkJobScheduler.ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize(
                    ref job, world.EntityManager, empty, GeneratedExports.EntityBatchAdapter<ChunkMaskJob>(),
                    [ComponentTypeManager.GetComponentType(typeof(MaskValue)).Id], 1, 1, input._nativeHandle, world))
                : NativeExports.Schedule_ChunkMaskJob_ED86F1CB0AB658C8(ref job, empty, input, world);
            if (output.IsCompleted) throw new InvalidOperationException("An empty chunk job lost its pending dependency.");
        }
        finally
        {
            release.Set();
            output.Complete();
            input.Complete();
        }
    }

    private static void CheckRetiredDependencies()
    {
        var noop = new EmptyContextJob();
        foreach (bool parallel in new[] { false, true })
        {
            var previous = JobScheduler.Schedule(ref noop);
            CheckShutdown();
            using var started = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var gate = new GateJob { Started = started, Release = release };
            var running = parallel ? JobScheduler.ScheduleParallelFor(ref gate, 1, 1, previous)
                : JobScheduler.Schedule(ref gate, previous);
            JobHandle next = default;
            try
            {
                if (!started.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Restarted job did not run.");
                next = JobScheduler.Schedule(ref noop);
                if (running.IsCompleted)
                    throw new InvalidOperationException("An expired dependency retired a running job's completion.");
            }
            finally
            {
                release.Set();
                running.Complete();
                next.Complete();
            }
        }
        Console.WriteLine("PASS: managed serial and parallel jobs ignore dependencies from a retired scheduler.");
    }

    private struct GateJob : IJob, IJobParallelFor
    {
        public ManualResetEventSlim Started, Release;
        public void Execute() => Execute(0);
        public void Execute(int index)
        {
            Started.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Job gate timed out.");
        }
    }
}
