using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using EntJoy.JobSystem;
using EntJoy.JobSystem.Managed;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [Collection(nameof(SchedulerLifecycleCollection))]
    public class ManagedRangeSchedulingTests
    {
        private struct MutableJob : IJobParallelFor
        {
            public int Counter;
            public int[] Values;
            public void Execute(int index) => Values[index] = ++Counter;
        }

        private struct FaultingJob : IJobParallelFor
        {
            public int[] Visits;
            public void Execute(int index)
            {
                Interlocked.Increment(ref Visits[index]);
                if (index == 17) throw new InvalidOperationException("expected");
            }
        }

        private struct BlockingJob : IJob
        {
            public CountdownEvent Started;
            public ManualResetEventSlim Release;
            public void Execute()
            {
                Started.Signal();
                if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
        }

        private struct OneBlockedIndexJob : IJobParallelFor
        {
            public int[] Visits;
            public ManualResetEventSlim Blocked;
            public ManualResetEventSlim Release;
            public CountdownEvent OthersFinished;

            public void Execute(int index)
            {
                Interlocked.Increment(ref Visits[index]);
                if (index == 1024)
                {
                    Blocked.Set();
                    if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                else OthersFinished.Signal();
            }
        }

        private static void WithScheduler(Action action)
        {
            var field = typeof(ManagedJobScheduler).GetField("_isInitialized", BindingFlags.Static | BindingFlags.NonPublic);
            bool owned = !(bool)field.GetValue(null);
            ManagedJobScheduler.Initialize(2);
            try { action(); }
            finally { if (owned) ManagedJobScheduler.Shutdown(); }
        }

        private struct FailingDependencyJob : IJob
        {
            public void Execute() => throw new InvalidOperationException("dep-boom");
        }

        private struct NoopJob : IJob
        {
            public void Execute() { }
        }

        private struct NoopParallelJob : IJobParallelFor
        {
            public void Execute(int index) { }
        }

        private struct DependencyProbeJob : IJob
        {
            public int Node;
            public int[] State, Visits, Failures, Dependencies;

            public void Execute()
            {
                for (int i = 0; i < Dependencies.Length; i++)
                    if (Volatile.Read(ref State[Dependencies[i]]) == 0)
                        Interlocked.Increment(ref Failures[0]);
                Volatile.Write(ref State[Node], 1);
                Interlocked.Increment(ref Visits[Node]);
            }
        }

        // 上游 job 的异常留在它自己的句柄上：下游不继承、上游不被吞（与 native 后端同一语义）
        [Fact]
        public void DependencyException_StaysOnThrowingJob()
        {
            WithScheduler(() =>
            {
                var failing = new FailingDependencyJob();
                var dep = ManagedJobScheduler.Schedule(ref failing);
                var noop = new NoopJob();
                var dependent = ManagedJobScheduler.Schedule(ref noop, dep);

                // 异常归属抛出它的 job：上游自己的句柄抛出，下游不继承。
                var depEx = Assert.Throws<InvalidOperationException>(() => dep.Complete());
                Assert.Equal("dep-boom", depEx.Message);
                dependent.Complete(); // 依赖方不继承上游异常（与 native 后端同一语义）
            });
        }

        [Fact]
        public void ExpiredDependency_IsRejectedAcrossScheduleEntryPoints()
        {
            WithScheduler(() =>
            {
                var noop = new NoopJob();
                var expired = ManagedJobScheduler.Schedule(ref noop);
                expired.Complete();
                Assert.True(expired.IsExpired);

                bool threwDirect = false;
                bool threwParallel = false;
                bool threwEmpty = false;
                try { var handle = ManagedJobScheduler.Schedule(ref noop, expired); handle.Complete(); }
                catch (InvalidOperationException error) { threwDirect = error.Message.Contains("no longer valid"); }
                var parallel = new NoopParallelJob();
                try { var handle = ManagedJobScheduler.Schedule(ref parallel, 4, 1, expired); handle.Complete(); }
                catch (InvalidOperationException error) { threwParallel = error.Message.Contains("no longer valid"); }
                try { var handle = ManagedJobScheduler.Schedule(ref parallel, 0, 1, expired); handle.Complete(); }
                catch (InvalidOperationException error) { threwEmpty = error.Message.Contains("no longer valid"); }
                Assert.True(threwDirect);
                Assert.True(threwParallel);
                Assert.True(threwEmpty);

                var valid = ManagedJobScheduler.Schedule(ref noop);
                try
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        ManagedJobHandle.CombineDependencies(new[] { expired, valid }));
                }
                finally { valid.Complete(); }

                var after = ManagedJobScheduler.Schedule(ref noop);
                after.Complete();
            });
        }

        [Fact]
        public void AutoReturnedCompletedDependency_RemainsUsableForLaterSchedules()
        {
            WithScheduler(() =>
            {
                var noop = new NoopJob();
                var root = ManagedJobScheduler.Schedule(ref noop);
                var first = ManagedJobScheduler.Schedule(ref noop, root);
                Assert.True(SpinWait.SpinUntil(() => root.IsExpired, TimeSpan.FromSeconds(10)),
                    "root should complete and auto-return after its first dependent is registered");

                var second = ManagedJobScheduler.Schedule(ref noop, root);
                first.Complete();
                second.Complete();
            });
        }

        [Fact]
        public void RandomizedDependencyScheduling_PreservesOrderingAndExactlyOnce()
        {
            WithScheduler(() =>
            {
                foreach (int seed in new[] { 1, 17, 97, 1234 })
                {
                    var random = new Random(seed);
                    const int maxNodes = 160;
                    var state = new int[maxNodes];
                    var visits = new int[maxNodes];
                    var failures = new int[1];
                    var active = new List<(ManagedJobHandle Handle, int Node)>(maxNodes);
                    int nextNode = 0;

                    for (int operation = 0; operation < 120; operation++)
                    {
                        if (active.Count != 0 && random.Next(100) < 15)
                        {
                            int completed = random.Next(active.Count);
                            active[completed].Handle.Complete();
                            active.RemoveAt(completed);
                            continue;
                        }

                        int dependencyCount = 0;
                        if (active.Count >= 2 && random.Next(100) < 30)
                            dependencyCount = random.Next(2, Math.Min(4, active.Count) + 1);
                        else if (active.Count != 0 && random.Next(100) < 60)
                            dependencyCount = 1;

                        ManagedJobHandle dependency = default;
                        int[] dependencies = Array.Empty<int>();
                        if (dependencyCount == 1)
                        {
                            int picked = random.Next(active.Count);
                            dependency = active[picked].Handle;
                            dependencies = new[] { active[picked].Node };
                        }
                        else if (dependencyCount > 1)
                        {
                            var picks = new List<int>(dependencyCount);
                            while (picks.Count < dependencyCount)
                            {
                                int picked = random.Next(active.Count);
                                if (!picks.Contains(picked)) picks.Add(picked);
                            }
                            var handles = new ManagedJobHandle[dependencyCount];
                            dependencies = new int[dependencyCount];
                            for (int i = 0; i < dependencyCount; i++)
                            {
                                handles[i] = active[picks[i]].Handle;
                                dependencies[i] = active[picks[i]].Node;
                            }
                            dependency = ManagedJobHandle.CombineDependencies(handles);
                        }

                        int node = nextNode++;
                        var job = new DependencyProbeJob
                        {
                            Node = node, State = state, Visits = visits, Failures = failures, Dependencies = dependencies
                        };
                        var handle = dependencyCount == 0
                            ? ManagedJobScheduler.Schedule(ref job)
                            : ManagedJobScheduler.Schedule(ref job, dependency);
                        active.Add((handle, node));
                    }

                    foreach (var entry in active) entry.Handle.Complete();
                    Assert.Equal(0, failures[0]);
                    for (int node = 0; node < nextNode; node++)
                        Assert.Equal(1, visits[node]);
                }
            });
        }

        [Fact]
        public void SubmissionDuringShutdown_ReturnsDefaultHandleWithoutThrowing()
        {
            var initialized = typeof(ManagedJobScheduler).GetField("_isInitialized", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(initialized);
            // 共享调度器由测试后端持有本测试不接管其生命周期。
            if ((bool)initialized.GetValue(null)) return;

            ManagedJobScheduler.Initialize(2);
            bool shutdown = false;
            using var started = new CountdownEvent(1);
            using var release = new ManualResetEventSlim(false);
            bool sawDefault = false;
            Exception submitterError = null;
            Thread submitter = null;
            try
            {
                var blocker = new BlockingJob { Started = started, Release = release };
                var blockerHandle = ManagedJobScheduler.Schedule(ref blocker);
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                submitter = new Thread(() =>
                {
                    try
                    {
                        var noop = new NoopJob();
                        while (true)
                        {
                            var handle = ManagedJobScheduler.Schedule(ref noop);
                            if (handle.Completion == null)
                            {
                                sawDefault = true;
                                break;
                            }
                            handle.Complete();
                        }
                    }
                    catch (Exception error) { submitterError = error; }
                    finally { release.Set(); }
                }) { IsBackground = true };
                submitter.Start();

                ManagedJobScheduler.Shutdown();
                shutdown = true;
                Assert.True(submitter.Join(TimeSpan.FromSeconds(3)), "submitter did not observe shutdown");
                Assert.Null(submitterError);
                Assert.True(sawDefault);
                Record.Exception(blockerHandle.Complete);
            }
            finally
            {
                release.Set();
                if (!shutdown) Record.Exception(ManagedJobScheduler.Shutdown);
                if (submitter != null && submitter.IsAlive) submitter.Join(TimeSpan.FromSeconds(3));
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(64)]
        public void RangeTokens_PreserveStructCopiesAtLogicalBatchBoundaries(int batch)
        {
            WithScheduler(() =>
            {
                var values = new int[4099];
                var job = new MutableJob { Values = values };
                ManagedJobScheduler.Schedule(ref job, values.Length, batch).Complete();
                for (int i = 0; i < values.Length; i++) Assert.Equal(i % batch + 1, values[i]);
            });
        }

        [Fact]
        public void AThrowingTile_DoesNotSkipOtherLogicalTiles()
        {
            WithScheduler(() =>
            {
                var visits = new int[113];
                var job = new FaultingJob { Visits = visits };
                var handle = ManagedJobScheduler.Schedule(ref job, visits.Length, 7);
                Assert.Throws<InvalidOperationException>(() => handle.Complete());
                for (int i = 0; i < visits.Length; i++)
                    Assert.Equal(i >= 18 && i <= 20 ? 0 : 1, visits[i]);
            });
        }

        [Fact]
        public void ABlockedIndex_DoesNotHoldTheRestOfItsSlice()
        {
            WithScheduler(() =>
            {
                var visits = new int[4096];
                using var blocked = new ManualResetEventSlim(false);
                using var release = new ManualResetEventSlim(false);
                using var othersFinished = new CountdownEvent(visits.Length - 1);
                var job = new OneBlockedIndexJob
                {
                    Visits = visits, Blocked = blocked, Release = release,
                    OthersFinished = othersFinished
                };
                var handle = ManagedJobScheduler.Schedule(ref job, visits.Length, 1);
                try
                {
                    Assert.True(blocked.Wait(TimeSpan.FromSeconds(5)));
                    Assert.True(othersFinished.Wait(TimeSpan.FromSeconds(5)));
                    Assert.False(handle.IsCompleted);
                }
                finally
                {
                    release.Set();
                    handle.Complete();
                }
                foreach (int visit in visits) Assert.Equal(1, visit);
            });
        }

        [Fact]
        public void CallerAssist_ExecutesQueuedWorkWhileAllWorkersAreBusy()
        {
            WithScheduler(() =>
            {
                var scheduler = typeof(ManagedJobScheduler);
                int workers = (int)scheduler.GetField("_workerCount", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                using var started = new CountdownEvent(workers);
                using var release = new ManualResetEventSlim(false);
                var blockers = new ManagedJobHandle[workers];
                Thread caller = null;
                try
                {
                    for (int i = 0; i < workers; i++)
                    {
                        var blocker = new BlockingJob { Started = started, Release = release };
                        blockers[i] = ManagedJobScheduler.Schedule(ref blocker);
                    }
                    Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                    var visits = new int[1];
                    var job = new VisitJob { Visits = visits };
                    var handle = ManagedJobScheduler.Schedule(ref job);
                    Exception error = null;
                    caller = new Thread(() =>
                    {
                        try { handle.Complete(); }
                        catch (Exception exception) { error = exception; }
                    }) { IsBackground = true };
                    caller.Start();
                    Assert.True(caller.Join(TimeSpan.FromSeconds(3)));
                    Assert.Null(error);
                    Assert.Equal(1, visits[0]);
                }
                finally
                {
                    release.Set();
                    foreach (var blocker in blockers) blocker.Complete();
                    caller?.Join(TimeSpan.FromSeconds(3));
                }
            });
        }

        [Fact]
        public void AWaiter_StopsWhenItsCompletionSlotChangesOwner()
        {
            WithScheduler(() =>
            {
                var first = ManagedJobScheduler.RentCompletion();
                int generation = first.Generation;
                ManagedCompletion second = null;
                int secondGeneration = 0;
                bool returned = false;
                using var entered = new ManualResetEventSlim(false);
                using var finished = new ManualResetEventSlim(false);
                var waiter = new Thread(() =>
                {
                    entered.Set();
                    ManagedJobScheduler.CompleteSchedule(first, generation);
                    finished.Set();
                }) { IsBackground = true };
                try
                {
                    waiter.Start();
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
                    Assert.False(finished.IsSet);
                    ManagedJobScheduler.ReturnCompletion(first, generation);
                    returned = true;
                    second = ManagedJobScheduler.RentCompletion();
                    secondGeneration = second.Generation;
                    Assert.Same(first, second);
                    Assert.True(finished.Wait(TimeSpan.FromSeconds(3)));
                    Assert.False(second.IsCompleted);
                }
                finally
                {
                    if (second != null)
                    {
                        second.Signal();
                        waiter.Join(TimeSpan.FromSeconds(3));
                        ManagedJobScheduler.ReturnCompletion(second, secondGeneration);
                    }
                    else if (!returned)
                    {
                        first.Signal();
                        waiter.Join(TimeSpan.FromSeconds(3));
                        ManagedJobScheduler.ReturnCompletion(first, generation);
                    }
                }
            });
        }

        [Fact]
        public void ConcurrentPublishers_ExecuteEachJobOnce()
        {
            WithScheduler(() =>
            {
                const int producers = 4, jobsPerProducer = 16384;
                var visits = new int[producers * jobsPerProducer];
                var threads = new Thread[producers];
                var failures = new Exception[producers];
                using var start = new ManualResetEventSlim(false);

                for (int i = 0; i < producers; i++)
                {
                    int publisher = i;
                    threads[i] = new Thread(() =>
                    {
                        try
                        {
                            start.Wait();
                            int first = publisher * jobsPerProducer;
                            var batch = new ManagedJobHandle[32];
                            for (int offset = 0; offset < jobsPerProducer; offset += batch.Length)
                            {
                                for (int index = 0; index < batch.Length; index++)
                                {
                                    var job = new VisitJob { Visits = visits, Index = first + offset + index };
                                    batch[index] = ManagedJobScheduler.Schedule(ref job);
                                }
                                foreach (var handle in batch) handle.Complete();
                            }
                        }
                        catch (Exception exception) { failures[publisher] = exception; }
                    }) { IsBackground = true };
                    threads[i].Start();
                }
                start.Set();
                foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
                Assert.All(failures, Assert.Null);
                Assert.All(visits, count => Assert.Equal(1, count));
            });
        }

        private struct VisitJob : IJob
        {
            public int[] Visits;
            public int Index;
            public void Execute() => Interlocked.Increment(ref Visits[Index]);
        }
    }
}
