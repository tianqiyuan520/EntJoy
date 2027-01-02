using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        /// <summary>
        /// 设置组件值（泛型版本）。直写列的快速路径不经装箱、不拿 GCHandle；
        /// 关系列（走 Add 语义）或存在观察者时退回 <see cref="SetRaw"/>（装箱 + 钉住，慢路径）；
        /// 原型含可析构列或 shared 列时也要先收拾旧值与分组。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set<T>(Entity entity, T t) where T : struct
        {
            CheckDisposed();
            var metadata = ComponentTypeManager.GetComponentType<T>();
            if (metadata.IsShared)
                throw new NotSupportedException($"Shared component '{typeof(T).FullName}' must be updated through SetSharedComponent<T>.");
            using var mutation = BeginStructuralMutation();
            if (metadata.IsRelation || _observerCount != 0)
            {
                SetRaw(entity, typeof(T), t);
                return;
            }

            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
            using (EnterStructural())
            {
                ref var entityInfoRef = ref GetAliveInfoRef(entity);
                var arch = entityInfoRef.Archetype;
                if (arch.HasDisposableComponents || arch.HasSharedColumns)
                {
                    arch.SetStorageRaw(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, metadata, t);
                    return;
                }
                arch.SetUnchecked(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, t);
            }
        }

        /// <summary>
        /// 设置组件值（非泛型版本，核心实现）
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void SetRaw(Entity entity, Type componentType, object value)
        {
            CheckDisposed();
            var metadata = ComponentTypeManager.GetComponentType(componentType);
            if (metadata.IsShared)
                throw new NotSupportedException($"Shared component '{componentType.FullName}' must be updated through SetSharedComponent<T>.");
            using var mutation = BeginStructuralMutation();
            if (metadata.IsRelation)
            {
                ValidateEntity(entity);
                if (!GetEntityInfoRef(entity.Id).Archetype.Has(componentType))
                    throw new InvalidOperationException($"Entity {entity} has no '{componentType}' column.");
                AddComponentRaw(entity, componentType, value);
                return;
            }
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
            using (EnterStructural())
            {
                ref var entityInfoRef = ref GetAliveInfoRef(entity);
                var arch = entityInfoRef.Archetype;
                arch.SetRaw(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, componentType, value);
            }
        }

        /// <summary>读取组件值引用（OOD 稀疏访问面）：ref 在下次结构变更前有效，与 <see cref="EntityIndexInWorld"/> 同一纪律。
        /// 读路径 lock-free 依赖"结构性 API 先 CompleteActiveJobs 且 job 执行中抛异常"，多线程读取可定义
        /// 结构性变更期间的读一致性由外部结构锁保证。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T GetComponent<T>(Entity entity) where T : struct, IComponentData
        {
            CheckDisposed();

            {
                ref var entityInfoRef = ref GetAliveInfoRef(entity);
                var arch = entityInfoRef.Archetype;
                return ref arch.GetComponentUnchecked<T>(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk);
            }
        }

        /// <summary>
        /// 创建稀疏随机访问句柄（对齐 Unity ComponentLookup）。普通 struct，可作系统字段；
        /// main-thread only，持有本 EntityManager 强引用。
        /// </summary>
        public unsafe ComponentLookup<T> GetComponentLookup<T>() where T : struct
            => new ComponentLookup<T>(this);

        public ReadOnlyComponentLookup<T> GetReadOnlyComponentLookup<T>() where T : struct
            => new ReadOnlyComponentLookup<T>(this);

        /// <summary>读取当前组件值副本，不暴露关系列的写入引用。</summary>
        public T GetComponentReadOnly<T>(Entity entity) where T : struct
        {
            CheckDisposed();
            ValidateEntity(entity);
            ref var info = ref GetEntityInfoRef(entity.Id);
            return info.Archetype.ChunkListInternal[info.ChunkIndex]
                .GetComponentReadOnly<T>(info.SlotInChunk, info.Archetype.GetComponentTypeIndex<T>());
        }

        /// <summary>实体存活且拥有普通组件 T 时返回 true；已销毁、悬垂句柄或缺少组件返回 false。</summary>
        public bool Has<T>(Entity entity) where T : struct
        {
            CheckDisposed();
            if (!IsAlive(entity)) return false;
            return GetEntityInfoRef(entity.Id).Archetype.TryGetComponentTypeIndex(
                ComponentTypeManager.GetComponentType(typeof(T)), out _);
        }

        /// <summary>读取组件值快照；实体无效、已销毁或缺少 T 时返回 false 且 value 为 default。共享组件显式拒绝。</summary>
        public bool TryGet<T>(Entity entity, out T value) where T : struct
        {
            CheckDisposed();
            value = default;
            if (!IsAlive(entity)) return false;
            ref var info = ref GetEntityInfoRef(entity.Id);
            var archetype = info.Archetype;
            var type = ComponentTypeManager.GetComponentType(typeof(T));
            if (!archetype.TryGetComponentTypeIndex(type, out int column)) return false;
            if (archetype.Types[column].IsShared)
                throw new NotSupportedException($"Shared component '{typeof(T).FullName}' has no per-entity value; use GetSharedComponent<T>.");
            value = archetype.ChunkListInternal[info.ChunkIndex].GetComponentReadOnly<T>(info.SlotInChunk, column);
            return true;
        }

        /// <summary>只读随机访问别名；返回值副本，不暴露写入引用。</summary>
        public bool TryGetReadOnly<T>(Entity entity, out T value) where T : struct
            => TryGet(entity, out value);

        /// <summary>可选读取：存在返回 Some(值快照)，实体无效或缺少组件返回 None。</summary>
        public Optional<T> GetOptional<T>(Entity entity) where T : struct
            => TryGet<T>(entity, out var value) ? Optional<T>.Some(value) : Optional<T>.None;
    }

    public unsafe partial class EntityManager
    {
        /// <summary>设置 enableable 组件的启用状态；实体不含该组件或组件不可 enable 时抛出。</summary>
#pragma warning disable CS0618 // 保留旧接口兼容
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetComponentEnabled<T>(Entity entity, bool enabled) where T : struct, IEnableableComponent
        {
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            // 记账标记为 0 时没有要等的 Job；完成路径要取锁，先看标记能整句跳过。
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
            using (EnterStructural())
            {
                ref var info = ref GetAliveInfoRef(entity);
                int componentIndex = RequireComponentIndex<T>(info.Archetype, entity);
                info.Archetype.ChunkListInternal[info.ChunkIndex].SetComponentEnabled(componentIndex, info.SlotInChunk, enabled);
            }
        }

        /// <summary>
        /// 查询视图（ComponentLookup）的启用位写入：与结构变更共用操作门，等待相关 Job 后持结构锁写入。
        /// 不占用查询迭代租约，因此 QueryForEach 回调内仍可修改启用位。
        /// </summary>
        internal void SetComponentEnabledForLookup(Entity entity, ComponentType type, bool enabled)
        {
            CheckDisposed();
            EnsureStructuralOwnerThread();
            if (_threadSafe) Monitor.Enter(_structuralOperationLock);
            try
            {
                if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
                if (_threadSafe) Monitor.Enter(_structuralLock);
                try
                {
                    ref var info = ref GetAliveInfoRef(entity);
                    if (!info.Archetype.TryGetComponentTypeIndex(type, out int componentIndex))
                        throw new InvalidOperationException($"Entity {entity} does not have component {type.Type.Name}.");
                    info.Archetype.ChunkListInternal[info.ChunkIndex].SetComponentEnabled(componentIndex, info.SlotInChunk, enabled);
                }
                finally
                {
                    if (_threadSafe) Monitor.Exit(_structuralLock);
                }
            }
            finally
            {
                if (_threadSafe) Monitor.Exit(_structuralOperationLock);
            }
        }

        /// <summary>
        /// 可写 lookup 访问前等待该实体的活动作业完成。ref 返回后结构锁无法跨越调用方写入，
        /// 因此只串行化“等待+定位”；并发结构变更仍由调用方遵守主线程契约。
        /// </summary>
        internal void PrepareComponentLookupWrite(Entity entity)
        {
            CheckDisposed();
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
        }

        /// <summary>读取 enableable 组件的启用状态；实体不含该组件或组件不可 enable 时抛出。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsComponentEnabled<T>(Entity entity) where T : struct, IEnableableComponent
        {
            CheckDisposed();

            {
                ref var info = ref GetAliveInfoRef(entity);
                int componentIndex = RequireComponentIndex<T>(info.Archetype, entity);
                return info.Archetype.ChunkListInternal[info.ChunkIndex].GetComponentEnabled(componentIndex, info.SlotInChunk);
            }
        }

        /// <summary>取组件在该实体所属原型中的列下标；实体没有该组件时抛出。</summary>
        private static int RequireComponentIndex<T>(Archetype archetype, Entity entity) where T : struct
        {
            if (!archetype.TryGetComponentTypeIndex(ComponentTypeManager.GetComponentType<T>(), out int componentIndex))
                throw new InvalidOperationException($"Entity {entity} does not have component {typeof(T).Name}.");
            return componentIndex;
        }
    }
}
