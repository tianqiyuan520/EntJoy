using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.Collections;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests;

/// <summary>
/// 结构变更快路径靠 <c>_jobTrackingDirty</c> 一个标记判断「有没有在飞 Job」。标记必须能回到 0：
/// 停在 1 会让所有结构变更永久走慢路径（功能正确、性能静默退化）；停在 0 而实际有 Job 则更糟。
/// 这里钉住「调度后清除、完成后为空」这个往返。
/// </summary>
public sealed class JobTrackingIdleFlagTests
{
    private static ManualResetEventSlim s_frameEntered = null!;
    private static ManualResetEventSlim s_finishFrame = null!;
    private static AtomicSafetyHandle s_frameAllocation;

    [Fact]
    public async Task AnOverlappingFrameKeepsTempAliveUntilItExits()
    {
        using var entered = s_frameEntered = new ManualResetEventSlim();
        using var finish = s_finishFrame = new ManualResetEventSlim();
        using var activeWorld = new World("ActiveTempFrame");
        using var otherWorld = new World("OtherTempFrame");
        var activeRunner = new SystemRunner(activeWorld);
        activeRunner.RegisterSystem<TempFrameSystem>();
        var otherRunner = new SystemRunner(otherWorld);
        var activeFrame = Task.Run(activeRunner.Update);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            otherRunner.Update();
            Assert.True(SafetyHandleManager.IsLive(s_frameAllocation));
            Assert.Throws<InvalidOperationException>(TempAllocator.Reset);
        }
        finally
        {
            finish.Set();
            await activeFrame.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.False(SafetyHandleManager.IsLive(s_frameAllocation));
    }

