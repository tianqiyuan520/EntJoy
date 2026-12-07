using System;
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
