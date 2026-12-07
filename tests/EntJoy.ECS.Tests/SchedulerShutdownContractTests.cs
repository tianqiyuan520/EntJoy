using System;
using System.Linq;
using System.Threading;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [CollectionDefinition(nameof(SchedulerLifecycleCollection), DisableParallelization = true)]
    public class SchedulerLifecycleCollection
    {
    }

    [Collection(nameof(SchedulerLifecycleCollection))]
    public class SchedulerShutdownContractTests
    {
        [Fact]
        public void RejectedShutdownFromJob_LeavesSchedulerRunning()
        {
            TestBackend.EnsureInitialized();
            using var completed = new EntJoy.Collections.NativeArray<int>(1);
            var request = new ShutdownFromJob { Completed = completed };
            JobScheduler.Schedule(ref request).Complete();
            Assert.Equal(1, completed[0]);
            Assert.True(JobScheduler.IsInitialized);
            JobScheduler.EnsureInitialized();
        }

        [Fact]
        public void CompleteFromExecutingJob_RejectsWaitWithoutConsumingHandle()
        {
            TestBackend.EnsureInitialized();
            var failure = new FailingJob { Index = 42 };
            var target = JobScheduler.Schedule(ref failure);
            Assert.True(SpinWait.SpinUntil(() => target.IsCompleted, TimeSpan.FromSeconds(5)));
            var wait = new CompleteFromJob { Target = target };
            var waiter = JobScheduler.Schedule(ref wait);
            try
            {
                var error = Assert.Throws<InvalidOperationException>(waiter.Complete);
                Assert.Contains("executing job", error.Message);
                Assert.Equal("42", Assert.Throws<InvalidOperationException>(target.Complete).Message);
            }
            finally { Record.Exception(target.Complete); }
        }

        private struct CompleteFromJob : IJob
        {
            public JobHandle Target;
            public void Execute() => Target.Complete();
        }

        [Fact]
        public void NativeCombination_ReportsEveryFailureAcrossNestedAndRepeatedHandles()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var jobs = new NativeJobHandle[13];
            for (int index = 0; index < jobs.Length; index++)
            {
                var job = new FailingJob { Index = index };
                jobs[index] = NativeJobScheduler.Schedule(ref job);
            }

            var branch = NativeJobScheduler.CombineDependencies(jobs);
            var root = NativeJobScheduler.CombineDependencies(branch, jobs[0], branch);
            var error = Assert.Throws<AggregateException>(() => NativeJobScheduler.Complete(ref root));
            Assert.Equal(Enumerable.Range(0, jobs.Length),
                error.InnerExceptions.Select(e => int.Parse(e.Message)).OrderBy(index => index));
            Assert.False(root.IsValid);
            Assert.False(branch.IsValid);
            Assert.All(jobs, handle => Assert.False(handle.IsValid));
            NativeJobScheduler.Complete(ref branch);
        }

        private struct FailingJob : IJob
        {
            public int Index;
            public void Execute() => throw new InvalidOperationException(Index.ToString());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CompletingADependentJobPreservesThePredecessorsFailure(bool combinePredecessor)
        {
            TestBackend.EnsureInitialized();
            var failure = new FailingJob { Index = 42 };
            var successor = new EmptyJob();
            var predecessor = JobScheduler.Schedule(ref failure);
            if (combinePredecessor)
                predecessor = JobHandle.CombineDependencies(predecessor, JobScheduler.Schedule(ref successor));
            var dependent = JobScheduler.Schedule(ref successor, predecessor);

            dependent.Complete();
            try
            {
                var error = Assert.Throws<InvalidOperationException>(predecessor.Complete);
                Assert.Equal("42", error.Message);
            }
            finally { Record.Exception(NativeJobScheduler.FlushRecordedExceptions); }
        }

        [Fact]
        public void CompletingTwoDependentJobsDoesNotConsumeCallerPredecessorHandle()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var predecessorJob = new EmptyJob();
            var successorJob = new EmptyJob();
            var predecessor = JobScheduler.Schedule(ref predecessorJob);
            var first = JobScheduler.Schedule(ref successorJob, predecessor);
            var second = JobScheduler.Schedule(ref successorJob, predecessor);

            first.Complete();
            Assert.False(predecessor.IsNull);
            second.Complete();

            Assert.False(predecessor.IsNull);
            predecessor.Complete();
        }

        [Fact]
        public void CompletingCombinedDependencyReleasesSuccessfulInputs()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var firstJob = new EmptyJob();
            var secondJob = new EmptyJob();
            var first = JobScheduler.Schedule(ref firstJob);
            var second = JobScheduler.Schedule(ref secondJob);
            var combined = JobHandle.CombineDependencies(first, second);

            combined.Complete();

            Assert.True(combined.IsNull);
            Assert.True(first.IsNull);
            Assert.True(second.IsNull);
            first.Complete();
            second.Complete();
        }

        [Fact]
        public void ReleasingFailedPredecessorAfterDependentCompletesReclaimsNativeState()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            Assert.True(NativeJobCore.TryGetLiveHandleStateCount(out long before));
            var predecessorJob = new FailingJob { Index = 43 };
            var successorJob = new EmptyJob();
            var predecessor = JobScheduler.Schedule(ref predecessorJob);
            var dependent = JobScheduler.Schedule(ref successorJob, predecessor);
            dependent.Complete();
            NativeJobScheduler.Release(predecessor._nativeHandle);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                NativeJobCore.TryGetLiveHandleStateCount(out long current);
                return current <= before;
            }, TimeSpan.FromSeconds(2)));
        }

        private struct EmptyJob : IJob
        {
            public void Execute() { }
        }

        [Fact]
        public void CombinationReportsSharedFailuresOnceAndSkipsObservedFailures()
        {
            TestBackend.EnsureInitialized();
            var first = new FailingJob { Index = 1 };
            var second = new FailingJob { Index = 2 };
            var third = new FailingJob { Index = 3 };
            var a = JobScheduler.Schedule(ref first);
            var b = JobScheduler.Schedule(ref second);
            var c = JobScheduler.Schedule(ref third);
            var branch = JobHandle.CombineDependencies(a, b, c);
            var root = JobHandle.CombineDependencies(branch, a, branch);

            Assert.Equal("3", Assert.Throws<InvalidOperationException>(c.Complete).Message);
            var failure = Assert.Throws<AggregateException>(root.Complete);
            Assert.Equal(new[] { "1", "2" }, failure.InnerExceptions.Select(error => error.Message).OrderBy(message => message));
            branch.Complete();
        }

        private struct ShutdownFromJob : IJob
        {
            public EntJoy.Collections.NativeArray<int> Completed;
            public void Execute()
            {
                JobScheduler.Shutdown();
                Completed[0] = 1;
            }
        }
    }
}
