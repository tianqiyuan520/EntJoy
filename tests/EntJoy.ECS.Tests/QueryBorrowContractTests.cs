using System;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests;

/// <summary>
/// 查询结果在所有构建配置中校验借用有效性。
/// 迭代期间的结构变更走 <see cref="DeferredCommandBuffer"/>。
/// </summary>
public class QueryBorrowContractTests
{
    private struct Pos { public int X; }
    private struct Vel { public int X; }
    private struct Tag { }

    private struct StructuralChangeForEach : IEntityForEach<Pos, Vel>
    {
        public EntityManager Manager;
        public Entity Target;
        public int Calls;

        public void Execute(ref Pos pos, ref Vel vel)
        {
            Calls++;
            if (Calls == 1) Manager.AddComponent(Target, default(Tag));
        }
    }

    private struct StructuralChangeJob : IJobChunk
    {
        public EntityManager Manager;
        public RunProbe Probe;

        public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
        {
            Probe.Calls++;
            Manager.NewEntity(typeof(Pos));
        }
    }

    private sealed class RunProbe
    {
        public int Calls;
    }

    [Fact]
    public void ChunkViewExpiresWhenIterationEnds()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowStale");
        var em = world.EntityManager;
        em.CreateEntities(8, typeof(Pos), typeof(Vel));

