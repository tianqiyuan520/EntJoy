using System;
using System.Runtime.CompilerServices;

// 枚举器按引用暴露 Current（避免每 chunk 一次结构体拷贝），故本文件允许 CS9084。
#pragma warning disable CS9084

namespace EntJoy.ECS
{
    public unsafe ref struct ChunkEnumerator<T0> where T0 : struct
    {
        private static readonly ComponentType[] Columns = { typeof(T0) };
        private ChunkIterationState _state;
        private readonly QueryReadState _readState;
        private ChunkResult<T0> _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkEnumerator(EntityManager manager, QueryBuilder builder)
            : this(manager.GetArchetypeQuery(builder), builder) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkEnumerator(EntityQuery query, QueryBuilder builder)
        {
            var manager = query.EntityManager;
            var lease = manager.EnterQueryIteration();
            try
            {
                _state = new ChunkIterationState(new QueryTraversalCursor(query, builder, Columns), lease);
                _readState = new QueryReadState(manager, builder.HasRelationshipFilter || ComponentTypeManager.IsRelationType<T0>());
                _current = default;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _state.TryMoveNext();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetCurrent()
            => _current = new ChunkResult<T0>(in _state.Cursor.ChunkReference, _state.Cursor.ComponentBase(0), _state.Cursor.Slot, _state.Cursor.RangeEnd - _state.Cursor.Slot, _readState);

        public void Dispose() => _state.Dispose();

        public ref readonly ChunkResult<T0> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!_state.HasCurrent) throw new InvalidOperationException("The enumerator is not positioned on a chunk.");
                _state.Validate();
                SetCurrent();
                return ref _current;
            }
        }
    }

    public unsafe readonly ref struct ChunkResult<T0> where T0 : struct
    {
        private readonly ref readonly Chunk _chunk;
        private readonly nint _base0;
        private readonly int _start;
        private readonly int _count;
        private readonly QueryReadState _readState;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkResult(in Chunk chunk, nint base0, int start, int count, QueryReadState readState)
        {
            _chunk = ref chunk;
            _base0 = base0;
            _start = start;
            _count = count;
            _readState = readState;
        }

        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get { _readState.ValidateTracked(); return _count; } }
        public int Length { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T0> GetSpan0()
        {
            ComponentTypeManager.CheckWritableAccess<T0>(_readState);
            if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new Span<T0>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T0>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T0> GetReadOnlySpan0()
        {
            _readState.ValidateTracked();
            if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new ReadOnlySpan<T0>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T0>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T> Span<T>() where T : struct
        {
            ComponentTypeManager.CheckWritableAccess<T>(_readState);
            if (typeof(T) == typeof(T0))
            {
                if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new Span<T>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T>()), _count);
            }
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared) throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new Span<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> ReadOnlySpan<T>() where T : struct
        {
            _readState.ValidateTracked();
            if (typeof(T) == typeof(T0))
            {
                if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new ReadOnlySpan<T>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T>()), _count);
            }
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared) throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new ReadOnlySpan<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public OptionalSpan<T> ReadOnlyOptional<T>() where T : struct
        {
            _readState.ValidateTracked();
            var componentType = ComponentTypeManager.GetComponentType(typeof(T));
            if (!_chunk.Archetype.TryGetComponentTypeIndex(componentType, out int index))
                return new OptionalSpan<T>(default, false);
            if (_chunk.Archetype.Types[index].IsShared)
                throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new OptionalSpan<T>(new ReadOnlySpan<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count), true);
        }
    }

    public unsafe ref struct ChunkEnumerable<T0> where T0 : struct
    {
        private readonly EntityQuery _query;
        private readonly QueryBuilder _builder;

        internal ChunkEnumerable(EntityQuery query, QueryBuilder builder)
        {
            _query = query;
            _builder = builder;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ChunkEnumerator<T0> GetEnumerator()
            => new ChunkEnumerator<T0>(_query, _builder);

        /// <summary>按块推进、逐实体回调：不构造查询结果，循环体在块循环里展开。</summary>
        public void ForEach<TIter>(ref TIter body) where TIter : struct, IEntityForEach<T0>
        {
            foreach (var chunk in this)
            {
                var c0 = chunk.GetSpan0();
                for (int i = 0; i < c0.Length; i++) body.Execute(ref c0[i]);
            }
        }
    }

    public unsafe ref struct ChunkEnumerable<T0, T1> where T0 : struct where T1 : struct
    {
        private readonly EntityQuery _query;
        private readonly QueryBuilder _builder;

        // 解析只在这里发生一次；枚举器始终拿到已解析的查询，不再区分两种模式。
        internal ChunkEnumerable(EntityManager manager, QueryBuilder builder)
            : this(manager.GetArchetypeQuery(builder), builder) { }

        internal ChunkEnumerable(EntityQuery query, QueryBuilder builder)
        {
            _query = query;
            _builder = builder;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ChunkEnumerator<T0, T1> GetEnumerator()
            => new ChunkEnumerator<T0, T1>(_query, _builder);

        /// <summary>按块推进、逐实体回调：不构造查询结果，循环体在块循环里展开。</summary>
        public void ForEach<TIter>(ref TIter body) where TIter : struct, IEntityForEach<T0, T1>
        {
            foreach (var chunk in this)
            {
                var c0 = chunk.GetSpan0();
                var c1 = chunk.GetSpan1();
#if DEBUG
                for (int i = 0; i < c0.Length; i++)
                {
                    chunk.ValidateBorrow();
                    body.Execute(ref c0[i], ref c1[i]);
                }
#else
                for (int i = 0; i < c0.Length; i++) body.Execute(ref c0[i], ref c1[i]);
#endif
            }
        }
    }

    public unsafe ref struct ChunkEnumerator<T0, T1> where T0 : struct where T1 : struct
    {
        private static readonly ComponentType[] Columns = ComponentTypes<T0, T1>.Share;
        private ChunkIterationState _state;
        private readonly QueryReadState _readState;
        private ChunkResult<T0, T1> _current;
        // 同一块内的多段命中只换起止位置，块级信息（块体、两列基址）复用。
        private int _currentChunkIndex = -1;
        private Chunk _chunkRef;
        private nint _base0;
        private nint _base1;

        // 生成器与 QuerySelection 用这个入口；解析后转交给查询版本，只有一条枚举路径。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkEnumerator(EntityManager manager, QueryBuilder builder)
            : this(manager.GetArchetypeQuery(builder), builder) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkEnumerator(EntityQuery query, QueryBuilder builder)
        {
            var manager = query.EntityManager;
            var lease = manager.EnterQueryIteration();
            try
            {
                _state = new ChunkIterationState(new QueryTraversalCursor(query, builder, Columns), lease);
                _readState = new QueryReadState(manager, builder.HasRelationshipFilter || ComponentTypeManager.IsRelationType<T0>() || ComponentTypeManager.IsRelationType<T1>());
                _current = default;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _state.TryMoveNext();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetCurrent()
        {
            var cursor = _state.Cursor;
            int chunkIndex = cursor.ChunkIndex;
            if (chunkIndex != _currentChunkIndex)
            {
                _currentChunkIndex = chunkIndex;
                _chunkRef = cursor.ChunkReference;
                _base0 = cursor.ComponentBase(0);
                _base1 = cursor.ComponentBase(1);
            }
            _current = new ChunkResult<T0, T1>(in _chunkRef, _base0, _base1, cursor.Slot, cursor.RangeEnd - cursor.Slot, _readState);
        }

        public void Dispose() => _state.Dispose();

        public ref readonly ChunkResult<T0, T1> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!_state.HasCurrent) throw new InvalidOperationException("The enumerator is not positioned on a chunk.");
                _state.Validate();
                SetCurrent();
                return ref _current;
            }
        }
    }

    public unsafe readonly ref struct ChunkResult<T0, T1> where T0 : struct where T1 : struct
    {
        private readonly ref readonly Chunk _chunk;
        private readonly nint _base0;
        private readonly nint _base1;
        private readonly int _start;
        private readonly int _count;
        private readonly QueryReadState _readState;

#if DEBUG
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ValidateBorrow() => _readState.ValidateTracked();
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ChunkResult(in Chunk chunk, nint base0, nint base1, int start, int count, QueryReadState readState)
        {
            _chunk = ref chunk;
            _base0 = base0;
            _base1 = base1;
            _start = start;
            _count = count;
            _readState = readState;
        }

        public int Length { [MethodImpl(MethodImplOptions.AggressiveInlining)] get { _readState.ValidateTracked(); return _count; } }
        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Length; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T0* GetPtr0() { ComponentTypeManager.CheckWritableAccess<T0>(_readState); if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column."); return (T0*)_base0 + _start; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T1* GetPtr1() { ComponentTypeManager.CheckWritableAccess<T1>(_readState); if (_base1 == 0) throw new NotSupportedException("Shared components have no per-entity column."); return (T1*)_base1 + _start; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T0> GetSpan0()
        {
            ComponentTypeManager.CheckWritableAccess<T0>(_readState);
            if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new Span<T0>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T0>()), _count);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T0> GetReadOnlySpan0()
        {
            _readState.ValidateTracked();
            if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new ReadOnlySpan<T0>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T0>()), _count);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T1> GetSpan1()
        {
            ComponentTypeManager.CheckWritableAccess<T1>(_readState);
            if (_base1 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new Span<T1>((T1*)_base1 + _start, _count);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T1> GetReadOnlySpan1()
        {
            _readState.ValidateTracked();
            if (_base1 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
            return new ReadOnlySpan<T1>((T1*)_base1 + _start, _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T> Span<T>() where T : struct
        {
            ComponentTypeManager.CheckWritableAccess<T>(_readState);
            if (typeof(T) == typeof(T0))
            {
                if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new Span<T>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T>()), _count);
            }
            if (typeof(T) == typeof(T1))
            {
                if (_base1 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new Span<T>((void*)((byte*)_base1 + _start * Unsafe.SizeOf<T>()), _count);
            }
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared) throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new Span<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> ReadOnlySpan<T>() where T : struct
        {
            _readState.ValidateTracked();
            if (typeof(T) == typeof(T0))
            {
                if (_base0 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new ReadOnlySpan<T>((void*)((byte*)_base0 + _start * Unsafe.SizeOf<T>()), _count);
            }
            if (typeof(T) == typeof(T1))
            {
                if (_base1 == 0) throw new NotSupportedException("Shared components have no per-entity column.");
                return new ReadOnlySpan<T>((void*)((byte*)_base1 + _start * Unsafe.SizeOf<T>()), _count);
            }
            int index = _chunk.Archetype.GetComponentTypeIndex<T>();
            if (_chunk.Archetype.Types[index].IsShared) throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new ReadOnlySpan<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public OptionalSpan<T> ReadOnlyOptional<T>() where T : struct
        {
            _readState.ValidateTracked();
            var componentType = ComponentTypeManager.GetComponentType(typeof(T));
            if (!_chunk.Archetype.TryGetComponentTypeIndex(componentType, out int index))
                return new OptionalSpan<T>(default, false);
            if (_chunk.Archetype.Types[index].IsShared)
                throw new NotSupportedException("Shared components have no per-entity column.");
            void* pointer = (void*)_chunk.GetComponentArrayPointer(index);
            return new OptionalSpan<T>(new ReadOnlySpan<T>((void*)((byte*)pointer + _start * Unsafe.SizeOf<T>()), _count), true);
        }

        /// <summary>
        /// 获取指定 enableable 组件的位图掩码。
        /// </summary>
        /// <typeparam name="T">必须实现 <see cref="IEnableableComponent"/> 的组件类型</typeparam>
        /// <returns>该组件在当前 Chunk 中的位图掩码</returns>
        /// <exception cref="InvalidOperationException">如果组件不可启用或不存在于当前 Archetype 中</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe BitMask GetEnabledMask<T>() where T : struct, IEnableableComponent
        {
            _readState.ValidateTracked();
            int idx = _chunk.Archetype.GetComponentTypeIndex<T>();
            ulong* ptr = _chunk.GetEnableBitMapPointer(idx);
            if (ptr == null)
                throw new InvalidOperationException($"Component {typeof(T).Name} is not enableable.");
            return new BitMask(ptr, Length, _start);
        }

        /// <summary>
        /// 获取指定实体上 enableable 组件的启用状态。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsComponentEnabled<T>(int entityIndex) where T : struct, IEnableableComponent
        {
            _readState.ValidateTracked();
            int idx = _chunk.Archetype.GetComponentTypeIndex<T>();
            return _chunk.GetComponentEnabled(idx, _start + entityIndex);
        }

        /// <summary>
        /// 设置指定实体上 enableable 组件的启用状态。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetComponentEnabled<T>(int entityIndex, bool enabled) where T : struct, IEnableableComponent
        {
            _readState.ValidateTracked();
            int idx = _chunk.Archetype.GetComponentTypeIndex<T>();
            _chunk.SetComponentEnabled(idx, _start + entityIndex, enabled);
        }
    }


}
