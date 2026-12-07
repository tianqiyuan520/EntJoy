using System;
using System.Linq;
using System.Threading.Tasks;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 作业执行体内调用结构变更 API 必须快速失败并给出异常，而不是与主线程互等结构锁。
    /// 作业侧检查先于加锁：主线程持锁等待作业时，作业再去抢同一把锁会永久阻塞。
    /// </summary>
    public class StructuralMutationInJobTests
    {
        private struct MutatingJob : IJob
        {
            public EntityManager Manager;
            public Entity Target;
            public void Execute() => Manager.Set(Target, new Position { X = 1f });
        }

        [Fact]
        public void StructuralChangeInsideJob_FailsFastInsteadOfDeadlocking()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("MutationInJob");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));

            var job = new MutatingJob { Manager = em, Target = entity };
            var handle = JobScheduler.Schedule(ref job);

            Exception? failure = null;
            var waiter = Task.Run(() =>
            {
                try { handle.Complete(); }
                catch (Exception error) { failure = error; }
            });

            Assert.True(waiter.Wait(TimeSpan.FromSeconds(15)),
                "作业内的结构变更应快速失败，而不是永久等待结构锁。");
            Assert.NotNull(failure);
            var flat = failure as AggregateException;
            Assert.True(failure is InvalidOperationException || (flat != null && flat.InnerExceptions.Any(e => e is InvalidOperationException)),
                $"应透出结构变更被拒的 InvalidOperationException，实际：{failure}");
        }
    }
}
