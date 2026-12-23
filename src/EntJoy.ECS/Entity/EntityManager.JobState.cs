using System.Collections.Generic;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        private readonly object _activeJobLock = new();

        private sealed class TrackedJob
        {
            internal readonly JobHandle Source;
            internal readonly JobHandle Handle;

            internal TrackedJob(JobHandle source, JobHandle handle)
            {
                Source = source;
                Handle = handle;
            }
        }

        private readonly List<TrackedJob> _activeJobs = new();
        // archetype 归属未知的 Job（无法证明它不触碰目标 archetype），结构性变更必须保守等待。
        // 现实来源：native entity-batch（IJobEntity/IJobChunk 的 raw 路径）注册时不带 archetypes。
        private readonly List<TrackedJob> _unscopedJobs = new();
        private readonly Dictionary<int, List<TrackedJob>> _archetypeJobs = new(); // Per-Archetype Job Tracking
        private readonly Dictionary<TrackedJob, ComponentType[]> _jobWrittenComponents = new(); // Job → written components
        private readonly Dictionary<JobHandle, TrackedJob> _trackedJobsBySource = new();

        // 系统间依赖跟踪：组件类型 Id → 最后写入它的 Job（帧内跨系统传播，DOTS EntityDependencyManager 语义）。
        // 由 SystemRunner 在每个系统结束后按 [Write] 声明维护；CompleteActiveJobs（全量）后清空。
        private readonly Dictionary<int, TrackedJob> _lastWritePerComponent = new();
        // 每种组件的读作业在写系统入站时统一合并。读系统可以并行。
        private readonly Dictionary<int, List<TrackedJob>> _lastReadPerComponent = new();
    }
}
