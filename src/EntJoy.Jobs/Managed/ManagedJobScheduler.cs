using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace EntJoy.JobSystem.Managed
{
    /// <summary>
    /// 托管 Job 调度器。独立于原生 NativeJobScheduler，可脱离 NativeDll 单独使用。依赖链中间 completion
    /// 完成后自动归还（防泄漏）；槽位带 generation 代际，防旧 handle 复用误操作（防 ABA）；依赖回调注册与完成/回收
    /// 同步，避免并发丢失续体。【约束】依赖图必须是无环 DAG：循环依赖（A→B→A）会让依赖链回调永不触发、
    /// Complete() 永久阻塞；运行时不做环检测，调用方负责保证。
    /// </summary>
    public static class ManagedJobScheduler
    {
        private static Thread[]? _workers;
        private static int _workerCount;
        private static volatile bool _shutdown;
        // Submissions and caller assistance can publish more work while workers drain.
        private static int _activeOperations;
        private static volatile bool _isInitialized;
        private static bool _stopping;
        private static readonly object _stateLock = new object();
        private static int _epoch;
        internal static int Epoch => Volatile.Read(ref _epoch);

        // 主线程 id：Initialize 时记录，Shutdown 校验——worker 线程调用 Shutdown 会
        // Join 自身（w.Join()）死锁，非主线程调用直接拒绝（警告并返回）。
        private static int _mainThreadId;

        private static ConcurrentQueue<ManagedTileTask>? _queue;
        private static readonly object _wakeLock = new object();

        /// <summary>
        /// Complete 的周期协助间隔（对齐 Native Complete 的 wait_for(1ms) + 依赖链回访）：
        /// 等待期间以此间隔周期苏醒并协助认领 Injector 任务推进链；completion 完成时 _done 立即唤醒，
        /// 该间隔只是"空闲复查"频率。无墙钟超时 —— 合法长任务（worker 活跃/队列有活）绝不误报死锁。
        /// </summary>
        private static readonly TimeSpan CompleteAssistInterval = TimeSpan.FromMilliseconds(8);

        [ThreadStatic] private static Queue<Action>? _completionCallbackQueue;
        [ThreadStatic] private static bool _drainingCompletionCallbacks;

        /// <summary>
        /// 迭代派发完成回调。完成回调可能继续触发另一个完成点，不能在调用栈上递归展开。
        /// </summary>
        internal static void DispatchCompletionCallbacks(Action? callbacks)
        {
            if (callbacks == null) return;
            var queue = _completionCallbackQueue ??= new Queue<Action>();
            foreach (var callback in callbacks.GetInvocationList())
                queue.Enqueue((Action)callback);
            if (_drainingCompletionCallbacks) return;

            _drainingCompletionCallbacks = true;
            Exception? failure = null;
            try
            {
                while (queue.Count != 0)
                {
                    var callback = queue.Dequeue();
                    try { callback(); }
                    catch (Exception ex) { failure ??= ex; }
                }
            }
            finally
            {
                _drainingCompletionCallbacks = false;
                if (queue.Count == 0) _completionCallbackQueue = null;
            }

            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        // 生命周期

        public static void Initialize(int workerCount = 0)
        {
            lock (_stateLock)
            {
                if (_isInitialized) return;
                if (_stopping) throw new InvalidOperationException("ManagedJobScheduler is shutting down.");
                Interlocked.Increment(ref _epoch);
                _mainThreadId = Environment.CurrentManagedThreadId;
                _workerCount = workerCount <= 0 ? Math.Max(1, Environment.ProcessorCount - 1) : workerCount;

                _shutdown = false;
                Volatile.Write(ref _completionPool, new CompletionPool(Epoch));

                _queue = new ConcurrentQueue<ManagedTileTask>();

                _workers = new Thread[_workerCount];
                for (int i = 0; i < _workers.Length; i++)
                    _workers[i] = new Thread(WorkerLoop) { IsBackground = true, Name = $"ManagedJobWorker-{i}" };
                int started = 0;
                try
                {
                    for (; started < _workers.Length; started++) _workers[started].Start();
                    _isInitialized = true;
                }
                catch
                {
                    _shutdown = true;
                    lock (_wakeLock) Monitor.PulseAll(_wakeLock);
                    for (int i = 0; i < started; i++) _workers[i].Join();
                    ReleaseWorkerState();
                    throw;
                }
            }
        }

        public static void Shutdown() => TryShutdown();

        internal static bool CanShutdown()
        {
            if (!NativeJobCore.IsExecutingJob &&
                (_mainThreadId == 0 || Environment.CurrentManagedThreadId == _mainThreadId)) return true;
            Console.Error.WriteLine("[ManagedJobScheduler] Shutdown() requires the owner thread outside a job.");
            return false;
        }

        internal static bool TryShutdown()
        {
            if (!CanShutdown()) return false;
            lock (_stateLock)
            {
                if (_stopping) return false;
                if (!_isInitialized) return true;
                _stopping = true;
                _shutdown = true;
                _isInitialized = false;

                // 通知所有等待者，让 worker 排空任务后退出。
                lock (_wakeLock) Monitor.PulseAll(_wakeLock);
            }
            foreach (var worker in _workers!)
                worker.Join();
            lock (_stateLock)
            {
                Interlocked.Increment(ref _epoch);
                ReleaseWorkerState();
                _stopping = false;
            }
            return true;
        }

        private static void ReleaseWorkerState()
        {
            _workers = null;
            _queue = null;
            Volatile.Write(ref _completionPool, null);
        }

        private static CompletionPool? _completionPool;

        internal static ManagedCompletion RentCompletion() => Volatile.Read(ref _completionPool)!.Rent();

        internal static void ReturnCompletion(ManagedCompletion completion, int expectedGeneration)
        {
            lock (completion.SyncRoot)
            {
                if (completion.Generation != expectedGeneration || completion._returned != 0) return;
                completion._returned = 1;
                Interlocked.Increment(ref completion.Generation);
                Volatile.Read(ref _completionPool)?.Return(completion);
            }
        }

        private sealed class CompletionPool
        {
            private const int Capacity = 4096;
            private readonly int _epoch;
            private readonly ManagedCompletion[] _slots = new ManagedCompletion[Capacity];
            // Low word: head index (-1 when empty). High word: revision of the stack head.
            private long _head;

            internal CompletionPool(int epoch)
            {
                _epoch = epoch;
                for (int i = 0; i < Capacity; i++)
                    _slots[i] = new ManagedCompletion(epoch) { SlotIndex = i, NextFree = i + 1 < Capacity ? i + 1 : -1 };
            }

            internal ManagedCompletion Rent()
            {
                while (true)
                {
                    long head = Volatile.Read(ref _head);
                    int index = (int)head;
                    if (index < 0) return new ManagedCompletion(_epoch);
                    var completion = _slots[index];
                    if (Interlocked.CompareExchange(ref _head, RebuildHead(head, completion.NextFree), head) != head)
                        continue;
                    lock (completion.SyncRoot)
                    {
                        completion.Reset();
                        completion._returned = 0;
                    }
                    return completion;
                }
            }

            internal void Return(ManagedCompletion completion)
            {
                int index = completion.SlotIndex;
                if (index < 0 || !ReferenceEquals(_slots[index], completion)) return;
                while (true)
                {
                    long head = Volatile.Read(ref _head);
                    completion.NextFree = (int)head;
                    if (Interlocked.CompareExchange(ref _head, RebuildHead(head, index), head) == head) return;
                }
            }

            private static long RebuildHead(long previous, int index)
                => (unchecked(previous + (1L << 32)) & ~0xFFFF_FFFFL) | (uint)index;
        }

        // 每次调度的唯一并行冲突检测 ctx（同一 job 的所有 tile 共享，job 之间绝不重复）。
        // 不能用 box 哈希：box 由 SingleCache/ParallelCache 池化复用，相邻两次调度会拿到同一 ctx，
        // 基准取 2^40：与 32 位 ctx（native 侧指针/哈希派生）不可能相等，且低 32 位在 _readMark 打包下仍唯一。
        private static long _ctxCounter;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static nint NextCtx() => (nint)((1L << 40) + Interlocked.Increment(ref _ctxCounter));

        private static bool EnterSubmission()
        {
            Interlocked.Increment(ref _activeOperations);
            if (_isInitialized && !_shutdown && !_stopping) return true;
            ExitOperation();
            if (_stopping)
                return false;
            throw new InvalidOperationException("ManagedJobScheduler must be running to accept work.");
        }

        private static bool TryEnterOperation(int epoch)
        {
            Interlocked.Increment(ref _activeOperations);
            if (_isInitialized && !_shutdown && epoch == Epoch) return true;
            ExitOperation();
            return false;
        }

        private static void ExitOperation() => Interlocked.Decrement(ref _activeOperations);

        public static ManagedJobHandle Schedule<T>(ref T job) where T : struct, IJob
            => Schedule(ref job, default);

        public static ManagedJobHandle Schedule<T>(ref T job, ManagedJobHandle dependsOn) where T : struct, IJob
        {
            if (!EnterSubmission()) return default;
            try
            {
                return ScheduleDirect(ref job, SingleRunner<T>.Run, 1, dependsOn);
            }
            finally { ExitOperation(); }
        }

        public static ManagedJobHandle Schedule<T>(ref T job, int arrayLength, int innerBatchCount, ManagedJobHandle dependsOn = default)
            where T : struct, IJobParallelFor
        {
            if (arrayLength < 0) throw new ArgumentOutOfRangeException(nameof(arrayLength));
            if (innerBatchCount == int.MinValue) throw new ArgumentOutOfRangeException(nameof(innerBatchCount));
            if (!EnterSubmission()) return default;
            try
            {
                if (arrayLength > 0)
                    return ScheduleParallel(ref job, arrayLength, innerBatchCount, dependsOn);
                return ScheduleEmpty(dependsOn);
            }
            finally { ExitOperation(); }
        }

        private static ManagedJobHandle ScheduleEmpty(ManagedJobHandle dependsOn)
        {
            var completion = RentCompletion();
            // 提前捕获代次：发布后 worker 可能立即完成并归还槽位，句柄不能从复用后的 completion 再取值。
            var handle = new ManagedJobHandle(completion);
            completion._autoReturn = 1;
            var task = new ManagedTileTask(null!, static (_, _, _) => { }, null, completion, 0, 1);
            try { Submit(dependsOn, task, 1); }
            catch
            {
                ReturnCompletion(completion, completion.Generation);
                throw;
            }
            return handle;
        }

        private static void Submit(ManagedJobHandle dependsOn, ManagedTileTask task, int tokens)
        {
            if (dependsOn.Completion == null)
            {
                PublishTokens(task, tokens);
                return;
            }
            if (dependsOn.IsExpired)
            {
                if (dependsOn.IsSatisfiedAutoReturned)
                {
                    PublishTokens(task, tokens);
                    return;
                }
                throw new InvalidOperationException(
                    "The dependsOn handle is no longer valid; it was already completed or released.");
            }
            SubmitDependent(dependsOn, task, tokens);
        }

        private static void SubmitDependent(ManagedJobHandle dependsOn, ManagedTileTask task, int tokens)
        {
            var predecessor = dependsOn.Completion;
            if (!predecessor.TryMarkAutoReturn(dependsOn.Gen))
            {
                PublishTokens(task, tokens);
                return;
            }
            predecessor.OnCompleted(() => PublishTokens(task, tokens), dependsOn.Gen);
            if (predecessor.IsCompleted && predecessor.CanAutoReturn)
                ReturnCompletion(predecessor, dependsOn.Gen);
        }

        // 主线程协作完成

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCompletedOrExpired(ManagedCompletion completion, int generation) =>
            Volatile.Read(ref completion.Generation) != generation || completion.IsCompleted;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void CompleteSchedule(ManagedCompletion completion, int expectedGeneration)
        {
            if (completion == null || IsCompletedOrExpired(completion, expectedGeneration)) return;
            for (int i = 0; i < 2048; i++)
            {
                if (IsCompletedOrExpired(completion, expectedGeneration)) return;
                if ((i & 15) == 0 && TryAssistOne(completion.SchedulerEpoch) && IsCompletedOrExpired(completion, expectedGeneration)) return;
                Thread.SpinWait(1);
            }
            Thread.Yield();
            for (int i = 0; i < 256; i++)
            {
                if (IsCompletedOrExpired(completion, expectedGeneration)) return;
                if ((i & 15) == 0 && TryAssistOne(completion.SchedulerEpoch) && IsCompletedOrExpired(completion, expectedGeneration)) return;
                Thread.SpinWait(1);
            }
            while (!IsCompletedOrExpired(completion, expectedGeneration))
            {
                if (completion.Wait(CompleteAssistInterval)) break;
                TryAssistOne(completion.SchedulerEpoch);
            }
        }

        private static void WorkerLoop()
        {
            var queue = _queue!;
            while (true)
            {
                bool draining = _shutdown;
                // Check before the final dequeue so an accepted caller cannot publish behind the drain.
                bool mayExit = draining && Volatile.Read(ref _activeOperations) == 0;
                if (queue.TryDequeue(out var task))
                {
                    try { ExecuteTileTask(task); }
                    catch (Exception ex)
                    {
                        // 兜底：任何漏网异常都不得带走 worker；只记日志并继续消费队列。
                        try { Console.Error.WriteLine($"[ManagedJobScheduler] worker recovered from {ex.GetType().Name}: {ex.Message}"); } catch { }
                    }
                    continue;
                }
                if (mayExit) return;
                if (draining) Thread.Yield();
                else WaitForWork(queue);
            }
        }

        private static void WaitForWork(ConcurrentQueue<ManagedTileTask> queue)
        {
            for (int i = 0; i < 256; i++)
            {
                if (_shutdown || !queue.IsEmpty) return;
                Thread.SpinWait(16);
            }
            lock (_wakeLock)
            {
                while (!_shutdown && queue.IsEmpty) Monitor.Wait(_wakeLock);
            }
        }

        /// <summary>
        /// 执行描述符，释放执行上下文并结算完成计数和直接任务的 payload。
        /// 对齐 C++ ChaseLevScheduler::ExecuteAndRelease。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ExecuteTileTask(ManagedTileTask task)
        {
            // 空描述符不执行。
            if (task.Runner == null) return;
            bool profile = task.ProfilerNameHash != 0 && JobProfiler.Enabled;
            long profileStart = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            // 对齐 Native 回调：设置执行深度，使 EntityManager 的 IsExecutingJob 检测
            // 在 Managed fallback 下同样生效——否则 job 内结构变更会自等待自 → 死锁。
            NativeJobCore.EnterJobExecution();
            // 并行写冲突检测 ctx：取本 job 调度时分配的唯一 ctx（同一 job 的所有 tile 共用 → 同 ctx 放行）
            nint ctx = task.Completion?.HostCtx ?? 0;
            nint prevCtx = EntJoy.Collections.JobIdentity.CurrentContext;
            EntJoy.Collections.JobIdentity.SetCurrentContext(ctx);
            try
            {
                task.Runner(task.Job, task.Start, task.Count);
            }
            catch (Exception ex)
            {
                task.Completion?.RecordException(ex);
            }
            finally
            {
                if (profile)
                {
                    try
                    {
                        ProfilerRecorder.Record(task.ProfilerNameHash, profileStart, System.Diagnostics.Stopwatch.GetTimestamp(),
                            Environment.CurrentManagedThreadId, task.ProfilerJobKind);
                    }
                    catch { }
                }
                NativeJobCore.ExitJobExecution();
                // 写声明不在此（tile 级）释放：tile 级释放会与仍在运行的同 ctx tile 竞争，导致 _writerCtx 残留该 ctx
                // → Complete() 后主线程被误拦。由完成点 ManagedJobHandle.Signal 统一释放（与 Native 侧 Cleanup 一致）。
                EntJoy.Collections.JobIdentity.SetCurrentContext(prevCtx);
                try { task.Release?.Invoke(task.Job); }
                catch (Exception ex) { task.Completion?.RecordException(ex); }
                try { task.Completion?.Signal(); }
                catch (Exception ex)
                {
                    // Signal 内部已对安全声明/回调异常兜底并记录到完成体；此处只记录日志，
                    // 不再触碰可能已归还复用的 completion。
                    try { Console.Error.WriteLine($"[ManagedJobScheduler] completion signal failed: {ex.GetType().Name}: {ex.Message}"); } catch { }
                }
            }
        }

        private static bool TryAssistOne(int epoch)
        {
            if (!TryEnterOperation(epoch)) return false;
            try
            {
                if (!_queue!.TryDequeue(out var task)) return false;
                ExecuteTileTask(task);
                return true;
            }
            finally { ExitOperation(); }
        }

        /// <summary>按已发布描述符数量唤醒等待者；唤醒不累积计数许可。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WakeWorkers(int taskCount)
        {
            lock (_wakeLock)
            {
                int count = Math.Min(taskCount, _workerCount);
                if (count == _workerCount)
                    Monitor.PulseAll(_wakeLock);
                else
                    for (int i = 0; i < count; i++) Monitor.Pulse(_wakeLock);
            }
        }

        private static void PublishTokens(ManagedTileTask task, int count)
        {
            for (int i = 0; i < count; i++)
            {
                task.Start = i;
                _queue!.Enqueue(task);
            }
            WakeWorkers(count);
        }

        private static ManagedJobHandle ScheduleDirect<T>(ref T job, JobRunner runner, int count, ManagedJobHandle dependsOn,
            int profilerKind = 0)
            where T : struct
        {
            var completion = RentCompletion();
            object box;
            try { box = JobBoxPool<T>.Rent(job); }
            catch
            {
                ReturnCompletion(completion, completion.Generation);
                throw;
            }
            completion.HostCtx = NextCtx();
            var task = new ManagedTileTask(box, runner, JobBoxPool<T>.Release, completion, 0, count)
            {
                ProfilerNameHash = RegisterProfilerName<T>(),
                ProfilerJobKind = profilerKind
            };
            try { Submit(dependsOn, task, 1); }
            catch
            {
                JobBoxPool<T>.Release(box);
                ReturnCompletion(completion, completion.Generation);
                throw;
            }
            return new ManagedJobHandle(completion);
        }

        private static readonly JobRunner ManagedParallelBatchRunner =
            static (state, preferred, _) => ((ManagedParallelBatch)state).Run(preferred);

        private static ManagedJobHandle ScheduleParallel<T>(ref T job, int length, int innerBatchCount, ManagedJobHandle dependsOn)
            where T : struct, IJobParallelFor
        {
            int executors = _workerCount + 1;
            long targetTiles = (long)_workerCount * 16;
            // 与原生 Scheduler::ScheduleParallelForBatch 一致：负 innerBatchCount = 强制
            // abs(innerBatchCount) 的内批（int.MinValue 已在入口拒绝）；0/正数按显式/自动分块。
            int requestedBatch = innerBatchCount < 0 ? -innerBatchCount : innerBatchCount;
            int batch = requestedBatch > 0 ? requestedBatch : Math.Max(16, (int)((length + targetTiles - 1) / targetTiles));
            int tiles = 1 + (length - 1) / batch;
            if (tiles == 1) return ScheduleDirect(ref job, ParallelRunner<T>.Run, length, dependsOn, 2);

            var completion = RentCompletion();
            int tokens = Math.Min(tiles, executors);
            completion.Remaining = tokens;
            completion.HostCtx = NextCtx();
            object? box = null;
            ManagedParallelBatch work;
            try
            {
                box = JobBoxPool<T>.Rent(job);
                work = new ManagedParallelBatch(box, ParallelRunner<T>.Run, JobBoxPool<T>.Release,
                    completion, length, batch, tiles, executors);
            }
            catch
            {
                if (box != null) JobBoxPool<T>.Release(box);
                ReturnCompletion(completion, completion.Generation);
                throw;
            }
            var task = new ManagedTileTask(work, ManagedParallelBatchRunner, null, completion, 0, 1)
            {
                ProfilerNameHash = RegisterProfilerName<T>(),
                ProfilerJobKind = 2
            };
            try { Submit(dependsOn, task, tokens); }
            catch
            {
                JobBoxPool<T>.Release(box);
                ReturnCompletion(completion, completion.Generation);
                throw;
            }
            return new ManagedJobHandle(completion);
        }

        internal delegate void JobRunner(object boxed, int start, int count);

        private static ulong RegisterProfilerName<T>() where T : struct
        {
            if (!JobProfiler.Enabled) return 0;
            Type type = typeof(T);
            string name = type.FullName ?? type.Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            return hash;
        }

        private static class JobBoxPool<T> where T : struct
        {
            private static object? _freeBox;
            public static readonly Action<object> Release = static box =>
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) Unsafe.Unbox<T>(box) = default;
                Interlocked.Exchange(ref _freeBox, box);
            };

            public static object Rent(in T job)
            {
                var box = Interlocked.Exchange(ref _freeBox, null);
                if (box == null) return job;
                Unsafe.Unbox<T>(box) = job;
                return box;
            }
        }

        private static class SingleRunner<T> where T : struct, IJob
        {
            public static readonly JobRunner Run = static (boxed, _, _) => ((T)boxed).Execute();
        }

        private static class ParallelRunner<T> where T : struct, IJobParallelFor
        {
            public static readonly JobRunner Run = static (boxed, start, count) =>
            {
                var job = (T)boxed;
                int end = start + count;
                for (int i = start; i < end; i++) job.Execute(i);
            };
        }
    }
}
