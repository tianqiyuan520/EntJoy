using System;
using System.Collections.Concurrent;
using System.Threading;

namespace EntJoy.ECS
{
    internal sealed class WriterEntry
    {
        public long Token;
        public int Active;
        public int Disposed;
    }

    internal readonly struct WriterLease : IDisposable
    {
        private readonly WriterEntry _entry;
        internal WriterLease(WriterEntry entry) => _entry = entry;
        public void Dispose() => Interlocked.Decrement(ref _entry.Active);
    }

    /// <summary>
    /// 以 writer 状态地址为键登记生命周期。Dispose 先摘除并等待在飞操作退出，再释放 writer 表，
    /// 已发放的 ParallelWriter 之后只会得到 ObjectDisposedException，不会解引用已释放内存。
    /// </summary>
    internal static unsafe class ParallelWriterLifetime
    {
        private static readonly ConcurrentDictionary<nint, WriterEntry> Entries = new();
        private static long s_nextToken;

        internal static long Register(void* state)
        {
            if (state == null) return 0;
            while (true)
            {
                if (Entries.TryGetValue((nint)state, out var existing))
                    return existing.Token;
                var entry = new WriterEntry { Token = Interlocked.Increment(ref s_nextToken) };
                if (Entries.TryAdd((nint)state, entry)) return entry.Token;
            }
        }

        internal static WriterLease Enter(void* state, long token)
        {
            if (state == null)
                throw new InvalidOperationException("ParallelWriter 未初始化（请用 DeferredCommandBuffer.CreateParallelWriter 获取）。");
            if (token == 0 || !Entries.TryGetValue((nint)state, out var entry) || entry.Token != token)
                throw new ObjectDisposedException(nameof(ParallelWriter), "ParallelWriter 所属的 DeferredCommandBuffer 已释放。");
            Interlocked.Increment(ref entry.Active);
            // 与 Dispose 的 Exchange 成对使用完整栅栏，避免两侧都读到旧值后提前释放 writer 表。
            if (Interlocked.CompareExchange(ref entry.Disposed, 0, 0) != 0)
            {
                Interlocked.Decrement(ref entry.Active);
                throw new ObjectDisposedException(nameof(ParallelWriter), "ParallelWriter 所属的 DeferredCommandBuffer 已释放。");
            }
            return new WriterLease(entry);
        }

        internal static void Dispose(void* state)
        {
            if (state == null) return;
            if (!Entries.TryRemove((nint)state, out var entry)) return;
            Interlocked.Exchange(ref entry.Disposed, 1);
            var spin = new SpinWait();
            while (Interlocked.CompareExchange(ref entry.Active, 0, 0) != 0) spin.SpinOnce();
        }
    }
}
