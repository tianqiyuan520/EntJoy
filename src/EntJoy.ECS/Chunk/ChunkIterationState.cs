using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>枚举推进状态：游标、迭代租约、当前位置标记。生成器发射的各元数 ChunkEnumerator 共用这一份推进逻辑。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct ChunkIterationState
    {
        private QueryTraversalCursor _cursor;
        private readonly EntityManager.QueryIterationLease _lease;
        private bool _hasCurrent;
        private bool _completed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ChunkIterationState(QueryTraversalCursor cursor, EntityManager.QueryIterationLease lease)
        {
            _cursor = cursor;
            _lease = lease;
            _hasCurrent = false;
            _completed = false;
        }

        public readonly QueryTraversalCursor Cursor => _cursor;

        public readonly bool HasCurrent => _hasCurrent;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly void Validate() => _lease.Validate();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryMoveNext()
        {
            if (_completed) return false;
            _lease.Validate();
            QueryTraversalCursor.Next(ref _cursor);
            _hasCurrent = _cursor.HasChunk;
            if (!_hasCurrent) Dispose();
            return _hasCurrent;
        }

        public void Dispose()
        {
            _completed = true;
            _hasCurrent = false;
            _lease.Dispose();
        }
    }
}
