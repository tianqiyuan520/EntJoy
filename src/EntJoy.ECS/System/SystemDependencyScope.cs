using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    /// <summary>
    /// 系统内调度的依赖收口。系统执行期间（<see cref="SystemExecutionContext.IsActive"/>）调用方未显式传依赖时，
    /// 调度继承上下文已累积的依赖。显式依赖控制本次调度，系统仍保留所有调度分支。
    /// </summary>
    internal static class SystemDependencyScope
    {
        // Complete may execute a job on the system thread. That job is outside OnUpdate's scope.
        private static bool IsActive => SystemExecutionContext.EntityManager != null && !NativeJobScheduler.IsExecutingJob;

        internal static JobHandle Inherit(JobHandle dependsOn)
        {
            // 失效的原生句柄不算空依赖：保留它交给调度入口拒绝，不能悄悄替换成上下文依赖。
            if (!dependsOn.IsNull || dependsOn.HasNativeHandle || !IsActive) return dependsOn;
            return SystemExecutionContext.Dependency;
        }

        internal static JobHandle Publish(JobHandle handle, JobHandle input)
        {
            if (IsActive && !handle.IsNull && !handle.Equals(input))
            {
                var previous = SystemExecutionContext.Dependency;
                var outgoing = previous.Equals(input) ? handle : Merge(previous, handle);
                if (!outgoing.Equals(handle) && !outgoing.Equals(previous))
                    SystemExecutionContext.EntityManager!.TrackSystemDependency(outgoing, isCombination: true);
                SystemExecutionContext.Dependency = outgoing;
            }
            return handle;
        }

        internal static NativeJobHandle? InheritNative(NativeJobHandle? dependsOn)
        {
            if ((dependsOn.HasValue && dependsOn.Value.Slot != System.IntPtr.Zero) || !IsActive) return dependsOn;
            var context = SystemExecutionContext.Dependency;
            return context._nativeHandle.IsValid ? context._nativeHandle : null;
        }

        /// <summary>
        /// 同步执行（Run / Immediate）前等待系统已累积的依赖：在主线程直接执行的作业不能与在飞作业并发写同一批块。
        /// </summary>
        internal static void WaitForPending(JobHandle explicitDependency = default)
        {
            if (!IsActive)
            {
                explicitDependency.Complete();
                return;
            }

            var dependency = Merge(SystemExecutionContext.Dependency, explicitDependency);
            try { dependency.Complete(); }
            finally { SystemExecutionContext.Dependency = default; }
        }

        internal static NativeJobHandle PublishNative(NativeJobHandle handle, NativeJobHandle? input)
        {
            Publish(new JobHandle(handle), new JobHandle(input.GetValueOrDefault()));
            return handle;
        }

        private static JobHandle Merge(JobHandle first, JobHandle second)
        {
            if (first.IsNull) return second;
            if (second.IsNull || first.Equals(second)) return first;
            return JobHandle.CombineDependencies(first, second);
        }
    }
}