        var it = world.Query<Pos, Vel>().GetEnumerator();
        Assert.True(it.MoveNext());
        var current = it.Current;

        Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(Pos)));
        it.Dispose();
        em.NewEntity(typeof(Pos));

        Exception staleViewError = null;
        try { _ = current.Count; }
        catch (Exception error) { staleViewError = error; }
        Assert.IsType<InvalidOperationException>(staleViewError);
    }

    [Fact]
    public void DeferredStructuralChangeDuringIterationIsApplied()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowDeferred");
        var em = world.EntityManager;
        em.CreateEntities(4, typeof(Pos));

        int before = 0;
        foreach (var chunk in world.Query<Pos>()) before += chunk.Count;

        using (var ecb = new DeferredCommandBuffer())
        {
            foreach (var chunk in world.Query<Pos>())
                for (int i = 0; i < chunk.Count; i++) ecb.CreateEntity(typeof(Pos));
            ecb.Playback(em);
        }

        int after = 0;
        foreach (var chunk in world.Query<Pos>()) after += chunk.Count;

        Assert.Equal(before * 2, after);
    }

    [Fact]
    public void DeferredPlaybackInsideQueryIsRejectedWithoutConsumingCommands()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowDeferredPlayback");
        var em = world.EntityManager;
        em.CreateEntities(2, typeof(Pos));
        using var commands = new DeferredCommandBuffer();
        commands.CreateEntity(typeof(Pos));
        var iterator = world.Query<Pos>().GetEnumerator();
        Assert.True(iterator.MoveNext());

        Assert.Throws<InvalidOperationException>(() => commands.Playback(em));
        iterator.Dispose();
        commands.Playback(em);

        int count = 0;
        foreach (var chunk in world.Query<Pos>()) count += chunk.Count;
        Assert.Equal(3, count);
    }

    [Fact]
    public void QueryLease_ReleasesOnBreakAndException()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowLeaseExit");
        var em = world.EntityManager;
        em.CreateEntities(4, typeof(Pos));

        foreach (var _ in world.Query<Pos>()) break;
        em.NewEntity(typeof(Pos));

        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var _ in world.Query<Pos>()) throw new InvalidOperationException("stop");
        });
        em.NewEntity(typeof(Pos));
    }

    [Fact]
    public void QueryLease_RejectsExternalStructuralChangeBeforeWrite()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowExternalChange");
        var em = world.EntityManager;
        var before = em.EntityCount;
        var iterator = world.Query<Pos>().GetEnumerator();

        Exception error = null;
        var worker = new System.Threading.Thread(() => error = Record.Exception(() => em.NewEntity(typeof(Pos))));
        worker.Start();
        worker.Join();

        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(before, em.EntityCount);
        iterator.Dispose();
    }

    [Fact]
    public void StructuralMutationGate_RejectsJobRegistrationUntilReleased()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowScheduleGate");
        var em = world.EntityManager;

        using (em.BeginStructuralMutation())
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                using var lease = em.EnterScheduledQueryIteration();
            });

            Exception queryError = null;
            var worker = new System.Threading.Thread(() =>
                queryError = Record.Exception(() =>
                {
                    using var lease = em.EnterQueryIteration();
                }));
            worker.Start();
            worker.Join();
            Assert.IsType<InvalidOperationException>(queryError);

            using var localLease = em.EnterQueryIteration();
            localLease.Validate();
        }

        using var scheduledLease = em.EnterScheduledQueryIteration();
        scheduledLease.Validate();
    }

    [Fact]
    public void ChangedMaskClearIsRejectedDuringQueryIteration()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowChangedMaskClear");
        var em = world.EntityManager;
        em.NewEntity(typeof(Pos));
        var iterator = world.Query<Pos>().GetEnumerator();

        Assert.Throws<InvalidOperationException>(() => em.ClearAllChangedBitMasks());

        iterator.Dispose();
        em.ClearAllChangedBitMasks();
    }

    [Fact]
    public void QueryLease_DisposingAnEnumeratorCopyRejectsSiblingAccess()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowLeaseCopy");
        world.EntityManager.CreateEntities(8, typeof(Pos));
        var iterator = world.Query<Pos>().GetEnumerator();
        Assert.True(iterator.MoveNext());
        var copy = iterator;

        copy.Dispose();
        Exception moveNextError = null;
        try { iterator.MoveNext(); }
        catch (InvalidOperationException exception) { moveNextError = exception; }
        Assert.IsType<InvalidOperationException>(moveNextError);

        Exception currentError = null;
        try { _ = iterator.Current.Count; }
        catch (InvalidOperationException exception) { currentError = exception; }
        Assert.IsType<InvalidOperationException>(currentError);

        iterator.Dispose();
        world.EntityManager.NewEntity(typeof(Pos));
    }

    [Fact]
    public void GeneratedQueryEnumeratorCopy_RejectsAccessAfterLeaseEnds()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowGeneratedLeaseCopy");
        world.EntityManager.CreateEntities(8, typeof(Pos), typeof(Vel), typeof(Tag));
        var iterator = world.Query<Pos, Vel, Tag>().GetEnumerator();
        Assert.True(iterator.MoveNext());
        var copy = iterator;

        copy.Dispose();

        Exception moveNextError = null;
        try { iterator.MoveNext(); }
        catch (InvalidOperationException exception) { moveNextError = exception; }
        Assert.IsType<InvalidOperationException>(moveNextError);

        Exception currentError = null;
        try { _ = iterator.Current.Count; }
        catch (InvalidOperationException exception) { currentError = exception; }
        Assert.IsType<InvalidOperationException>(currentError);

        iterator.Dispose();
        world.EntityManager.NewEntity(typeof(Pos));
    }

    [Fact]
    public void SynchronousChunkRunRejectsStructuralChangeDuringTraversal()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowSynchronousRun");
        var em = world.EntityManager;
        em.CreateEntities(2, typeof(Pos));
        var probe = new RunProbe();
        var job = new StructuralChangeJob { Manager = em, Probe = probe };

        Assert.Throws<InvalidOperationException>(() => job.Run(new QueryBuilder().WithAll<Pos>(), world));

        Assert.Equal(1, probe.Calls);
        Assert.Equal(2, em.LiveEntityCount);
    }

#if DEBUG
    [Fact]
    public void ChunkForEachRejectsStructuralChangeBeforeNextCallback()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("BorrowForEach");
        var em = world.EntityManager;
        var entities = em.CreateEntities(2, typeof(Pos), typeof(Vel));
        var body = new StructuralChangeForEach { Manager = em, Target = entities[1] };

        Assert.Throws<InvalidOperationException>(() =>
        {
            world.QueryChunks<Pos, Vel>().ForEach(ref body);
        });
        Assert.Equal(1, body.Calls);
    }
#endif
}
