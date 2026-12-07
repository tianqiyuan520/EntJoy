using EntJoy.JobSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        public static JobHandle ScheduleChunk<T>(ref T job, EntityManager entityManager, QueryBuilder query, JobHandle dependsOn = default, ComponentType[]? writtenComponents = null)
            where T : struct, IJobChunk
            => ScheduleChunkCore(ref job, entityManager, query, IntPtr.Zero, null, dependsOn, writtenComponents: writtenComponents);

        public static JobHandle ScheduleChunkWithWorkerCap<T>(ref T job, EntityManager entityManager, QueryBuilder query, int workerCap, JobHandle dependsOn = default, ComponentType[]? writtenComponents = null)
            where T : struct, IJobChunk
            => ScheduleChunkCore(ref job, entityManager, query, IntPtr.Zero, null, dependsOn, workerCap: workerCap, writtenComponents: writtenComponents);

        // 生成代码的入口（消费方程序集调用）：可见性由绑定模板决定，收紧会让消费方无法编译。
        public static NativeJobHandle ScheduleChunkRangeRaw<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr rangeFuncPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
            => ScheduleNativeChunkRangeRawCore(
                ref job, entityManager, query, rangeFuncPtr,
                requiredComponentTypeIds, dependsOn, workerCap: 0, rangeSize: 0, world: world);

        public static NativeJobHandle ScheduleChunkRawWithWorkerCap<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
            => ScheduleChunkNativeCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependsOn, workerCap: workerCap, world: world);

        public static NativeJobHandle ScheduleChunkRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
            => ScheduleChunkNativeCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependsOn, workerCap: workerCap, rangeSize: rangeSize, world: world);

        public static NativeJobHandle ScheduleEntityRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
            => ScheduleNativeChunkRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependsOn, workerCap, rangeSize, world: world);

        public static NativeJobHandle ScheduleEntityRangeRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct
            => ScheduleNativeChunkRangeRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependsOn, workerCap, rangeSize, world: world);

        public static NativeJobHandle ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, int workerCap, int rangeSize, NativeJobHandle? dependsOn = null, World world = null)
            where T : struct, IJobChunk
            => ScheduleNativeEntityBatchRawCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, dependsOn, workerCap, rangeSize, jobKind: NativeEcsJobKind.Chunk, world: world);

        private static JobHandle ScheduleChunkCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, JobHandle dependsOn, ChunkScheduleMode? forcedMode = null, int workerCap = 0, int rangeSize = 0, ComponentType[]? writtenComponents = null, World world = null)
            where T : struct, IJobChunk
        {
            // 异步提交需要 worker：未初始化时先启动，否则作业会静默不执行。
            JobScheduler.EnsureInitialized();

            // Managed fallback（NativeDll 不可用时）：纯 C# 路径，无回调
            if (NativeJobScheduler.UseFallback)
            {
                world ??= World.DefaultWorld;
                return ScheduleChunkManagedFallback(ref job, entityManager, query, writtenComponents, dependsOn, world);
            }

            // C++ 路径
            var nativeDep = dependsOn._nativeHandle.IsValid ? (NativeJobHandle?)dependsOn._nativeHandle : null;
            var result = ScheduleChunkNativeCore(ref job, entityManager, query, funcPtr, requiredComponentTypeIds, nativeDep, forcedMode, workerCap, rangeSize, writtenComponents, world);
            return new JobHandle(result);
        }

        private static NativeJobHandle ScheduleChunkNativeCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, ChunkScheduleMode? forcedMode = null, int workerCap = 0, int rangeSize = 0, ComponentType[]? writtenComponents = null, World world = null)
            where T : struct, IJobChunk
        {
            // 异步提交需要 worker：未初始化时先启动，否则作业静默不执行。
            JobScheduler.EnsureInitialized();
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            // 多 World 支持：绑定本次调度的 World
            world ??= World.DefaultWorld;
            // Event Buffer: 按需分配
            Type jobType = typeof(T);
            List<EventBufferHeader>? evtHeaders = null;
            if (EventMetaCache.TryGetValue(jobType, out var evtMeta) && evtMeta.Count > 0)
                evtHeaders = AllocateEventBuffers(jobType);

            var allEnabledTypes = query.AllEnabled;
            bool hasEnabledFilter = allEnabledTypes != null && allEnabledTypes.Length > 0;
            bool canUseRawCache = funcPtr != IntPtr.Zero;
            if (canUseRawCache &&
                TryGetRawChunkScheduleCache(entityManager, query, requiredComponentTypeIds, out var rawCache, out var rawCacheLease) &&
                rawCache.ChunkCount > 0)
            {
                var mode = forcedMode ?? ChunkScheduleMode.PublishAssist;
                var rawContextBlock = CreateChunkContextBlock(ref job, rawCache.ChunksPtr, rawCache.ChunkCount, false, null, -1, false, requiredComponentTypeIds, rawCacheLease, eventBufferHeaders: evtHeaders, world: world);
                if (evtHeaders != null) StoreLiveEventBuffers(rawContextBlock, evtHeaders,
                    EventMetaCache.TryGetValue(jobType, out var rawMeta) ? rawMeta.EventTypes : null);
                // catch 只覆盖原生提交本身：提交成功后句柄已归原生所有，再回收上下文会让 worker 写到已归还的内存。
                IntPtr handle;
                try
                {
                    using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = NativeChunkJobs.JobSystem_ScheduleChunkJobEx(funcPtr, rawContextBlock, NativeChunkJobs.ChunkCleanupPtr, rawCache.ChunksPtr, rawCache.ChunkCount, dependencyLease.Handle, mode, workerCap, rangeSize, (uint)rawCache.StructuralVersion);
                }
                catch { NativeChunkJobs.ChunkCleanup(rawContextBlock); throw; }
                return FinishChunkSubmission(handle, typeof(T), entityManager,
                    query.HasRelationshipFilter ? null : rawCache.MatchingArchetypes, writtenComponents, rawContextBlock);
            }

            bool jobIsBoxed = NativeJobCore.JobHasManagedReferences<T>() || query.HasRelationshipFilter;

            // 托管路径（唯一）：区间回调，blittable → job blob、托管引用 job → GCHandle box
            if (funcPtr == IntPtr.Zero &&
                TryGetManagedChunkScheduleCache(entityManager, query, out var managedCache, out var managedCacheLease) &&
                managedCache.ChunkCount > 0)
            {
                var managedContextBlock = CreateChunkContextBlock(ref job, managedCache.ChunksPtr, managedCache.ChunkCount, hasEnabledFilter, allEnabledTypes, -1, false, null, managedCacheLease, jobBoxed: jobIsBoxed, chunkArray: managedCache.ManagedChunkArray, world: world, query: query);
                IntPtr handle;
                try
                {
                    var cache = ChunkJobCallbacks.ChunkRangeDelegateCacheFor<T>.Cache;
                    using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = NativeChunkJobs.JobSystem_ScheduleChunkRangeJobEx(cache.FuncPtr, managedContextBlock, NativeChunkJobs.ChunkCleanupPtr, managedCache.ChunksPtr, managedCache.ChunkCount, dependencyLease.Handle, ChunkScheduleMode.PublishAssist, workerCap, rangeSize, (uint)managedCache.StructuralVersion);
                }
                catch { NativeChunkJobs.ChunkCleanup(managedContextBlock); throw; }
                return FinishChunkSubmission(handle, typeof(T), entityManager,
                    query.HasRelationshipFilter ? null : managedCache.MatchingArchetypes, writtenComponents, managedContextBlock);
            }

            // 无匹配 Chunk：释放提前分配但未接管的事件 buffer（否则 dataPtr/countPtr 泄漏）。
            // 返回入参依赖而不是 default：default 在"最后写者"表里表示"删除"，会把整条系统依赖链清空。
            FreeEventBuffers(evtHeaders);
            return dependsOn ?? default;
        }

        // 提交被拒（调度器未启动/正在关闭/句柄耗尽）时报错。提交被拒 ⇒ 原生未接管上下文，
        // 这里回收它再抛；提交成功之后的调用点不得再回收上下文（作业仍在写同一批缓冲）。
        private static void ThrowIfSubmissionRejected(IntPtr handle, IntPtr contextBlock)
        {
            if (handle != IntPtr.Zero) return;
            NativeChunkJobs.ChunkCleanup(contextBlock);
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

        private static NativeJobHandle ScheduleNativeChunkRawCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, int workerCap, int rangeSize, World world = null)
            where T : struct
        {
            // 异步提交需要 worker：未初始化时先启动，否则作业静默不执行。
            JobScheduler.EnsureInitialized();
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            if (funcPtr == IntPtr.Zero)
                throw new ArgumentException("Native chunk raw scheduling requires a function pointer.", nameof(funcPtr));

            var allEnabledTypes = query.AllEnabled;
            bool hasEnabledFilter = allEnabledTypes != null && allEnabledTypes.Length > 0;
            if (TryGetRawChunkScheduleCache(entityManager, query, requiredComponentTypeIds, out var rawCache, out var rawCacheLease) &&
                rawCache.ChunkCount > 0)
            {
                var rawContextBlock = CreateChunkContextBlock(ref job, rawCache.ChunksPtr, rawCache.ChunkCount, false, null, -1, false, requiredComponentTypeIds, rawCacheLease, world: world);
                IntPtr handle;
                try
                {
                    using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = NativeChunkJobs.JobSystem_ScheduleChunkJobEx(funcPtr, rawContextBlock, NativeChunkJobs.ChunkCleanupPtr, rawCache.ChunksPtr, rawCache.ChunkCount, dependencyLease.Handle, ChunkScheduleMode.PublishAssist, workerCap, rangeSize, (uint)rawCache.StructuralVersion);
                }
                catch { NativeChunkJobs.ChunkCleanup(rawContextBlock); throw; }
                return FinishChunkSubmission(handle, typeof(T), entityManager, query.HasRelationshipFilter ? null : rawCache.MatchingArchetypes, null, rawContextBlock);
            }

            var fallbackMatchingArchetypes = new List<Archetype>(8);
            int chunkCount = ChunkJobCollector.CollectMatchingChunks(entityManager, query, fallbackMatchingArchetypes);
            if (chunkCount == 0) return dependsOn ?? default;   // 断链会清空依赖：零匹配必须原样传递

            var chunksPtr = (ChunkJobData*)Marshal.AllocHGlobal(chunkCount * sizeof(ChunkJobData));
            const int gcHandleStartIndex = -1;

            FillChunkJobDataList(chunksPtr, ChunkJobCollector.ChunkBuffer(chunkCount), requiredComponentTypeIds, gcHandles: null, query: query);

            var contextBlock = CreateChunkContextBlock(ref job, chunksPtr, chunkCount, hasEnabledFilter, allEnabledTypes, gcHandleStartIndex, true, requiredComponentTypeIds, world: world);
            IntPtr fallbackHandle;
            try
            {
                using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                fallbackHandle = NativeChunkJobs.JobSystem_ScheduleChunkJobEx(funcPtr, contextBlock, NativeChunkJobs.ChunkCleanupPtr, chunksPtr, chunkCount, dependencyLease.Handle, ChunkScheduleMode.PublishAssist, workerCap, rangeSize, 0);
            }
            catch { NativeChunkJobs.ChunkCleanup(contextBlock); throw; }
            return FinishChunkSubmission(fallbackHandle, typeof(T), entityManager, fallbackMatchingArchetypes.ToArray(), null, contextBlock);
        }



        /// <summary>
        /// 填充 ChunkJobData 数组：组件指针、大小/位图/类型索引 + requiredComponentTypeIds 对应指针。
        /// gcHandles 为 null 时 chunkHandle 为 IntPtr.Zero（纯原生回调）；否则从 GCHandle[] 取句柄（托管回调）。
        /// 调用方负责释放各 chunk 分配的 compPtrs/compSizes/bitmaps/typeIndices/requiredArrays。
        /// </summary>
        private unsafe static void FillChunkJobDataList(ChunkJobData* chunksPtr, ReadOnlySpan<Chunk> chunkList, int[]? requiredComponentTypeIds, GCHandle[]? gcHandles, QueryBuilder query = default)
        {
            if (requiredComponentTypeIds != null) ValidateRequiredColumns(chunkList, requiredComponentTypeIds);
            for (int ci = 0; ci < chunkList.Length; ci++)
            {
                IntPtr handle = gcHandles != null ? (IntPtr)gcHandles[ci] : IntPtr.Zero;
                chunksPtr[ci] = BuildChunkJobData(chunkList[ci], requiredComponentTypeIds, requiredComponentTypeIds?.Length ?? 0, handle, query, withComponentSizes: true);
            }
        }

        // Shared values 支持（per-chunk）

        /// <summary>统计 arch 中 blittable shared 组件数量（managed shared 不传指针到 C++ 侧）。</summary>
        private static int CountBlittableShared(Archetype arch, int compCount)
        {
            int count = 0;
            for (int c = 0; c < compCount; c++)
                if (arch.Types[c].IsShared && !arch.Types[c].IsManagedShared)
                    count++;
            return count;
        }

        /// <summary>
        /// 收集 blittable shared 组件的 chunk 内联值指针（per-chunk，非 per-entity）。
        /// 返回非 null 的 void 数组（调用方不负责释放——跟随 ChunkJobData 生命周期由 NativeChunkJobs 释放）。
        /// </summary>
        private static unsafe void** FillSharedValuePtrs(Chunk chunk, Archetype arch, int compCount)
        {
            if (!chunk.HasSharedValues) return null;
            int sharedCount = CountBlittableShared(arch, compCount);
            if (sharedCount == 0) return null;
            var ptrs = (void**)Marshal.AllocHGlobal(sharedCount * sizeof(void*));
            int si = 0;
            for (int c = 0; c < compCount; c++)
            {
                if (!arch.Types[c].IsShared || arch.Types[c].IsManagedShared) continue;
                ptrs[si++] = (void*)chunk.GetSharedValuePointer(c);
            }
            return ptrs;
        }

        private static NativeJobHandle ScheduleNativeChunkRangeRawCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, int workerCap, int rangeSize, ChunkScheduleMode? forcedMode = null, World world = null)
            where T : struct
        {
            // 异步提交需要 worker：未初始化时先启动，否则作业静默不执行。
            JobScheduler.EnsureInitialized();
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            if (funcPtr == IntPtr.Zero)
                throw new ArgumentException("Native chunk range raw scheduling requires a function pointer.", nameof(funcPtr));

            // 多 World 支持：绑定本次调度的 World（drain 写回正确 EventStream）
            world ??= World.DefaultWorld;

            // Event Buffer: 按需分配（ISPC IJobChunk SendEvent 路径）
            Type evtJobType = typeof(T);
            List<EventBufferHeader>? evtHeaders = null;
            if (EventMetaCache.TryGetValue(evtJobType, out var evtMeta) && evtMeta.Count > 0)
                evtHeaders = AllocateEventBuffers(evtJobType);

            var allEnabledTypes = query.AllEnabled;
            bool hasEnabledFilter = allEnabledTypes != null && allEnabledTypes.Length > 0;
            var mode = forcedMode ?? ChunkScheduleMode.PublishAssist;
            bool synchronousLease = mode == ChunkScheduleMode.ImmediateNative && !dependsOn.HasValue;
            if (TryGetRawChunkScheduleCache(entityManager, query, requiredComponentTypeIds, out var rawCache, out var rawCacheLease, synchronousLease) &&
                rawCache.ChunkCount > 0)
            {
                IntPtr handle;
                try
                {
                    var rawContextBlock = CreateChunkContextBlock(ref job, rawCache.ChunksPtr, rawCache.ChunkCount, false, null, -1, false, requiredComponentTypeIds, rawCacheLease, eventBufferHeaders: evtHeaders, world: world);
                    if (evtHeaders != null) StoreLiveEventBuffers(rawContextBlock, evtHeaders,
                        EventMetaCache.TryGetValue(evtJobType, out var rawMeta) ? rawMeta.EventTypes : null);
                    try
                    {
                        using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                        handle = NativeChunkJobs.JobSystem_ScheduleChunkRangeJobEx(funcPtr, rawContextBlock, NativeChunkJobs.ChunkCleanupPtr, rawCache.ChunksPtr, rawCache.ChunkCount, dependencyLease.Handle, mode, workerCap, rangeSize, (uint)rawCache.StructuralVersion);
                    }
                    catch { NativeChunkJobs.ChunkCleanup(rawContextBlock); throw; }
                    return FinishChunkSubmission(handle, typeof(T), entityManager, query.HasRelationshipFilter ? null : rawCache.MatchingArchetypes, null, rawContextBlock);
                }
                finally { if (synchronousLease) rawCache.ReleaseLease(); }
            }

            var chunkList = new List<Chunk>(128);
            var fallbackMatchingArchetypes = new List<Archetype>(8);
            int chunkCount = ChunkJobCollector.CollectMatchingChunks(entityManager, query, fallbackMatchingArchetypes);
            if (chunkCount == 0)
            {
                // 无匹配 Chunk：释放提前分配但未接管的事件 buffer
                FreeEventBuffers(evtHeaders);
                return dependsOn ?? default;
            }

            var chunksPtr = (ChunkJobData*)Marshal.AllocHGlobal(chunkCount * sizeof(ChunkJobData));
            const int gcHandleStartIndex = -1;

            FillChunkJobDataList(chunksPtr, ChunkJobCollector.ChunkBuffer(chunkCount), requiredComponentTypeIds, gcHandles: null, query: query);

            var contextBlock = CreateChunkContextBlock(ref job, chunksPtr, chunkCount, hasEnabledFilter, allEnabledTypes, gcHandleStartIndex, true, requiredComponentTypeIds, eventBufferHeaders: evtHeaders, world: world);
            if (evtHeaders != null) StoreLiveEventBuffers(contextBlock, evtHeaders,
                EventMetaCache.TryGetValue(evtJobType, out var fbMeta) ? fbMeta.EventTypes : null);
            IntPtr fallbackHandle;
            try
            {
                using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                fallbackHandle = NativeChunkJobs.JobSystem_ScheduleChunkRangeJobEx(funcPtr, contextBlock, NativeChunkJobs.ChunkCleanupPtr, chunksPtr, chunkCount, dependencyLease.Handle, mode, workerCap, rangeSize, 0);
            }
            catch { NativeChunkJobs.ChunkCleanup(contextBlock); throw; }
            return FinishChunkSubmission(fallbackHandle, typeof(T), entityManager, fallbackMatchingArchetypes.ToArray(), null, contextBlock);
        }

        private static NativeJobHandle ScheduleNativeEntityBatchRawCore<T>(ref T job, EntityManager entityManager, QueryBuilder query, IntPtr funcPtr, int[] requiredComponentTypeIds, NativeJobHandle? dependsOn, int workerCap, int rangeSize, bool useScheduleAndComplete = false, ChunkScheduleMode? forcedMode = null, NativeEcsJobKind jobKind = NativeEcsJobKind.Entity, World world = null)
            where T : struct
        {
            JobScheduler.EnsureInitialized();
            using var queryLease = entityManager.EnterScheduledQueryIteration();
            ChunkJobCollector.ValidateJobQuery(query);
            if (funcPtr == IntPtr.Zero)
                throw new ArgumentException("Native entity batch raw scheduling requires a function pointer.", nameof(funcPtr));

            // 多 World 支持：绑定本次调度的 World（drain 写回正确 EventStream）
            world ??= World.DefaultWorld;

            // 诊断（ENTJOY_DIAG_CSHARP_PHASE=1）：C# 调度侧四段细分计时。
            //    采样窗口关闭后连时间戳都不取（Sampling=false）， 诊断对稳态零影响。
            bool cDiag = CSharpPhaseDiag.Sampling("chunk.cache+hash");   // Sampling 内部已含 Enabled
            long d0 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            long d1 = 0, d2 = 0, d3 = 0;

            var mode = forcedMode ?? ChunkScheduleMode.PublishAssist;
            bool synchronousLease = useScheduleAndComplete && mode == ChunkScheduleMode.ImmediateNative && !dependsOn.HasValue;
            if (!TryGetEntityBatchScheduleCache(entityManager, query, requiredComponentTypeIds, out var cache, out var cacheLease, synchronousLease) ||
                cache.BatchCount == 0)
            {
                cacheLease?.Dispose();
                // 空批次没有工作可做，直接返回已完成句柄。把 dependsOn 交回去会让调用方
                // 与前置共享同一槽位，任一方 Complete 之后另一方必然失效。
                return default;
            }
            try
            {
                d1 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

                // Event Buffer: 按需分配
                Type evtJobType = typeof(T);
                List<EventBufferHeader>? evtHeaders = null;
                if (EventMetaCache.TryGetValue(evtJobType, out var evtMeta) && evtMeta.Count > 0)
                    evtHeaders = AllocateEventBuffers(evtJobType);

                var contextBlock = CreateChunkContextBlock(ref job, null, cache.BatchCount, false, null, -1, false, requiredComponentTypeIds, cacheLease, eventBufferHeaders: evtHeaders, world: world);
                // 版本号必须在登记时拿到：块地址会被池复用，事后按地址回读可能读到别的 job 的版本。
                long evtVersion = 0;
                if (evtHeaders != null) evtVersion = StoreLiveEventBuffers(contextBlock, evtHeaders,
                        EventMetaCache.TryGetValue(evtJobType, out var batchMeta) ? batchMeta.EventTypes : null);
                d2 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                // 同步 Run：不建状态、不发布句柄、不跟踪，直接执行并由托管清理。
                if (useScheduleAndComplete && mode == ChunkScheduleMode.ImmediateNative && !dependsOn.HasValue && jobKind != NativeEcsJobKind.Chunk)
                {
                    IntPtr syncResult = NativeChunkJobs.JobSystem_RunEntityBatchSyncEx(
                        funcPtr, contextBlock, cache.BatchesPtr, cache.BatchCount, jobKind, (uint)cache.StructuralVersion);
                    // 同步路径同样走完整清理：精简回收会跳过 World 绑定与安全声明的撤销。
                    NativeChunkJobs.ChunkCleanup(contextBlock);
                    if (syncResult == IntPtr.Zero)
                        throw new InvalidOperationException("同步执行失败：" + NativeChunkJobs.GetSyncRunError());
                    if (evtHeaders != null) DrainAndFreeEventBuffers(contextBlock, world, evtJobType, evtVersion);
                    return default;
                }
                IntPtr handle;
                try
                {
                    using var dependencyLease = NativeJobCore.RetainedNativeDependency.RequireForSchedule(dependsOn);
                    handle = useScheduleAndComplete
                        // 同步路径：清理回调留给托管侧直接调用，免去一次原生→托管的 interop 过渡。
                        ? NativeChunkJobs.JobSystem_ScheduleAndCompleteEntityBatchJobEx(funcPtr, contextBlock, IntPtr.Zero, cache.BatchesPtr, cache.BatchCount, dependencyLease.Handle, mode, workerCap, rangeSize, jobKind, (uint)cache.StructuralVersion)
                        : NativeChunkJobs.JobSystem_ScheduleEntityBatchJobEx(funcPtr, contextBlock, NativeChunkJobs.ChunkCleanupPtr, cache.BatchesPtr, cache.BatchCount, dependencyLease.Handle, mode, workerCap, rangeSize, jobKind, (uint)cache.StructuralVersion);
                }
                catch { NativeChunkJobs.ChunkCleanup(contextBlock); throw; }
                // 同步路径：执行已结束，清理由托管侧在这里直接做（提交成功之后不再回滚任何缓冲）。
                if (useScheduleAndComplete) NativeChunkJobs.ChunkCleanup(contextBlock);
                // 异步路径被拒（关停/句柄分配失败）时原生未接管上下文，由 ThrowIfSubmissionRejected 回收并显式失败。
                if (!useScheduleAndComplete) ThrowIfSubmissionRejected(handle, contextBlock);
                d3 = cDiag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                NativeJobCore.RegisterScheduledJobName(handle, typeof(T).Name);
                // 先在册再登记事件缓冲：只有"登记了事件却没有在册作业"时，主线程的 drain 才会在作业仍在写缓冲时取走它。
                // 注意：这里故意不传 matchingArchetypes（entity-batch 缓存只持有 ptr/count，
                // 每调度 ToArray 一遍 MatchingArchetypes 会在热路径上产生分配）。
                // 由 CompleteArchetypeJobs 保守等待，结构变更不会与它并发写同一 chunk。
                var ret = TrackEntityJob(entityManager, FromNative(handle));
                // Event Buffer Drain
                if (useScheduleAndComplete && evtHeaders != null)
                {
                    // 同步路径：执行完成后立即 drain
                    DrainAndFreeEventBuffers(contextBlock, world, evtJobType, evtVersion);
                }
                else if (evtHeaders != null)
                {
                    // 异步路径：注册到本 World 的 EntityManager，Complete 时统一 drain（记录 world 归属）
                    lock (entityManager._pendingNativeEventsLock)
                    {
                        entityManager._pendingNativeEvents.Add((contextBlock, evtJobType, world, evtVersion));
                        System.Threading.Volatile.Write(ref entityManager._pendingNativeEventsPresent, 1);
                    }
                }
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
            ScheduleNativeChunkRangeRawCore(
                ref job, entityManager, query, funcPtr, requiredComponentTypeIds,
                null, workerCap: 0, rangeSize: 0,
                forcedMode: ChunkScheduleMode.ImmediateNative, world: world);
        }

    }
}
