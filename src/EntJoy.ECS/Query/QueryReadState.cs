using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>查询和只读 lookup 的借用版本；由生成代码与运行时共用。</summary>
    public readonly struct QueryReadState
    {
        private readonly QueryBorrowToken _token;
        internal bool IsCurrent => _token != null && !_token.Invalidated;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public QueryReadState(EntityManager manager, bool trackRelationships)
        {
            _token = manager?.GetQueryBorrowVersion(trackRelationships).Borrow();
            Validate();
        }

        /// <summary>校验由 EntityManager 创建的查询借用；默认状态不能用于此入口。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ValidateTracked()
        {
            if (_token == null) throw new InvalidOperationException("The query has not been initialized.");
            if (_token.Invalidated)
                throw _token.InvalidatedException();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Validate()
        {
            if (_token != null && _token.Invalidated)
                throw _token.InvalidatedException();
        }
    }

    // 每个管理器分别保存结构和关系借用源；当前代次按需创建并由视图共享。
    internal sealed class QueryBorrowVersion
    {
        private QueryBorrowToken _current;
        private long _generation;
        private bool _disposed;

        internal QueryBorrowToken Borrow()
        {
            while (true)
            {
                if (Volatile.Read(ref _disposed)) throw InvalidatedException();
                long generation = Volatile.Read(ref _generation);
                var token = Volatile.Read(ref _current);
                if (token != null && token.Generation == generation)
                {
                    if (Volatile.Read(ref _disposed)) throw InvalidatedException();
                    if (Volatile.Read(ref _generation) != generation) continue;
                    return token;
                }

                var created = new QueryBorrowToken(this, generation);
                var existing = Interlocked.CompareExchange(ref _current, created, null);
                if (existing != null)
                {
                    if (existing.Generation == generation && Volatile.Read(ref _generation) == generation)
                    {
                        if (Volatile.Read(ref _disposed)) throw InvalidatedException();
                        return existing;
                    }
                    continue;
                }
                // 安装前的一瞬间发生了结构/关系变更：该令牌对应的视图可能已过时，立即作废后重新借。
                if (Volatile.Read(ref _generation) != generation)
                {
                    Invalidate();
                    continue;
                }
                // Dispose 可能在我们安装前跑完 Invalidate：此时不能再发布一个仍然有效的令牌。
                if (Volatile.Read(ref _disposed))
                {
                    Invalidate();
                    throw InvalidatedException();
                }
                return created;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Invalidate()
        {
            // 代次必须单调推进（即使当前没有令牌），否则 Borrow 在空窗内安装的令牌会永久有效。
            Interlocked.Increment(ref _generation);
            var token = Interlocked.Exchange(ref _current, null);
            if (token != null) token.Invalidated = true;
        }

        internal void Dispose()
        {
            Volatile.Write(ref _disposed, true);
            Invalidate();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal Exception InvalidatedException() => Volatile.Read(ref _disposed)
            ? new ObjectDisposedException(nameof(EntityManager))
            : new InvalidOperationException("Structural or relationship change invalidated the query or read-only view.");
    }

    internal sealed class QueryBorrowToken
    {
        private readonly QueryBorrowVersion _source;
        internal volatile bool Invalidated;
        internal readonly long Generation;

        internal QueryBorrowToken(QueryBorrowVersion source, long generation)
        {
            _source = source;
            Generation = generation;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal Exception InvalidatedException() => _source.InvalidatedException();
    }
}
