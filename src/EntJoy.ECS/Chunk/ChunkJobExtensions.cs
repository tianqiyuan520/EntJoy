using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using System;

namespace EntJoy.ECS.JobSystem
{
    /// <summary>
    /// IJobChunk 的调度扩展：依赖 World/EntityManager/QueryBuilder，因此留在 EntJoy.ECS；
    /// 纯 IJob 族的调度见 EntJoy.Jobs 的 JobExtensions。
    /// </summary>
    public static class ChunkJobExtensions
    {
        /// <summary>调度 IJobChunk（world 默认 <see cref="World.DefaultWorld"/>）。</summary>
        public static JobHandle Schedule<T>(this T job, QueryBuilder query,
            World world = null,
            JobHandle dependsOn = default,
            ComponentType[]? writtenComponents = null) where T : struct, IJobChunk
            => ScheduleCore(ref job, query, world, dependsOn, writtenComponents, workerCap: 0);

        /// <summary>调度 IJobChunk 并限制 worker 数（world 默认 <see cref="World.DefaultWorld"/>）。</summary>
        public static JobHandle ScheduleWithWorkerCap<T>(this T job, QueryBuilder query, int workerCap,
            World world = null,
            JobHandle dependsOn = default,
            ComponentType[]? writtenComponents = null) where T : struct, IJobChunk
            => ScheduleCore(ref job, query, world, dependsOn, writtenComponents, workerCap);

        // 依赖继承与回写由 ChunkJobScheduler 的公开入口统一处理（见 SystemDependencyScope），
        // 这里只负责解析 World，避免两条入口各写一份上下文逻辑。
        private static JobHandle ScheduleCore<T>(ref T job, QueryBuilder query, World world,
            JobHandle dependsOn, ComponentType[]? writtenComponents, int workerCap) where T : struct, IJobChunk
        {
            world ??= World.DefaultWorld;
            if (world == null) throw new InvalidOperationException("No active World found.");

            return ChunkJobScheduler.ScheduleChunkWithWorkerCapAndRangeSize(
                ref job, world.EntityManager, query, Math.Max(0, workerCap), rangeSize: 0,
                dependsOn: dependsOn, writtenComponents: writtenComponents, world: world);
        }

        /// <summary>同步执行 IJobChunk（无调度开销）。</summary>
        public static unsafe void Run<T>(this T job, QueryBuilder query, World world = null) where T : struct, IJobChunk
        {
            ChunkJobCollector.ValidateJobQuery(query);
            world ??= World.DefaultWorld;
            if (world == null) throw new InvalidOperationException("No active World found.");
            var entityManager = world.EntityManager;
            using var mutation = entityManager.BeginStructuralMutation();
            SystemDependencyScope.WaitForPending();
            entityManager.CompleteActiveJobs();
            var previousWorld = World.DefaultWorld;
            World.DefaultWorld = world;
            try { ChunkJobScheduler.ExecuteOnQuery(ref job, entityManager, query); }
            finally { World.DefaultWorld = previousWorld; }
        }
    }
}
