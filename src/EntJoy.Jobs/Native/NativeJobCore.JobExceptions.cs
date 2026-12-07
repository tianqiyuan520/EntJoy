using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        // 按 batchId 归集的 Job 异常。Complete(h) 只抛本 batch 的异常；batch 0 为未归属异常。
        private static readonly object _exceptionLock = new();
        private static Dictionary<ulong, List<ExceptionDispatchInfo>> _recordedJobExceptions = new();
        private const int MaxRecordedJobExceptionsPerBatch = 16;
        private static int _droppedJobExceptionCount;
        // 快速门控：>0 表示有待取异常，避免每次 Complete 都 lock+查字典（异常是罕见路径）。
        private static int _pendingJobExceptionCount;

        /// <summary>
        /// 是否有待取的 Job 异常（罕见路径）。Complete 用它门控一次 `JobSystem_GetDiagnosticBatchId`
        /// 的 P/Invoke：计数器为 0 时该 batch 不可能有已记录异常（记录必先自增），
        /// 与 <see cref="ThrowRecordedJobExceptions"/> 的首行判断完全等价。
        /// </summary>
        internal static bool HasPendingJobExceptions => Volatile.Read(ref _pendingJobExceptionCount) != 0;

        internal static void RecordJobException(ulong batchId, Exception exception)
        {
            lock (_exceptionLock)
            {
                if (!_recordedJobExceptions.TryGetValue(batchId, out var list))
                {
                    list = new List<ExceptionDispatchInfo>();
                    _recordedJobExceptions[batchId] = list;
                }
                if (list.Count >= MaxRecordedJobExceptionsPerBatch)
                {
                    _droppedJobExceptionCount++;
                    return;
                }
                list.Add(ExceptionDispatchInfo.Capture(exception));
                Interlocked.Increment(ref _pendingJobExceptionCount);
            }
        }

        private static void ThrowAll(List<ExceptionDispatchInfo> captured)
        {
            if (captured.Count == 0) return;
            if (captured.Count == 1)
            {
                ExceptionDispatchInfo.Capture(captured[0].SourceException).Throw();
            }

            var exceptions = new List<Exception>(captured.Count);
            foreach (var ei in captured)
                exceptions.Add(ei.SourceException);
            throw new AggregateException("One or more scheduled C# jobs failed.", exceptions);
        }

        /// <summary>抛出所有已记录的 Job 异常（跨所有 batch，含未归属的 batch 0）。</summary>
        internal static void FlushRecordedExceptions()
        {
            if (Volatile.Read(ref _pendingJobExceptionCount) == 0) return;
            List<ExceptionDispatchInfo> all = new();
            int dropped;
            lock (_exceptionLock)
            {
                foreach (var list in _recordedJobExceptions.Values)
                    all.AddRange(list);
                _recordedJobExceptions.Clear();
                Interlocked.Exchange(ref _pendingJobExceptionCount, 0);
                dropped = _droppedJobExceptionCount;
                _droppedJobExceptionCount = 0;
            }
            if (dropped > 0)
                Console.Error.WriteLine($"[JobSystem] {dropped} job exceptions dropped (per-batch cap {MaxRecordedJobExceptionsPerBatch}).");
            ThrowAll(all);
        }

        /// <summary>
        /// 句柄被释放而未 Complete 时，该批已记录的异常没有归属者。
        /// Release 语义是"放弃等待"，不能抛；但也不能静默丢弃 —— 打印出来，让失败可见。
        /// </summary>
        internal static void ReportOrphanedJobExceptions(IntPtr handle)
        {
            if (Volatile.Read(ref _pendingJobExceptionCount) == 0) return;
            ulong batchId = JobSystem_GetDiagnosticBatchId(handle);
            if (batchId == 0) return;
            List<ExceptionDispatchInfo> captured = null;
            lock (_exceptionLock)
            {
                if (_recordedJobExceptions.TryGetValue(batchId, out captured))
                    _recordedJobExceptions.Remove(batchId);
                if (_recordedJobExceptions.Count == 0)
                    Interlocked.Exchange(ref _pendingJobExceptionCount, 0);
            }
            if (captured == null || captured.Count == 0) return;
            Console.Error.WriteLine(
                $"[JobSystem] {captured.Count} job exception(s) discarded: the handle was released without Complete().");
            foreach (var info in captured)
            {
                try { info.Throw(); }
                catch (Exception ex) { Console.Error.WriteLine("  " + ex.GetType().Name + ": " + ex.Message); }
            }
        }

        /// <summary>
        /// 取走多个批（本句柄 + 其子批）的异常。Combine 出来的句柄只有一个 batchId，
        /// 子批的异常记录挂在各自的 id 上：只取本句柄会静默丢子批异常。
        /// </summary>
        internal static void ThrowRecordedJobExceptions(ReadOnlySpan<ulong> batchIds)
        {
            if (Volatile.Read(ref _pendingJobExceptionCount) == 0) return;
            List<ExceptionDispatchInfo> captured = null;
            int dropped = 0;
            lock (_exceptionLock)
            {
                for (int i = 0; i < batchIds.Length; i++)
                {
                    ulong id = batchIds[i];
                    if (id == 0 || !_recordedJobExceptions.TryGetValue(id, out var list)) continue;
                    _recordedJobExceptions.Remove(id);
                    (captured ??= new List<ExceptionDispatchInfo>()).AddRange(list);
                }
                if (_recordedJobExceptions.Count == 0)
                    Interlocked.Exchange(ref _pendingJobExceptionCount, 0);
                if (captured != null)
                {
                    dropped = _droppedJobExceptionCount;
                    _droppedJobExceptionCount = 0;
                }
            }
            if (captured == null || captured.Count == 0) return;
            if (dropped > 0)
                Console.Error.WriteLine($"[JobSystem] {dropped} job exceptions dropped (per-batch cap {MaxRecordedJobExceptionsPerBatch}).");
            ThrowAll(captured);
        }

        internal static void ThrowRecordedJobExceptions(ulong batchId)
        {
            if (Volatile.Read(ref _pendingJobExceptionCount) == 0) return;
            List<ExceptionDispatchInfo> captured;
            int dropped;
            lock (_exceptionLock)
            {
                if (!_recordedJobExceptions.TryGetValue(batchId, out captured))
                {
                    // 本 batch 无异常；仅当字典已清空时才关闭门控（其他 batch 的异常仍在等待被取走）
                    if (_recordedJobExceptions.Count == 0)
                        Interlocked.Exchange(ref _pendingJobExceptionCount, 0);
                    return;
                }
                _recordedJobExceptions.Remove(batchId);
                if (_recordedJobExceptions.Count == 0)
                    Interlocked.Exchange(ref _pendingJobExceptionCount, 0);
                dropped = _droppedJobExceptionCount;
                _droppedJobExceptionCount = 0;
            }
            if (dropped > 0)
                Console.Error.WriteLine($"[JobSystem] {dropped} job exceptions dropped (per-batch cap {MaxRecordedJobExceptionsPerBatch}).");
            ThrowAll(captured);
        }
    }
}
