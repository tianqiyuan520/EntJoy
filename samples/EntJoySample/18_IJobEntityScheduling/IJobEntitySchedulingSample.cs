using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace EntJoySample.IJobEntityScheduling
{
    public struct SchedPosition : IComponentData
    {
        public float Value;
    }

    [NativeTranspile(Target = BackendTarget.Cpp)]
    public struct SchedShiftJob : IJobEntity
    {
        public float Delta;

        public void Execute(Entity entity, ref SchedPosition position)
        {
            position.Value += Delta;

        }
    }

    public static class IJobEntitySchedulingSample
    {
        public static void Main()
        {
            JobScheduler.Initialize(new JobConfig { Workers = 2 });
            try
            {
                Console.WriteLine($"Scheduler: {(JobScheduler.IsNative ? "native" : "managed")}; transpiled jobs: {NativeJobScheduler.CanUseTranspiledJobs}");
                Run();
            }
            finally
            {
                JobScheduler.Shutdown();
            }
        }

        private static void Run()
        {
            using var world = new World("IJobEntityScheduling");
            var entityManager = world.EntityManager;
            Entity entity = entityManager.NewEntity(typeof(SchedPosition));

            entityManager.ClearAllChangedBitMasks();
            var query = new QueryBuilder().WithAll<SchedPosition>();
            // 第二个作业依赖第一个，确保同一组件上的两次写入按顺序执行。
            var first = new SchedShiftJob { Delta = 1f }.Schedule(query, world);
            var second = new SchedShiftJob { Delta = 2f }.Schedule(query, world, dependsOn: first);
            second.Complete();
            first.Complete();

            float value = entityManager.GetComponent<SchedPosition>(entity).Value;
            // 两次作业写的是同一个实体，变更查询只返回一行。
            int changed = 0;
            foreach (var chunk in world.Query<SchedPosition>(query.WithChanged<SchedPosition>())) changed += chunk.Count;
            if (value != 3f || changed != 1)
                throw new InvalidOperationException($"Expected value 3 and one changed row. Got value {value} and {changed} changed rows.");
            Console.WriteLine($"IJobEntity: Value={value}, changed rows={changed}");
        }
    }
}
