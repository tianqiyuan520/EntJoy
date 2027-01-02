using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.JobSystem.Managed
{
    /// <summary>
    /// 托管 Job 句柄。用原子计数（Remaining）跟踪一个 job 的完成状态。
    /// 完全独立于原生 NativeJobScheduler，可脱离 NativeDll 使用。
    /// 非线程安全的字段仅为主线程初始化用；完成标志用原子操作。
    /// </summary>
    public struct ManagedJobHandle
    {
        internal ManagedCompletion Completion;
        internal int Gen; // 分配时的槽位代际快照：槽位被复用（归还后重租）时代际变化，旧 handle 据此判定过期，杜绝 ABA 误操作
        internal int Epoch;

        internal ManagedJobHandle(ManagedCompletion completion)
        {
            Completion = completion;
            Gen = completion.Generation;
            Epoch = completion.SchedulerEpoch;
        }

        /// <summary>是否已完成（Remaining 归零且读声明已释放；若槽位已被复用，本 handle 视为已完成/过期）。</summary>
        public bool IsCompleted => IsExpired || Completion.IsCompleted;

        /// <summary>阻塞等待完成。等待后尝试回池复用（若由托管调度器分配）。</summary>
        public void Complete()
        {
            var c = Completion;
            if (c == null || IsExpired) return; // 槽位已复用 → 本 handle 过期，避免误操作新 job（防 ABA）
            NativeJobCore.EnsureCanComplete();
            ManagedJobScheduler.CompleteSchedule(c, Gen);

            var error = TakeResult(out var members);
            if (members == null)
            {
                if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
                return;
            }

            List<Exception> failures = error == null ? null : new List<Exception> { error };
            Stack<ManagedJobHandle[]> nested = null;
            do
            {
                foreach (var member in members)
                {
                    var failure = member.TakeResult(out var childMembers);
                    if (failure != null) (failures ??= new List<Exception>()).Add(failure);
                    if (childMembers != null) (nested ??= new Stack<ManagedJobHandle[]>()).Push(childMembers);
                }
            } while (nested != null && nested.TryPop(out members));

            if (failures == null) return;
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException("One or more scheduled jobs failed.", failures);
        }

        private Exception TakeResult(out ManagedJobHandle[] members)
        {
            members = null;
            var c = Completion;
            if (c == null || IsExpired) return null;
            lock (c.SyncRoot)
            {
                // 代际检查、读取结果和归还必须针对同一个槽位属主。
                if (IsExpired) return null;
                var error = c.ReadException();
                members = c.CombinedMembers;
                c.CombinedMembers = null;
                Volatile.Write(ref c.LastExplicitGeneration, Gen);
                ManagedJobScheduler.ReturnCompletion(c, Gen);
                return error;
            }
        }

        /// <summary>槽位是否已被复用（代际不匹配）→ 本 handle 过期，不再有效引用原 job。</summary>
        internal bool IsExpired => Completion == null || Epoch != ManagedJobScheduler.Epoch ||
            Volatile.Read(ref Completion.Generation) != Gen;

        /// <summary>槽位被自动回收但原作业已完成：作为依赖时等价于已完成，不是丢失依赖。</summary>
        internal bool IsSatisfiedAutoReturned =>
            Completion != null && IsExpired && Epoch == ManagedJobScheduler.Epoch &&
            Volatile.Read(ref Completion.LastExplicitGeneration) != Gen;

        /// <summary>合并多个依赖，等待所有成员并报告尚未观察的成员异常。</summary>
        public static ManagedJobHandle CombineDependencies(ManagedJobHandle[] handles)
        {
            if (handles == null || handles.Length == 0)
                return default;

            var members = FlattenMembers(handles);
            if (members.Count == 0)
                return default;
            if (members.Count == 1)
                return members[0];

            var memberArray = members.ToArray();
            // 组合句柄可以只用于调度依赖，独立对象允许调用方丢弃它后由 GC 回收。
            var combined = new ManagedCompletion(ManagedJobScheduler.Epoch) { Remaining = memberArray.Length, CombinedMembers = memberArray };
            Action signal = combined.Signal;
            foreach (var h in memberArray)
            {
                if (h.IsExpired || !h.Completion.TryMarkAutoReturn(h.Gen))
                {
                    signal();
                    continue;
                }
                h.Completion.OnCompleted(signal, h.Gen);
                if (h.Completion.IsCompleted && h.Completion.CanAutoReturn)
                    ManagedJobScheduler.ReturnCompletion(h.Completion, h.Gen);
            }
            return new ManagedJobHandle(combined);
        }

        private static List<ManagedJobHandle> FlattenMembers(ManagedJobHandle[] handles)
        {
            var result = new List<ManagedJobHandle>(handles.Length);
            var pending = new Stack<ManagedJobHandle>(handles.Length);
            var expanded = new HashSet<ManagedCompletion>();
            for (int i = handles.Length - 1; i >= 0; i--)
                pending.Push(handles[i]);

            while (pending.Count != 0)
            {
                var handle = pending.Pop();
                if (handle.Completion == null) continue;
                if (handle.IsExpired)
                {
                    if (handle.IsSatisfiedAutoReturned) continue;
                    throw new InvalidOperationException(
                        "The dependsOn handle is no longer valid; it was already completed or released.");
                }
                var completion = handle.Completion;
                ManagedJobHandle[] nested;
                lock (completion.SyncRoot)
                    nested = completion.CombinedMembers;
                if (nested != null && expanded.Add(completion))
                {
                    // 外层组合直接等待叶子节点。旧组合仍保留自己的句柄语义，完成后自动回收。
                    completion.TryMarkAutoReturn(handle.Gen);
                    for (int i = nested.Length - 1; i >= 0; i--)
                        pending.Push(nested[i]);
                    continue;
                }
                result.Add(handle);
            }
            return result;
        }
    }

    /// <summary>
    /// 完成计数体（class 引用）。原子递减 Remaining，归零时触发完成回调。
    /// </summary>
    public sealed class ManagedCompletion
    {
        // 原子完成计数。正值 = 未完成任务数；归零表示完成。
        internal int Remaining = 1;
        private Action _onComplete;
        private readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
        internal readonly object SyncRoot = new object();

        // 预分配池管理字段（由 ManagedJobScheduler 管理）
        internal int SlotIndex = -1;   // 在预分配槽位池中的索引（-1 = 池外兜底分配）
        internal int NextFree = -1;    // 自由栈链表的下一个索引（-1 = 栈尾）
        internal readonly int SchedulerEpoch;
        internal int Generation;       // 槽位代际：每次被 Rent 分配新 job 时递增；旧 handle 存快照以判过期（防 ABA）
        internal int _returned;        // 1=已归还/自动归还（幂等防 double-return）。归还后保持 1，Rent 新 job 时清 0。
        internal int _autoReturn;      // 1=此 job 完成后由调度器自动归还（依赖链中间 handle，防泄漏）；一律经 Volatile.Read/Write 访问
        internal Exception _exception; // 首个 job 异常（first-wins），供异常传播；Reset 时清空
        internal ManagedJobHandle[] CombinedMembers;
        internal bool CanAutoReturn => Volatile.Read(ref CombinedMembers) == null && ReadException() == null;
        internal nint HostCtx;         // 此 job 的并行冲突检测执行上下文（Managed 侧由 ManagedJobScheduler.NextCtx 每次调度分配，0=未设置）。Signal 归零时释放其写/读声明。
        internal int _declReleased;    // 1=读声明已释放。Remaining 归零发生在释放之前，故"已完成"必须等它置位：否则主线程 Complete() 立即返回、紧接着访问容器会被读者护栏误拦。
        internal int _completing;      // 1=已进入完成发布，回调尚未派发完；期间 OnCompleted 直接执行，避免漏登记。
        internal int LastExplicitGeneration = -1; // 最近一次由调用方 Complete 归还的代次；该代句柄不可再作依赖。

        internal ManagedCompletion(int schedulerEpoch) => SchedulerEpoch = schedulerEpoch;

        /// <summary>记录首个 job 异常（并发安全：多个分片/线程竞争时只保留第一个）。</summary>
        internal void RecordException(Exception ex)
        {
            if (ex != null) Interlocked.CompareExchange(ref _exception, ex, null);
        }

        /// <summary>读取已记录的异常（无则 null）。</summary>
        internal Exception ReadException() => Volatile.Read(ref _exception);

        internal bool TryMarkAutoReturn(int expectedGeneration)
        {
            lock (SyncRoot)
            {
                if (Generation != expectedGeneration || _returned != 0)
                    return false;
                Volatile.Write(ref _autoReturn, 1);
                return true;
            }
        }

        /// <summary>重置为可复用状态。不清 _returned/Geration（归还后保持，直到被新 job Rent 时更新）。</summary>
        internal void Reset()
        {
            Remaining = 1;
            Volatile.Write(ref _declReleased, 0);
            HostCtx = 0;   // 槽位复用时不继承上一个 job 的 ctx（新 job 由调度器重新分配）
            _onComplete = null;
            _exception = null;
            _done.Reset();
            _autoReturn = 0;
            Volatile.Write(ref _completing, 0);
        }

        /// <summary>注册完成回调；完成、回收和重租与注册串行化，防止回调丢失。</summary>
        internal void OnCompleted(Action callback, int expectedGeneration)
        {
            Action invoke = null;
            lock (SyncRoot)
            {
                if (Generation != expectedGeneration || _returned != 0 || IsCompleted || _completing != 0)
                {
                    invoke = callback;
                }
                else
                {
                    var cur = _onComplete;
                    _onComplete = cur == null ? callback : (Action)Delegate.Combine(cur, callback);
                }
            }
            ManagedJobScheduler.DispatchCompletionCallbacks(invoke);
        }

        /// <summary>最后一个片段释放声明并发布完成；回调派发与槽位回收串行化。</summary>
        internal void Signal()
        {
            if (Interlocked.Decrement(ref Remaining) == 0)
            {
                Action callbacks;
                bool autoReturn;
                int completedGeneration;
                lock (SyncRoot)
                {
                    completedGeneration = Volatile.Read(ref Generation);
                    Volatile.Write(ref _completing, 1);
                    // 安全声明释放/回调异常不得逃出执行线程：记录到本完成体并继续发布完成信号，
                    // 否则等待方（Complete/依赖回调）会永久挂起，worker 也会被未处理异常杀死。
                    try { SafetyHandleManager.ReleaseJobDeclarations(HostCtx); }
                    catch (Exception ex) { RecordException(ex); }
                    callbacks = _onComplete;
                    _onComplete = null;
                    // 单作业成功后可归还槽位。失败和组合成员由 Complete 观察。
                    autoReturn = Volatile.Read(ref _autoReturn) == 1 &&
                        Volatile.Read(ref _returned) == 0 && CanAutoReturn;
                }

                try { ManagedJobScheduler.DispatchCompletionCallbacks(callbacks); }
                catch (Exception ex)
                {
                    // 回调链失败已经由 DispatchCompletionCallbacks 保证其余回调都执行过；
                    // 记录异常并禁止自动回收，交给 Complete/Release 观察。
                    RecordException(ex);
                    autoReturn = false;
                }
                lock (SyncRoot)
                {
                    if (Volatile.Read(ref Generation) != completedGeneration || _returned != 0)
                        return;
                    Volatile.Write(ref _declReleased, 1);
                    _done.Set();
                }
                if (autoReturn)
                    ManagedJobScheduler.ReturnCompletion(this, completedGeneration);
            }
        }

        /// <summary>当前是否已完成</summary>
        internal bool IsCompleted => Volatile.Read(ref Remaining) == 0 && Volatile.Read(ref _declReleased) == 1;

        /// <summary>带超时阻塞等待完成；超时返回 false（供 Complete 周期协助使用：完成即真，超时则由调用方协助推进）。</summary>
        internal bool Wait(TimeSpan timeout)
        {
            if (IsCompleted) return true;
            return _done.Wait(timeout);
        }
    }
}
