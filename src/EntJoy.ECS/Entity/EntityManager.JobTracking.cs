using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager : IDisposable
    {
        // 记账标记：1 = 可能还有 Job 记录（保守），0 = 确定全空。结构变更快路径只读它一个。
        private int _jobTrackingDirty;

        /// <summary>记账是否已确定全空。</summary>
        internal bool JobTrackingIsIdle => Volatile.Read(ref _jobTrackingDirty) == 0;

        internal void CompleteActiveJobs() => DrainActiveJobs()?.Throw();

        internal ExceptionDispatchInfo? DrainActiveJobs()
        {
            EnsureStructuralChangeAllowed();
            EnsureNoJobExecuting();
            if (JobTrackingIsIdle) return null;
            List<ExceptionDispatchInfo>? failures = null;
            lock (_completionGate)
            {
                // A tracked job can register another job before retiring.
                while (!JobTrackingIsIdle)
                {
                    TrackedJob[] jobs;
                    lock (_activeJobLock)
                    {
                        if (_activeJobs.Count == 0)
                        {
                            RefreshJobTrackingDirty();
                            break;
                        }
                        jobs = _activeJobs.ToArray();
                    }
                    DrainTrackedJobs(jobs, ref failures);
                }
            }
            return CaptureJobFailures(failures);
        }

        private readonly object _completionGate = new();

        // 结构变更禁止发生在组件拷贝钩子、组件析构、观察者回调内部：前两者会破坏正在复制的数据，
        // 后者持有指向块内组件列的指针。需要时改用 DeferredCommandBuffer。
        private static void EnsureStructuralChangeAllowed()
        {
            if (ComponentTypeManager.IsCopyingComponent)
                throw new InvalidOperationException("ECS changes are not allowed inside component copy hooks.");
            if (ComponentTypeManager.IsDisposingComponent)
                throw new InvalidOperationException("ECS changes are not allowed inside component Dispose. Use DeferredCommandBuffer.");
            if (s_observerDepth > 0)
                throw new InvalidOperationException(
                    "Structural changes are not allowed inside an observer callback. Use DeferredCommandBuffer to defer structural changes.");
        }

        private static void EnsureNoJobExecuting()
        {
            if (NativeJobScheduler.IsExecutingJob)
                throw new InvalidOperationException(
                    "Structural changes are not allowed while a scheduled job is executing. Complete the job before modifying entities or components.");
        }

        // 作业完成前保持登记，使同时等待同一原型的结构变更也能看到它们。
        private void DrainTrackedJobs(TrackedJob[] jobs, ref List<ExceptionDispatchInfo>? failures)
        {
            for (int i = 0; i < jobs.Length; i++)
            {
                var tracked = jobs[i];
                try
                {
                    var handle = tracked.Handle;
                    handle.Complete();
                }
                catch (Exception ex)
                {
                    (failures ??= new List<ExceptionDispatchInfo>()).Add(ExceptionDispatchInfo.Capture(ex));
                }
            }
            lock (_activeJobLock)
            {
                PruneConsumedJobsNoLock();
                RefreshJobTrackingDirty();
            }
        }

        private static ExceptionDispatchInfo? CaptureJobFailures(List<ExceptionDispatchInfo>? failures)
        {
            if (failures == null || failures.Count == 0) return null;
            if (failures.Count == 1) return failures[0];
            return ExceptionDispatchInfo.Capture(new AggregateException(
                "One or more tracked jobs failed.",
                failures.ConvertAll(static failure => failure.SourceException)));
        }

        internal void SetLastWriter(ComponentType componentType, JobHandle handle)
        {
            lock (_activeJobLock)
            {
                PruneConsumedJobsNoLock();
                if (!TryGetOrAddTrackedJobNoLock(handle, out var tracked))
                {
                    _lastWritePerComponent.Remove(componentType.Id);
                    return;
                }

                EnsureUnscopedNoLock(tracked);
                Volatile.Write(ref _jobTrackingDirty, 1);
                _lastWritePerComponent[componentType.Id] = tracked;
            }
        }

        internal void SetLastReader(ComponentType componentType, JobHandle handle)
        {
            lock (_activeJobLock)
            {
                PruneConsumedJobsNoLock();
                if (!TryGetOrAddTrackedJobNoLock(handle, out var tracked)) return;
                EnsureUnscopedNoLock(tracked);
                if (!_lastReadPerComponent.TryGetValue(componentType.Id, out var readers))
                    _lastReadPerComponent[componentType.Id] = readers = new List<TrackedJob>(1);

                Volatile.Write(ref _jobTrackingDirty, 1);
                if (!readers.Contains(tracked)) readers.Add(tracked);
            }
        }

        internal void CollectLastReaders(ComponentType componentType, HashSet<JobHandle> dependencies)
        {
            lock (_activeJobLock)
            {
                if (!_lastReadPerComponent.TryGetValue(componentType.Id, out var readers)) return;
                foreach (var tracked in readers)
                    if (!IsReclaimable(tracked)) dependencies.Add(tracked.Handle);
            }
        }

        internal JobHandle GetLastWriter(ComponentType componentType)
        {
            lock (_activeJobLock)
                return _lastWritePerComponent.TryGetValue(componentType.Id, out var tracked) && !IsReclaimable(tracked)
                    ? tracked.Handle
                    : default;
        }

        internal void ClearLastReader(ComponentType componentType)
        {
            lock (_activeJobLock)
                _lastReadPerComponent.Remove(componentType.Id);
        }

        // 组合句柄只表示依赖，本身不访问实体。系统自行提交的作业若无原型记录，则参与保守等待。
        internal void TrackSystemDependency(JobHandle handle, bool isCombination)
        {
            lock (_activeJobLock)
            {
                PruneConsumedJobsNoLock();
                if (!TryGetOrAddTrackedJobNoLock(handle, out var tracked)) return;
                if (!isCombination)
                    EnsureUnscopedNoLock(tracked);
            }
        }

        private void EnsureUnscopedNoLock(TrackedJob tracked)
        {
            if (!_unscopedJobs.Contains(tracked)) _unscopedJobs.Add(tracked);
        }

        private void AddActiveJobNoLock(TrackedJob tracked)
        {
            Volatile.Write(ref _jobTrackingDirty, 1);
            _activeJobs.Add(tracked);
        }

        private bool TryGetOrAddTrackedJobNoLock(JobHandle source, out TrackedJob tracked)
        {
            if (_trackedJobsBySource.TryGetValue(source, out tracked))
                return !IsConsumed(tracked.Handle);

            if (IsConsumed(source)) return false;

            var retained = source.RetainForTracking();
            if (retained.IsNull)
            {
                tracked = null;
                return false;
            }

            tracked = new TrackedJob(source, retained);
            _trackedJobsBySource[source] = tracked;
            AddActiveJobNoLock(tracked);
            return true;
        }

        /// <summary>
        /// 结构变更前等待访问该实体所在原型（以及组件迁移目标原型）的 Job。
        /// 实体已销毁或越界时退化为全量等待。
        /// </summary>
        private void CompleteEntityJobs(Entity entity, Archetype? extra = null)
        {
            EnsureStructuralChangeAllowed();
            // 无在册作业时直接返回，避免每次单实体写入都获取锁。
            if (JobBookkeepingIdle()) return;

            if (!_entityLocations.Contains(entity.Id))
            {
                CompleteActiveJobs();
                return;
            }
            ref var info = ref GetEntityInfoRef(entity.Id);
            if (info.Archetype == null)
            {
                CompleteActiveJobs();
                return;
            }
            if (extra == null || extra == info.Archetype)
            {
                // 单元素走栈上 span，避免每个实体一次数组分配。
                Archetype single = info.Archetype;
                CompleteArchetypeJobs(MemoryMarshal.CreateReadOnlySpan(ref single, 1));
            }
            else
            {
                CompleteArchetypeJobs(new[] { info.Archetype, extra });
            }
        }

        /// <summary>从原型移除实体槽位，并修正 swap-pop 搬移实体的位置索引。</summary>
        private void RemoveAndFixup(Archetype arch, int chunkIndex, int slotInChunk,
            bool continueOnDisposeError = false, bool skipDisposal = false)
        {
            var result = arch.Remove(chunkIndex, slotInChunk, continueOnDisposeError, skipDisposal);
            if (result.MovedEntityId >= 0)
                MoveSlotWithinChunk(result.MovedEntityId, result.MovedEntitySlot);
        }

        /// <summary>swap-pop 只在同一块内挪槽位：原型、块基址、列偏移都不变。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MoveSlotWithinChunk(int entityId, int slotInChunk)
        {
            GetEntityInfoRef(entityId).SlotInChunk = slotInChunk;
            var location = _entityLocations.GetLocation(entityId);
            location.SlotInChunk = slotInChunk;
            _entityLocations.SetLocation(entityId, location);
        }

        /// <summary>重算记账是否全空。调用者必须已保证没有在飞 Job。</summary>
        private void RefreshJobTrackingDirty()
        {
            // 只数真的持有 Job 的条目：_archetypeJobs 的键登记后不删除，它的 Count 不能当判据。
            int any = _activeJobs.Count | _unscopedJobs.Count
                    | _jobWrittenComponents.Count | _lastWritePerComponent.Count | _lastReadPerComponent.Count;
            foreach (var entry in _archetypeJobs)
                any |= entry.Value.Count;
            Volatile.Write(ref _jobTrackingDirty, any == 0 ? 0 : 1);
        }

        /// <summary>清空 Job 记账结构。调用者必须已保证没有在飞 Job。</summary>
        private void ClearJobTrackingNoLock()
        {
            _unscopedJobs.Clear();
            _archetypeJobs.Clear();
            _jobWrittenComponents.Clear();
            _lastWritePerComponent.Clear();
            _lastReadPerComponent.Clear();
            _trackedJobsBySource.Clear();
            _activeJobs.Clear();
            RefreshJobTrackingDirty();
        }

        /// <summary>在句柄被消费后移除记账，保留尚未观察的作业结果。</summary>
        private void PruneConsumedJobsNoLock()
        {
            int before = _activeJobs.Count;
            for (int i = _activeJobs.Count - 1; i >= 0; i--)
            {
                var tracked = _activeJobs[i];
                if (!IsReclaimable(tracked)) continue;
                if (tracked.Source._nativeHandle.IsValid)
                    NativeHandleStorage.TryReleaseCompleted(tracked.Source._nativeHandle);
                _jobWrittenComponents.Remove(tracked);
                _trackedJobsBySource.Remove(tracked.Source);
                _activeJobs.RemoveAt(i);
            }
            if (_activeJobs.Count == before) return;
            foreach (var list in _archetypeJobs.Values)
                RemoveConsumed(list);
            RemoveConsumed(_unscopedJobs);
            RemoveConsumedReadersAndWriters();
        }

        private static bool IsConsumed(JobHandle handle)
            => handle._managedHandle.IsExpired && !handle._nativeHandle.IsValid;

        private static bool IsReclaimable(TrackedJob tracked)
        {
            if (IsConsumed(tracked.Handle)) return true;
            return tracked.Handle._nativeHandle.IsValid &&
                NativeHandleStorage.TryReleaseCompleted(tracked.Handle._nativeHandle);
        }

        private static void RemoveConsumed(List<TrackedJob> list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (IsConsumed(list[i].Handle)) list.RemoveAt(i);
            }
        }

        private void RemoveConsumedReadersAndWriters()
        {
            foreach (var component in _lastWritePerComponent.Keys.ToArray())
                if (IsConsumed(_lastWritePerComponent[component].Handle))
                    _lastWritePerComponent.Remove(component);

            foreach (var component in _lastReadPerComponent.Keys.ToArray())
            {
                var readers = _lastReadPerComponent[component];
                RemoveConsumed(readers);
                if (readers.Count == 0) _lastReadPerComponent.Remove(component);
            }
        }

        /// <summary>登记 Job：全局列表 + 按原型的列表；没有原型归属的记入保守等待集合。</summary>
        internal void TrackEntityJob(JobHandle handle, Archetype[]? matchingArchetypes, ComponentType[]? writtenComponents = null)
        {
            if (!handle._nativeHandle.IsValid && handle._managedHandle.Completion == null) return;

            // 追踪账本拥有独立的 native 槽位。用户释放自己的句柄不能提前移除 World 屏障。
            lock (_activeJobLock)
            {
                PruneConsumedJobsNoLock();
                if (!TryGetOrAddTrackedJobNoLock(handle, out var tracked)) return;

                if (writtenComponents != null && writtenComponents.Length > 0)
                    _jobWrittenComponents[tracked] = writtenComponents;

                if (matchingArchetypes != null && matchingArchetypes.Length > 0)
                {
                    for (int i = 0; i < matchingArchetypes.Length; i++)
                    {
                        int id = matchingArchetypes[i].GetHashCode();
                        if (!_archetypeJobs.TryGetValue(id, out var list))
                        {
                            list = new List<TrackedJob>();
                            _archetypeJobs[id] = list;
                        }
                        if (!list.Contains(tracked)) list.Add(tracked);
                    }
                }
                else
                {
                    // 归属未知 ， 选择性等待看不见它，只能由保守等待兜底。
                    if (!_unscopedJobs.Contains(tracked)) _unscopedJobs.Add(tracked);
                }
            }
        }

        /// <summary>
        /// 只等待访问受影响原型的 Job。affectedComponentTypes 非空时按写入组件过滤，
        /// 没有写入信息的 Job 保守等待。归属未知的 Job 一律参与等待。
        /// </summary>
        internal void CompleteArchetypeJobs(ReadOnlySpan<Archetype> affectedArchetypes, ComponentType[]? affectedComponentTypes = null)
        {
            EnsureNoJobExecuting();

            TrackedJob[] jobs;
            lock (_activeJobLock)
            {
                if (_activeJobs.Count == 0) return;

                var affected = new HashSet<TrackedJob>();
                for (int i = 0; i < affectedArchetypes.Length; i++)
                {
                    if (!_archetypeJobs.TryGetValue(affectedArchetypes[i].GetHashCode(), out var list)) continue;
                    for (int j = 0; j < list.Count; j++)
                    {
                        var tracked = list[j];
                        if (affectedComponentTypes != null && affectedComponentTypes.Length > 0 &&
                            !WritesAny(tracked, affectedComponentTypes)) continue;
                        affected.Add(tracked);
                    }
                }

                for (int i = 0; i < _unscopedJobs.Count; i++)
                    affected.Add(_unscopedJobs[i]);

                if (affected.Count == 0) return;
                jobs = affected.ToArray();
            }

            List<ExceptionDispatchInfo>? failures = null;
            DrainTrackedJobs(jobs, ref failures);
            CaptureJobFailures(failures)?.Throw();
        }

        // 没有写入组件信息的 Job 视为写入一切。
        private bool WritesAny(TrackedJob tracked, ComponentType[] componentTypes)
        {
            if (!_jobWrittenComponents.TryGetValue(tracked, out var written)) return true;
            for (int w = 0; w < written.Length; w++)
            {
                for (int a = 0; a < componentTypes.Length; a++)
                {
                    if (written[w] == componentTypes[a]) return true;
                }
            }
            return false;
        }
    }
}
