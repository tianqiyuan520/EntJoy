using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>单组件查询选择器：<c>world.Query&lt;T0&gt;()</c> 的返回值，可直接 foreach，也可链式追加一个过滤条件。</summary>
    public readonly struct QuerySelection<T0>
        where T0 : struct
    {
        private readonly EntityManager _entityManager;
        private readonly QueryBuilder _builder;

        internal QuerySelection(EntityManager entityManager)
            : this(entityManager, new QueryBuilder().WithAll<T0>())
        {
        }

        internal QuerySelection(EntityManager entityManager, QueryBuilder builder)
        {
            _entityManager = entityManager;
            _builder = builder;
        }

        /// <summary>直接枚举（无附加过滤）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ChunkEnumerator<T0> GetEnumerator()
            => new ChunkEnumerator<T0>(_entityManager, _builder);

        /// <summary>按匹配区间执行结构体回调，不构造逐实体查询结果。</summary>
        public void ForEach<TBody>(ref TBody body) where TBody : struct, IEntityQueryForEach<T0>
            => new QueryEnumerable<T0>(_entityManager, _builder).ForEach(ref body);

        /// <summary>按 Chunk 遍历：每步只推进 Chunk，循环体由调用方写，不构造逐实体结果对象。</summary>
        public QueryChunks Chunks()
            => new QueryChunks(_entityManager, _builder);

        /// <summary>只遍历同时启用了 T1 的实体（SIMD 位图遍历）。</summary>
        public QuerySelection<T0> WithEnabled<T1>()
            where T1 : struct, IEnableableComponent
            => new QuerySelection<T0>(_entityManager, _builder.WithEnabled<T1>());

        /// <summary>只遍历持有 T1 关系且 target 为指定值的实体；关系仅用于过滤，不占组件位。</summary>
        public QuerySelection<T0> WithRelationship<T1>(Entity target)
            where T1 : struct, IRelationComponent
            => new QuerySelection<T0>(_entityManager, _builder.WithRelationship<T1>(target));

        /// <summary>只遍历持有指定 shared 值的 chunk；三条件路径（查询/Job/枚举）共用同一过滤。</summary>
        public QuerySelection<T0> WithShared<T1>(T1 filterValue)
            where T1 : struct, ISharedComponentData
            => new QuerySelection<T0>(_entityManager, _builder.WithShared(filterValue));

        /// <summary>只遍历 T1 在本帧被改过的 chunk。</summary>
        public QuerySelection<T0> WithChanged<T1>()
            where T1 : struct
            => new QuerySelection<T0>(_entityManager, _builder.WithChanged<T1>());
    }
}
