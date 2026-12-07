using System;
using System.Threading;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 系统依赖收口的不变量：系统内未显式传依赖时继承上下文，显式依赖优先，调度结果回写上下文。
    /// 泛型扩展与转译生成代码的 Raw 入口都只经这里读写上下文，所以这两条不变量覆盖两条调度路径。
    /// </summary>
    public class SystemDependencyScopeTests
    {
        private struct NoopJob : IJob { public void Execute() { } }
        private struct GatedJob : IJob
        {
            public ManualResetEventSlim Started;
            public ManualResetEventSlim Gate;
            public void Execute()
            {
                Started.Set();
                if (!Gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The test did not release the job.");
            }
        }

        [Fact]
        public void Inherit_OutsideSystemContext_ReturnsInputUnchanged()
        {
            TestBackend.EnsureInitialized();
            var previousEntities = SystemExecutionContext.EntityManager;
            try
            {
                SystemExecutionContext.EntityManager = null;
                Assert.True(SystemDependencyScope.Inherit(default).IsNull);

                var job = new NoopJob();
                var scheduled = JobScheduler.Schedule(ref job);
                Assert.Equal(scheduled, SystemDependencyScope.Inherit(scheduled));
                scheduled.Complete();
            }
            finally { SystemExecutionContext.EntityManager = previousEntities; }
        }

        [Fact]
        public void Inherit_InheritsWhenNull_ExplicitWins_AndPublishWritesBack()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("SystemDependencyScope");
            var first = new NoopJob();
            var contextDependency = JobScheduler.Schedule(ref first);
            var second = new NoopJob();
            var explicitDependency = JobScheduler.Schedule(ref second);

            var previousEntities = SystemExecutionContext.EntityManager;
            var wasDependency = SystemExecutionContext.Dependency;
            try
            {
                SystemExecutionContext.EntityManager = world.EntityManager;
                SystemExecutionContext.Dependency = contextDependency;

                // 未显式传依赖 ⇒ 继承上下文。
                Assert.Equal(contextDependency, SystemDependencyScope.Inherit(default));
                // 显式依赖优先，不回退到上下文。
                Assert.Equal(explicitDependency, SystemDependencyScope.Inherit(explicitDependency));

                // 调度后回写：后续调度据此串在本作业之后。
                SystemDependencyScope.Publish(explicitDependency, contextDependency);
                Assert.Equal(explicitDependency, SystemExecutionContext.Dependency);
            }
            finally
            {
                SystemExecutionContext.EntityManager = previousEntities;
                SystemExecutionContext.Dependency = wasDependency;
            }

            contextDependency.Complete();
            explicitDependency.Complete();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ExplicitSchedule_PreservesEarlierBranch(bool emptyQuery)
        {
            TestBackend.EnsureInitialized();
            using var started = new ManualResetEventSlim(false);
            using var gate = new ManualResetEventSlim(false);
            using var world = new World("IndependentSystemBranches");
            world.EntityManager.NewEntity(typeof(Position));
            var slow = new GatedJob { Started = started, Gate = gate };
            var first = JobScheduler.Schedule(ref slow);
            var noop = new NoopJob();
            var input = JobScheduler.Schedule(ref noop);
            var previousEntities = SystemExecutionContext.EntityManager;
            var previousDependency = SystemExecutionContext.Dependency;
            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                SystemExecutionContext.EntityManager = world.EntityManager;
                SystemExecutionContext.Dependency = first;
                var query = emptyQuery ? new QueryBuilder().WithAll<Velocity>() : new QueryBuilder().WithAll<Position>();
                var branch = new NoopChunkJob().Schedule(query, world, input);
                branch.Complete();

                Assert.False(SystemExecutionContext.Dependency.IsCompleted);
                if (emptyQuery) Assert.Equal(first, SystemExecutionContext.Dependency);
            }
            finally
            {
                gate.Set();
                SystemExecutionContext.Dependency = previousDependency;
                SystemExecutionContext.EntityManager = previousEntities;
                first.Complete();
                input.Complete();
            }
        }

        private struct NoopChunkJob : IJobChunk
        {
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask) { }
        }

        [Fact]
        public void AssistedJob_DoesNotInheritOrReplaceTheSystemsDependency()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AssistedJobScope");
            var noop = new NoopJob();
            var incoming = JobScheduler.Schedule(ref noop);
            var result = JobScheduler.Schedule(ref noop);
            var previousEntities = SystemExecutionContext.EntityManager;
            var previousDependency = SystemExecutionContext.Dependency;
            try
            {
                SystemExecutionContext.EntityManager = world.EntityManager;
                SystemExecutionContext.Dependency = incoming;
                NativeJobCore.EnterJobExecution();
                try
                {
                    Assert.True(SystemDependencyScope.Inherit(default).IsNull);
                    Assert.Equal(result, SystemDependencyScope.Publish(result, default));
                    Assert.Equal(incoming, SystemExecutionContext.Dependency);
                }
                finally { NativeJobCore.ExitJobExecution(); }
            }
            finally
            {
                SystemExecutionContext.Dependency = previousDependency;
                SystemExecutionContext.EntityManager = previousEntities;
                incoming.Complete();
                result.Complete();
            }
        }
    }
}
