using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// 查询结果的一个 Chunk：按组件类型取列 Span，调用方在 Span 上写循环。
    /// 不带泛型参数，任意组件组合共用一个类型。
    /// </summary>
    public readonly ref struct QueryChunk
    {
        private readonly ref readonly Chunk _chunk;
        private readonly EntityManager.QueryIterationLease _iterationLease;
        private readonly QueryReadState _readState;
        private readonly int _start;
        private readonly int _count;

        internal QueryChunk(in Chunk chunk, EntityManager.QueryIterationLease iterationLease, QueryReadState readState, int start, int count)
        {
            _chunk = ref chunk;
            _iterationLease = iterationLease;
            _readState = readState;
            _start = start;
            _count = count;
        }

        public int Count { get { _iterationLease.Validate(); _readState.Validate(); return _count; } }

        /// <summary>取该 Chunk 上 T 列的有效实体区间；T 不在原型里时 <see cref="Archetype.GetComponentTypeIndex{T}"/> 会抛出。
        /// shared 组件每块只有一份值，关系列只读。关系数据可通过泛型 Chunk 查询的 GetReadOnlySpan 访问。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe Span<T> Span<T>() where T : struct
        {
            _iterationLease.Validate();
            _readState.Validate();
            ComponentTypeManager.CheckWritableAccess<T>();
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared)
                throw new NotSupportedException("shared 组件每块一份值，没有逐实体列，不能用 Span<T> 读取。");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            if (pointer == null)
                throw new NotSupportedException("This component has no contiguous per-entity column.");
            return new Span<T>((T*)pointer + _start, _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe ReadOnlySpan<T> ReadOnlySpan<T>() where T : struct
        {
            _iterationLease.Validate();
            _readState.Validate();
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared)
                throw new NotSupportedException("Shared components have one value per chunk and no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            if (pointer == null)
                throw new NotSupportedException("This component has no contiguous per-entity column.");
            return new ReadOnlySpan<T>((T*)pointer + _start, _count);
        }
    }

    /// <summary>
    /// 按共享查询游标遍历匹配的 Chunk 区间，每次返回当前块内连续命中的实体段。
    /// 可按组件类型取得该实体段对应的列 Span。
    /// </summary>
    public ref struct QueryChunkEnumerator
    {
        private QueryTraversalCursor _cursor;
        private readonly EntityManager.QueryIterationLease _iterationLease;
        private readonly QueryReadState _readState;
        private QueryChunk _current;
        private bool _completed;

        public QueryChunkEnumerator(EntityManager manager, QueryBuilder builder)
        {
            var lease = manager.EnterQueryIteration();
            try
            {
                _cursor = new QueryTraversalCursor(manager, builder, Array.Empty<ComponentType>());
                _readState = builder.HasRelationshipFilter ? new QueryReadState(manager, trackRelationships: true) : default;
                _current = default;
                _iterationLease = lease;
                _completed = false;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        public QueryChunk Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (_completed) return false;
            _iterationLease.Validate();
            QueryTraversalCursor.Next(ref _cursor);
            if (!_cursor.HasChunk)
            {
                Dispose();
                return false;
            }
            _current = new QueryChunk(in _cursor.ChunkReference, _iterationLease, _readState, _cursor.Slot, _cursor.RangeEnd - _cursor.Slot);
            return true;
        }

        public void Dispose()
        {
            _completed = true;
            _iterationLease.Dispose();
        }
    }

    /// <summary>Chunk 级查询视图，可通过 <c>world.Query&lt;A,B&gt;()</c> 直接枚举。</summary>
    public readonly ref struct QueryChunks
    {
        private readonly EntityManager _entityManager;
        private readonly QueryBuilder _builder;

        internal QueryChunks(EntityManager entityManager, QueryBuilder builder)
        {
            _entityManager = entityManager;
            _builder = builder;
        }

        public QueryChunkEnumerator GetEnumerator() => new QueryChunkEnumerator(_entityManager, _builder);
    }
}