    [Fact]
    public async Task AFrameWaitingForResetStartsAfterTheCallbackExits()
    {
        using var world = new World("WaitingForTempReset");
        var runner = new SystemRunner(world);
        using var resetEntered = new ManualResetEventSlim();
        using var allowResetToFinish = new ManualResetEventSlim();
        using var frameAttempted = new ManualResetEventSlim();
        var previous = TempAllocator.OnBeforeReset;
        TempAllocator.OnBeforeReset = () =>
        {
            TempAllocator.OnBeforeReset = previous;
            Assert.Throws<InvalidOperationException>(runner.Update);
            resetEntered.Set();
            Assert.True(allowResetToFinish.Wait(TimeSpan.FromSeconds(10)));
        };
        var reset = Task.Run(TempAllocator.Reset);
        Task frame = Task.CompletedTask;
        try
        {
            Assert.True(resetEntered.Wait(TimeSpan.FromSeconds(5)));
            frame = Task.Run(() => { frameAttempted.Set(); runner.Update(); });
            Assert.True(frameAttempted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(frame.Wait(TimeSpan.FromMilliseconds(100)));
            Assert.Throws<InvalidOperationException>(TempAllocator.Reset);
        }
        finally
        {
            allowResetToFinish.Set();
            try { await Task.WhenAll(reset, frame).WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { TempAllocator.OnBeforeReset = previous; }
        }
        Assert.Equal(1, runner.CurrentFrame);
    }

    [DisableAutoCreation]
    public struct TempFrameSystem : ISystem
    {
        public void OnUpdate()
        {
            s_frameAllocation = SafetyHandleManager.Allocate();
            TempAllocator.Alloc(sizeof(int), s_frameAllocation.Index);
            s_frameEntered.Set();
            if (!s_finishFrame.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }
    }

    public struct Position
    {
        public float X;
    }

    public struct TouchChunkJob : IJobChunk
    {
        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
        {
            var values = chunk.GetComponentDataSpan<Position>();
            for (int i = 0; i < values.Length; i++)
                values[i].X += 1f;
        }
    }

    [Fact]
    public void FlagReturnsToIdleAfterJobsComplete()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("JobTrackingIdleFlag");
        var em = world.EntityManager;

        Assert.True(em.JobTrackingIsIdle);

        for (int i = 0; i < 64; i++)
            em.NewEntity(typeof(Position));

        var query = new QueryBuilder().WithAll<Position>();
        new TouchChunkJob().Schedule(query).Complete();
        em.CompleteActiveJobs();

        Assert.True(em.JobTrackingIsIdle);

        for (int i = 0; i < 32; i++)
            em.NewEntity(typeof(Position));

        new TouchChunkJob().Schedule(query).Complete();
        em.CompleteActiveJobs();

        Assert.True(em.JobTrackingIsIdle);
    }

    private struct GatedJob : IJob
    {
        public ManualResetEventSlim Gate;
        public bool Fail;

        public void Execute()
        {
            if (!Gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            if (Fail) throw new InvalidOperationException("tracked-job-failure");
        }
    }

    [Fact]
    public void BarrierClearsTheDirtyFlagWhenTrackingWasAlreadyPruned()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("PrunedTracking");
        using var gate = new ManualResetEventSlim(true);
        var job = new GatedJob { Gate = gate };
        var handle = JobScheduler.Schedule(ref job);
        var manager = world.EntityManager;
        manager.TrackEntityJob(handle, null);
        handle.Complete();
        manager.TrackSystemDependency(default, isCombination: false);
        manager.CompleteActiveJobs();
        Assert.True(manager.JobTrackingIsIdle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BarrierDrainsJobsSubmittedByAJobItIsWaitingFor(bool acrossWorlds)
    {
        TestBackend.EnsureInitialized();
        using var other = new World("EarlierWorld");
        using var source = new World("SubmittingWorld");
        var destination = acrossWorlds ? other : source;
        destination.EntityManager.NewEntity(typeof(Position));

        using var markerGate = new ManualResetEventSlim(false);
        using var parentStarted = new ManualResetEventSlim(false);
        var markerJob = new GatedJob { Gate = markerGate };
        var marker = JobScheduler.Schedule(ref markerJob);
        var type = ComponentTypeManager.GetComponentType<Position>();
        source.EntityManager.SetLastWriter(type, marker);
        var submission = new SubmitDuringBarrier
        {
            Marker = source.EntityManager.GetLastWriter(type), Destination = destination, Started = parentStarted,
        };
        var parent = JobScheduler.Schedule(ref submission);
        source.EntityManager.TrackEntityJob(parent, null);
        markerGate.Set();

        try
        {
            // Keep the waiting parent off the caller's assist path.
            Assert.True(parentStarted.Wait(TimeSpan.FromSeconds(5)));
            var error = Assert.Throws<InvalidOperationException>(
                acrossWorlds ? TempAllocator.Reset : source.CompletePendingNativeEvents);
            Assert.Equal("late-job-failure", error.Message);
            Assert.True(source.EntityManager.JobTrackingIsIdle);
            Assert.True(destination.EntityManager.JobTrackingIsIdle);
        }
        finally
        {
            Record.Exception(source.CompletePendingNativeEvents);
            if (acrossWorlds) Record.Exception(destination.CompletePendingNativeEvents);
        }
    }

    private struct SubmitDuringBarrier : IJob
    {
        public JobHandle Marker;
        public World Destination;
        public ManualResetEventSlim Started;

        public void Execute()
        {
            Started.Set();
            // The barrier consumes the marker only after taking its snapshot of the job list.
            var marker = Marker;
            if (!SpinWait.SpinUntil(() => !marker._nativeHandle.IsValid && marker._managedHandle.IsExpired,
                    TimeSpan.FromSeconds(5))) throw new TimeoutException("The barrier never consumed the marker job.");
            new LateFailedChunkJob().Schedule(new QueryBuilder().WithAll<Position>(), Destination);
        }
    }

    private struct LateFailedChunkJob : IJobChunk
    {
        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
            => throw new InvalidOperationException("late-job-failure");
    }

    [Fact]
    public async Task TempResetWaitsForTheNextWorldAfterAnEarlierJobFails()
    {
        TestBackend.EnsureInitialized();
        using var first = new World("FailingWorld");
        using var second = new World("WaitingWorld");
        using var gate = new ManualResetEventSlim(false);
        using var failureGate = new ManualResetEventSlim(true);
        var failure = new GatedJob { Gate = failureGate, Fail = true };
        var sibling = new GatedJob { Gate = gate };
        first.EntityManager.TrackEntityJob(JobScheduler.Schedule(ref failure), null);
        var siblingHandle = JobScheduler.Schedule(ref sibling);
        second.EntityManager.TrackEntityJob(siblingHandle, null);
        var temp = SafetyHandleManager.Allocate();
        TempAllocator.Alloc(sizeof(int), temp.Index);

        var reset = Task.Run(() => Record.Exception(TempAllocator.Reset));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => first.EntityManager.JobTrackingIsIdle, TimeSpan.FromSeconds(5)));
            Assert.NotSame(reset, await Task.WhenAny(reset, Task.Delay(200)));
        }
        finally
        {
            gate.Set();
            await reset.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("tracked-job-failure", Assert.IsType<InvalidOperationException>(await reset).Message);
        Assert.True(siblingHandle.IsCompleted);
        Assert.True(second.EntityManager.JobTrackingIsIdle);
        Assert.False(SafetyHandleManager.IsLive(temp));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedFrameReleasesTempMemory(bool failDuringUpdate)
    {
        TestBackend.EnsureInitialized();
        using var world = new World("FailedFrame");
        using var gate = new ManualResetEventSlim(true);
        var runner = new SystemRunner(world);
        if (failDuringUpdate) runner.RegisterSystem<FailingSystem>();
        else
        {
            var job = new GatedJob { Gate = gate, Fail = true };
            world.EntityManager.TrackEntityJob(JobScheduler.Schedule(ref job), null);
        }
        var temp = SafetyHandleManager.Allocate();
        TempAllocator.Alloc(sizeof(int), temp.Index);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(runner.Update);
            Assert.Equal(failDuringUpdate ? "system-failure" : "tracked-job-failure", error.Message);
            Assert.False(SafetyHandleManager.IsLive(temp));
        }
        finally { TempAllocator.Reset(); }
    }

    [DisableAutoCreation]
    public struct FailingSystem : ISystem
    {
        public void OnUpdate() => throw new InvalidOperationException("system-failure");
    }

    [Fact]
    public void TempResetFromAJobKeepsAllocationsWhenTheBarrierRejectsIt()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("RejectedReset");
        var temp = SafetyHandleManager.Allocate();
        TempAllocator.Alloc(sizeof(int), temp.Index);
        try
        {
            var job = new ResetTempJob();
            var handle = JobScheduler.Schedule(ref job);
            Assert.Throws<InvalidOperationException>(handle.Complete);
            Assert.True(SafetyHandleManager.IsLive(temp));
        }
        finally { TempAllocator.Reset(); }
        Assert.False(SafetyHandleManager.IsLive(temp));
    }

    private struct ResetTempJob : IJob
    {
        public void Execute() => TempAllocator.Reset();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedBarrierDrainsAndClearsTrackedJobs(bool selective)
    {
        TestBackend.EnsureInitialized();
        using var gate = new ManualResetEventSlim(false);
        using var world = new World("FailedJobBarrier");
        var em = world.EntityManager;
        var entity = em.NewEntity(typeof(Position));
        var failure = new GatedJob { Gate = gate, Fail = true };
        var sibling = new GatedJob { Gate = gate };
        var failedHandle = JobScheduler.Schedule(ref failure);
        em.TrackEntityJob(failedHandle, null);
        var siblingHandle = JobScheduler.Schedule(ref sibling);
        em.TrackEntityJob(siblingHandle, null);
        gate.Set();

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (selective) em.DestroyEntity(entity);
            else world.CompletePendingNativeEvents();
        });

        Assert.Equal("tracked-job-failure", error.Message);
        Assert.True(siblingHandle.IsCompleted);
        Assert.True(em.JobTrackingIsIdle);
        Assert.Equal(1, em.LiveEntityCount);
        em.DestroyEntity(entity);
        Assert.Equal(0, em.LiveEntityCount);
    }

