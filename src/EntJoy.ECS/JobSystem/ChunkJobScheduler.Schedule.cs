using EntJoy.JobSystem;
using System;
using System.Runtime.InteropServices;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        private static void CompleteChangeFilterDependency(QueryBuilder query, ref JobHandle dependency)
        {
            if (!query.HasChangeFilter || dependency.IsNull) return;
            dependency.Complete();
            dependency = default;
        }

        private static void CompleteChangeFilterDependency(QueryBuilder query, ref NativeJobHandle? dependency)
        {
            if (!query.HasChangeFilter || !dependency.HasValue) return;
            var completed = dependency.Value;
            NativeJobScheduler.Complete(ref completed);
            dependency = null;
        }

        public static JobHandle ScheduleChunk<T>(ref T job, EntityManager entityManager, QueryBuilder query, JobHandle dependsOn = default, ComponentType[]? writtenComponents = null)
            where T : struct, IJobChunk
            => ScheduleChunkCore(ref job, entityManager, query, dependsOn, writtenComponents: writtenComponents);

        public static JobHandle ScheduleChunkWithWorkerCap<T>(ref T job, EntityManager entityManager, QueryBuilder query, int workerCap, JobHandle dependsOn = default, ComponentType[]? writtenComponents = null)
            where T : struct, IJobChunk
            => ScheduleChunkWithWorkerCapAndRangeSize(ref job, entityManager, query, workerCap, 0, dependsOn, writtenComponents);

        public static JobHandle ScheduleChunkWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, int workerCap, int rangeSize, JobHandle dependsOn = default, ComponentType[]? writtenComponents = null, World world = null)
            where T : struct, IJobChunk
            => ScheduleChunkCore(ref job, entityManager, query, dependsOn,
                workerCap: workerCap, rangeSize: rangeSize, writtenComponents: writtenComponents, world: world);

        // 生成代码的入口（消费方程序集调用）：可见性由绑定模板决定，收紧会让消费方无法编译。
        // 本节所有公开入口都经 SystemDependencyScope 继承并回写系统依赖：转译生成代码与泛型扩展走的是同一条语义。
        public static NativeJobHandle ScheduleChunkRangeRaw<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr rangeFuncPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
            => ScheduleEntityRangeRawWithWorkerCapAndRangeSize(ref job, entityManager, query, rangeFuncPtr,
                requiredComponentTypeIds, workerCap: 0, rangeSize: 0, dependsOn: dependsOn, world: world);

        public static NativeJobHandle ScheduleChunkRawWithWorkerCap<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
            => ScheduleChunkRawWithWorkerCapAndRangeSize(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, workerCap, rangeSize: 0, dependsOn: dependsOn, world: world);

        public static NativeJobHandle ScheduleChunkRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
        {
            var dependency = InheritAndValidateNativeDependency(dependsOn);
            var result = funcPtr == IntPtr.Zero
                ? ScheduleManagedChunkOnNative(ref job, entityManager, query, dependency, workerCap, rangeSize, null, world ?? World.DefaultWorld)
                : ScheduleNativeChunkRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependency, workerCap, rangeSize, world: world);
            return SystemDependencyScope.PublishNative(result, dependency);
        }

        public static NativeJobHandle ScheduleEntityRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
        {
            var input = InheritAndValidateNativeDependency(dependsOn);
            var handle = ScheduleNativeChunkRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, input, workerCap, rangeSize, world: world);
            return SystemDependencyScope.PublishNative(handle, input);
        }

        public static NativeJobHandle ScheduleEntityRangeRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
        {
            var input = InheritAndValidateNativeDependency(dependsOn);
            var handle = ScheduleNativeChunkRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, input, workerCap, rangeSize, world: world, rangeCallback: true);
            return SystemDependencyScope.PublishNative(handle, input);
        }

        public static NativeJobHandle ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
        {
            var input = InheritAndValidateNativeDependency(dependsOn);
            var handle = ScheduleNativeEntityBatchRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, input, workerCap, rangeSize, jobKind: NativeEcsJobKind.Chunk, world: world);
            return SystemDependencyScope.PublishNative(handle, input);
        }

        private static NativeJobHandle? InheritAndValidateNativeDependency(NativeJobHandle? dependsOn)
        {
            var input = SystemDependencyScope.InheritNative(dependsOn);
            using var lease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(input);
            return input;
        }

        private static JobHandle ScheduleChunkCore<T>(ref T job, EntityManager entityManager, QueryBuilder query,
            JobHandle dependsOn, int workerCap = 0, int rangeSize = 0, ComponentType[]? writtenComponents = null, World world = null)
            where T : struct, IJobChunk
        {
            JobScheduler.EnsureInitialized();
            var input = dependsOn = SystemDependencyScope.Inherit(dependsOn);
            bool nativeBackend = !NativeJobScheduler.UseFallback;
            input.ValidateScheduleDependency(nativeBackend);
            CompleteChangeFilterDependency(query, ref dependsOn);
            world ??= World.DefaultWorld;
            if (!nativeBackend)
                return SystemDependencyScope.Publish(
                    ScheduleChunkManagedFallback(ref job, entityManager, query, writtenComponents, dependsOn, world), input);

            var nativeDep = dependsOn._nativeHandle.IsValid ? (NativeJobHandle?)dependsOn._nativeHandle : null;
            var result = ScheduleManagedChunkOnNative(ref job, entityManager, query, nativeDep, workerCap, rangeSize, writtenComponents, world);
            return SystemDependencyScope.Publish(new JobHandle(result), input);
        }

        private static NativeJobHandle ScheduleManagedChunkOnNative<T>(ref T job, EntityManager entityManager, QueryBuilder query,
            NativeJobHandle? dependsOn, int workerCap, int rangeSize, ComponentType[]? writtenComponents, World world)
            where T : struct, IJobChunk
        {
            JobScheduler.EnsureInitialized();
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            CompleteChangeFilterDependency(query, ref dependsOn);
            var cache = GetManagedChunkScheduleCache(entityManager, query, out var cacheLease);
            if (cache.ChunkCount == 0) return dependsOn ?? default;

            var context = CreateChunkContextBlock(ref job, cache.ChunksPtr, cache.ChunkCount,
                null, cacheLease, world, chunkArray: cache.ManagedChunkArray, query: query);
            IntPtr handle;
            try
            {
                var callback = ChunkJobCallbacks.ChunkRangeDelegateCacheFor<T>.Cache;
                using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                handle = NativeChunkJobs.JobSystem_ScheduleChunkRangeJobEx(callback.FuncPtr, context, NativeChunkJobs.ChunkCleanupPtr,
                    cache.ChunksPtr, cache.ChunkCount, dependencyLease.Handle, ChunkScheduleMode.PublishAssist, workerCap, rangeSize, cache.LayoutId);
            }
            catch { NativeChunkJobs.ReleaseChunkContext(context, deliverEvents: false); throw; }
            return FinishChunkSubmission(handle, typeof(T), entityManager,
                query.HasRelationshipFilter ? null : cache.MatchingArchetypes, writtenComponents, context);
        }

        // 提交被拒（调度器未启动/正在关闭/句柄耗尽）时报错。提交被拒 ⇒ 原生未接管上下文，
        // 这里回收它再抛；提交成功之后的调用点不得再回收上下文（作业仍在写同一批缓冲）。
        private static void ThrowIfSubmissionRejected(IntPtr handle, IntPtr contextBlock)
        {
            if (handle != IntPtr.Zero) return;
            NativeChunkJobs.ReleaseChunkContext(contextBlock, deliverEvents: false);
            throw new InvalidOperationException(
                "Native chunk job submission was rejected (scheduler not started, shutting down, or handle allocation failed).");
        }
        // 原生提交的统一收尾：接受后登记作业名并挂上依赖追踪。
        // 提交之后的记账失败不再回收上下文：句柄已归原生所有，回收会让在飞作业写到已归还的内存。
        private static NativeJobHandle FinishChunkSubmission(IntPtr handle, Type jobType,
            EntityManager entityManager, Archetype[]? archetypes, ComponentType[]? writtenComponents, IntPtr contextBlock)
        {
            ThrowIfSubmissionRejected(handle, contextBlock);

            NativeJobCore.RegisterScheduledJobName(handle, jobType.Name);
            return TrackEntityJob(entityManager, FromNative(handle), archetypes, writtenComponents);
        }

        private static NativeJobHandle ScheduleNativeChunkRawCore<T>(ref T job, EntityManager entityManager, QueryBuilder query,
            IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, int workerCap, int rangeSize,
            World world, bool rangeCallback = false, ChunkScheduleMode mode = ChunkScheduleMode.PublishAssist)
            where T : struct
        {
            JobScheduler.EnsureInitialized();
            using var queryLease = mode == ChunkScheduleMode.ImmediateNative
                ? entityManager.EnterQueryIteration()
                : entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query, nativeRaw: true);
            CompleteChangeFilterDependency(query, ref dependsOn);
            if (funcPtr == IntPtr.Zero)
                throw new ArgumentException("Native chunk scheduling requires a function pointer.", nameof(funcPtr));

            bool synchronousLease = mode == ChunkScheduleMode.ImmediateNative && !dependsOn.HasValue;
            var cache = GetRawChunkScheduleCache(entityManager, query, requiredComponentTypeIds, out var lease, synchronousLease);
            if (cache.ChunkCount == 0) return dependsOn ?? default;

            try
            {
                var context = CreateChunkContextBlock(ref job, cache.ChunksPtr, cache.ChunkCount,
                    requiredComponentTypeIds, lease, world ?? World.DefaultWorld);
                IntPtr handle;
                try
                {
                    using var dependency = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = rangeCallback
                        ? NativeChunkJobs.JobSystem_ScheduleChunkRangeJobEx(funcPtr, context, NativeChunkJobs.ChunkCleanupPtr, cache.ChunksPtr,
                            cache.ChunkCount, dependency.Handle, mode, workerCap, rangeSize, cache.LayoutId)
                        : NativeChunkJobs.JobSystem_ScheduleChunkJobEx(funcPtr, context, NativeChunkJobs.ChunkCleanupPtr, cache.ChunksPtr,
                            cache.ChunkCount, dependency.Handle, mode, workerCap, rangeSize, cache.LayoutId);
                }
                catch { NativeChunkJobs.ReleaseChunkContext(context, deliverEvents: false); throw; }
                if (synchronousLease)
                {
                    ThrowIfSubmissionRejected(handle, context);
                    var completed = new NativeJobHandle(handle);
                    NativeJobScheduler.Complete(ref completed);
                    return default;
                }
                return FinishChunkSubmission(handle, typeof(T), entityManager,
                    query.HasRelationshipFilter ? null : cache.MatchingArchetypes, null, context);
            }
            finally { if (synchronousLease) cache.ReleaseLease(); }
        }

        private static NativeJobHandle ScheduleNativeEntityBatchRawCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, int workerCap, int rangeSize, bool useScheduleAndComplete = false, ChunkScheduleMode? forcedMode = null, NativeEcsJobKind jobKind = NativeEcsJobKind.Entity, World world = null)
            where T : struct
        {
            JobScheduler.EnsureInitialized();
            using var queryLease = useScheduleAndComplete
                ? entityManager.EnterQueryIteration()
                : entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query, nativeRaw: true);
            CompleteChangeFilterDependency(query, ref dependsOn);
            if (funcPtr == IntPtr.Zero)
                throw new ArgumentException("Native entity batch raw scheduling requires a function pointer.", nameof(funcPtr));

            // 多 World 支持：绑定本次调度的 World（drain 写回正确 EventStream）
            world ??= World.DefaultWorld;

            // 诊断（CSharpPhaseDiag.Enable()）：C# 调度侧四段细分计时。
            //    采样窗口关闭后连时间戳都不取（Sampling=false）， 诊断对稳态零影响。
            bool cDiag = CSharpPhaseDiag.Sampling("chunk.cache+hash");   // Sampling 内部已含 Enabled
            long d0 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            long d1 = 0, d2 = 0, d3 = 0;

            var mode = forcedMode ?? ChunkScheduleMode.PublishAssist;
            bool synchronousLease = useScheduleAndComplete && mode == ChunkScheduleMode.ImmediateNative && !dependsOn.HasValue;
            var cache = GetEntityBatchScheduleCache(entityManager, query, requiredComponentTypeIds, out var cacheLease, synchronousLease);
            if (cache.BatchCount == 0)
            {
                cacheLease?.Dispose();
                return dependsOn ?? default;
            }
            try
            {
                d1 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

                var contextBlock = CreateChunkContextBlock(ref job, null, cache.BatchCount, requiredComponentTypeIds, cacheLease, world);
                d2 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                // 无依赖的同步 Entity 作业直接执行，避免创建状态和句柄。
                if (synchronousLease && jobKind != NativeEcsJobKind.Chunk)
                {
                    try
                    {
                        if (NativeChunkJobs.JobSystem_RunEntityBatchSyncEx(
                            funcPtr, contextBlock, cache.BatchesPtr, cache.BatchCount, jobKind, cache.LayoutId) == IntPtr.Zero)
                            throw NativeChunkJobs.GetSyncRunError() ?? new InvalidOperationException("Native chunk job failed.");
                        return default;
                    }
                    finally { NativeChunkJobs.ReleaseChunkContext(contextBlock, deliverEvents: true); }
                }

                IntPtr handle;
                try
                {
                    using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = useScheduleAndComplete
                        ? NativeChunkJobs.JobSystem_ScheduleAndCompleteEntityBatchJobEx(funcPtr, contextBlock, IntPtr.Zero, cache.BatchesPtr, cache.BatchCount, dependencyLease.Handle, mode, workerCap, rangeSize, jobKind, cache.LayoutId)
                        : NativeChunkJobs.JobSystem_ScheduleEntityBatchJobEx(funcPtr, contextBlock, NativeChunkJobs.ChunkCleanupPtr, cache.BatchesPtr, cache.BatchCount, dependencyLease.Handle, mode, workerCap, rangeSize, jobKind, cache.LayoutId);
                }
                catch { NativeChunkJobs.ReleaseChunkContext(contextBlock, deliverEvents: false); throw; }
                if (useScheduleAndComplete)
                {
                    Exception? error = handle == IntPtr.Zero ? NativeChunkJobs.GetSyncRunError() : null;
                    try { NativeChunkJobs.ReleaseChunkContext(contextBlock, deliverEvents: true); }
                    finally { if (handle != IntPtr.Zero) NativeJobCore.JobSystem_ReleaseHandle(handle); }
                    if (handle == IntPtr.Zero)
                        throw error ?? new InvalidOperationException("Native chunk job submission was rejected.");
                    return default;
                }
                ThrowIfSubmissionRejected(handle, contextBlock);

                d3 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                NativeJobCore.RegisterScheduledJobName(handle, typeof(T).Name);
                var ret = TrackEntityJob(entityManager, FromNative(handle));
                if (cDiag)
                {
                    // 必须经 CSharpPhaseDiag 攒窗口输出：直接 Console.WriteLine 会落进外层计时区，
                    // 把派发读数放大一个量级。
                    CSharpPhaseDiag.Add("chunk.cache+hash", us(d1 - d0));
                    CSharpPhaseDiag.Add("chunk.contextBlock", us(d2 - d1));
                    CSharpPhaseDiag.Add("chunk.PInvoke", us(d3 - d2));
                    CSharpPhaseDiag.Add("chunk.track+return", us(CSharpPhaseDiag.Now() - d3));
                }
                return ret;
            }
            finally { if (synchronousLease) cache.ReleaseLease(); }

            static double us(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }


        /// <summary>
        /// 同步执行 [NativeTranspile] IJobChunk：以 ImmediateNative 模式提交（C++ 侧主线程直接执行，
        /// 无 worker 唤醒），并一步完成（无需显式 Complete）。等价于 Run 的零调度开销版本。
        /// </summary>
        public static void RunChunkImmediate<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, World world = null)
            where T : struct
        {
            using var mutation = entityManager.BeginStructuralMutation();
            SystemDependencyScope.WaitForPending();
            entityManager.CompleteActiveJobs();
            ScheduleNativeEntityBatchRawCore(
                ref job, entityManager, query, funcPtr, requiredComponentTypeIds,
                null, workerCap: 0, rangeSize: 0,
                useScheduleAndComplete: true, forcedMode: ChunkScheduleMode.ImmediateNative,
                jobKind: NativeEcsJobKind.Chunk, world: world);
        }

        /// <summary>
        /// 同步执行 [NativeTranspile] IJobChunk（ISPC 后端）：经 ChunkRange 路径以 ImmediateNative 提交。
        /// </summary>
        public static void RunChunkRangeImmediate<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, World world = null)
            where T : struct
        {
            using var mutation = entityManager.BeginStructuralMutation();
            SystemDependencyScope.WaitForPending();
            entityManager.CompleteActiveJobs();
            ScheduleNativeChunkRawCore(
                ref job, entityManager, query, funcPtr, requiredComponentTypeIds,
                null, workerCap: 0, rangeSize: 0,
                world: world, rangeCallback: true, mode: ChunkScheduleMode.ImmediateNative);
        }

    }
}