    [Fact]
    public void SchedulingAnotherJobPreservesAnUnobservedFailure()
    {
        TestBackend.EnsureInitialized();
        using var gate = new ManualResetEventSlim(true);
        using var world = new World("UnobservedJobFailure");
        var em = world.EntityManager;
        var failure = new GatedJob { Gate = gate, Fail = true };
        var failedHandle = JobScheduler.Schedule(ref failure);
        em.TrackEntityJob(failedHandle, null);
        Assert.True(SpinWait.SpinUntil(() => failedHandle.IsCompleted, TimeSpan.FromSeconds(5)));

        var next = new GatedJob { Gate = gate };
        var nextHandle = JobScheduler.Schedule(ref next);
        em.TrackEntityJob(nextHandle, null);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(world.CompletePendingNativeEvents);
            Assert.Equal("tracked-job-failure", error.Message);
            Assert.True(em.JobTrackingIsIdle);
        }
        finally
        {
            Record.Exception(() => failedHandle.Complete());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReleasingNativeSourcePreservesTrackedFailure(bool combined, bool releaseWhileRunning)
    {
        TestBackend.EnsureInitialized();
        if (!TestBackend.IsNative) return;

        using var gate = new ManualResetEventSlim(!releaseWhileRunning);
        using var world = new World("ReleasedJobFailure");
        var failure = new GatedJob { Gate = gate, Fail = true };
        var sibling = new GatedJob { Gate = gate };
        var failedJob = JobScheduler.Schedule(ref failure);
        var otherJob = combined ? JobScheduler.Schedule(ref sibling) : default;
        var source = combined ? JobHandle.CombineDependencies(failedJob, otherJob) : failedJob;
        try
        {
            world.EntityManager.TrackSystemDependency(source, isCombination: combined);
            if (releaseWhileRunning) Assert.False(source.IsCompleted);
            else Assert.True(SpinWait.SpinUntil(() => source.IsCompleted, TimeSpan.FromSeconds(5)));
            NativeJobScheduler.Release(source._nativeHandle);
            gate.Set();

            var error = Assert.Throws<InvalidOperationException>(world.CompletePendingNativeEvents);
            Assert.Equal("tracked-job-failure", error.Message);
            Assert.True(world.EntityManager.JobTrackingIsIdle);
        }
        finally
        {
            gate.Set();
            NativeJobScheduler.Release(failedJob._nativeHandle);
            NativeJobScheduler.Release(otherJob._nativeHandle);
        }
    }

    [Fact]
    public void UnobservedNativeFailureDoesNotKeepSuccessfulJobsTracked()
    {
        TestBackend.EnsureInitialized();
        if (!TestBackend.IsNative) return;

        using var gate = new ManualResetEventSlim(true);
        using var world = new World("NativeJobPruning");
        var failure = new GatedJob { Gate = gate, Fail = true };
        var success = new GatedJob { Gate = gate };
        var failed = JobScheduler.Schedule(ref failure);
        world.EntityManager.TrackEntityJob(failed, null);
        Assert.True(SpinWait.SpinUntil(() => failed.IsCompleted, TimeSpan.FromSeconds(5)));

        try
        {
            for (int i = 0; i < 8; i++)
            {
                var handle = JobScheduler.Schedule(ref success);
                world.EntityManager.TrackEntityJob(handle, null);
                Assert.True(SpinWait.SpinUntil(() => handle.IsCompleted, TimeSpan.FromSeconds(5)));
                Assert.Equal(2, world.EntityManager.UnscopedJobCount);
            }
            var error = Assert.Throws<InvalidOperationException>(world.CompletePendingNativeEvents);
            Assert.Equal("tracked-job-failure", error.Message);
            Assert.True(world.EntityManager.JobTrackingIsIdle);
        }
        finally { Record.Exception(world.CompletePendingNativeEvents); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisposeReleasesResourcesBeforeReportingJobFailure(bool disposeWorld)
    {
        TestBackend.EnsureInitialized();
        using var gate = new ManualResetEventSlim(true);
        using var world = new World("FailedJobDispose");
        var em = world.EntityManager;
        em.NewEntity(typeof(Position));
        var failure = new GatedJob { Gate = gate, Fail = true };
        var handle = JobScheduler.Schedule(ref failure);
        em.TrackEntityJob(handle, null);

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (disposeWorld) world.Dispose();
            else em.Dispose();
        });

        Assert.Equal("tracked-job-failure", error.Message);
        Assert.True(em.IsDisposed);
        Assert.Equal(0, em.LiveEntityCount);
        em.Dispose();
        if (disposeWorld) Assert.Throws<ObjectDisposedException>(world.NextFrameEvents);
    }

    [Fact]
    public async Task StructuralChangeWaitsForJobsAlreadyBeingCompletedByFrameBarrier()
    {
        TestBackend.EnsureInitialized();
        using var jobGate = new ManualResetEventSlim(false);
        using var world = new World("OverlappingJobBarriers");
        var em = world.EntityManager;
        var entity = em.NewEntity(typeof(Position));
        var job = new GatedJob { Gate = jobGate };
        var handle = JobScheduler.Schedule(ref job);
        em.TrackEntityJob(handle, null);
        var completionGate = typeof(EntityManager).GetField("_completionGate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(em)!;

        var frameBarrier = Task.Run(world.CompletePendingNativeEvents);
        Task<bool>? destroy = null;
        try
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                if (!Monitor.TryEnter(completionGate)) return true;
                Monitor.Exit(completionGate);
                return false;
            }, TimeSpan.FromSeconds(5)));

            var enteredDestroy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            destroy = Task.Run(() =>
            {
                enteredDestroy.SetResult();
                em.DestroyEntity(entity);
                return handle.IsCompleted;
            });
            await enteredDestroy.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(destroy, Task.Delay(200));
        }
        finally
        {
            jobGate.Set();
            await frameBarrier.WaitAsync(TimeSpan.FromSeconds(5));
            if (destroy != null) await destroy.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(await destroy!);
        Assert.Equal(0, em.LiveEntityCount);
    }
}
