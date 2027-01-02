using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using EntJoy.Collections;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager : IDisposable
    {
        // Prefab 实例化

        /// <summary>从 Prefab 模板复制创建 count 个实例（对齐 Unity Instantiate）：组件值独立复制，实例不带 Prefab 标记；
        /// 持有资源的组件靠复制/析构 hook 转移，整批准备完成后才发布实体与关系。</summary>
        public Entity[] SpawnFrom(Entity prefabEntity, int count)
        {
            CheckDisposed();
            if (count <= 0) return Array.Empty<Entity>();
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using var changes = BeginRelationChanges();
            using (EnterStructural()) return CloneEntitiesCore(new[] { prefabEntity }, count, requirePrefab: true);
        }

        public Entity NewEntity(params Type[] componentTypes)
        {
            // 延迟作用域内创建需要实体句柄重映射（Flecs 的 deferred entity ID），暂不支持。
            if (CurrentDeferredBuffer() != null)
                throw new InvalidOperationException(
                    "延迟作用域内不能创建实体：请在作用域外创建，或用 DeferredCommandBuffer.CreateEntity 记录，回放后从 CreatedEntities 取实际句柄。");
            // 小集合走栈缓冲：这条重载是逐实体创建的热路径，托管数组会变成每实体一次分配。
            Span<ComponentType> componentSpan = componentTypes.Length <= 16
                ? stackalloc ComponentType[componentTypes.Length]
                : new ComponentType[componentTypes.Length];
            for (int i = 0; i < componentTypes.Length; i++)  // 遍历输入的组件类型
            {
                componentSpan[i] = ComponentTypeManager.GetComponentType(componentTypes[i]);  // 获取组件类型
            }
            return NewEntity(componentSpan);  // 调用核心实现
        }

        /// <summary>
        /// 创建新实体（基于ComponentType数组）
        /// </summary>
        public Entity NewEntity(params ComponentType[] types)  // 基于ComponentType创建实体
        {
            return NewEntity(types.AsSpan());  // 调用核心实现
        }

        /// <summary>创建新实体（核心实现）。</summary>
        public unsafe Entity NewEntity(Span<ComponentType> types)
        {
            CheckDisposed();
            if (RequiredComponentRegistry.TryExpand(types, out ComponentType[] expanded))
                types = expanded;
            for (int i = 0; i < types.Length; i++) ComponentTypeManager.ValidateLifecycleHooks(types[i]);
            using var mutation = BeginStructuralMutation();
            // 目标原型要在锁内取，所以有在飞 Job 时先等完。
            if (!JobBookkeepingIdle()) CompleteActiveJobs();
            using (EnterStructural())
            {
                var newEntity = AllocateEntityId();
                var targetArch = GetOrCreateArchetype(types);
                int sharedChunk = -1;
                AddNewEntityWithDefaultShared(targetArch, newEntity, ref sharedChunk, out var chunkIndex, out var slotInChunk);
                InvalidateStructuralQueries();
                UpdateEntityLocation(newEntity.Id, targetArch, chunkIndex, slotInChunk, newEntity.Version);
                RecordEntityCreated(newEntity, targetArch);

                DispatchAddedForNewEntity(newEntity, targetArch, types);

                return newEntity;
            }
        }

        /// <summary>
        /// 批量创建的零分配版本：与 <see cref="CreateEntities(int, ComponentType[])"/> 同一路径，
        /// 但把新实体写进调用方提供的非托管缓冲而非托管 <c>Entity[]</c>。
        /// 用途：每步生成大批单位（本项目 65,536/步）时避免 512KB/步 的托管分配，并给 ECB 批量回放用。
        /// </summary>
        /// <returns>实际创建数（= min(count, outputCapacity)）。</returns>
        public unsafe int CreateEntities(int count, ComponentType[] types, Entity* output, int outputCapacity)
        {
            CheckDisposed();
            if (count <= 0 || output == null || outputCapacity <= 0 || types == null) return 0;
            if (RequiredComponentRegistry.TryExpand(types, out ComponentType[] expanded))
                types = expanded;
            for (int i = 0; i < types.Length; i++) ComponentTypeManager.ValidateLifecycleHooks(types[i]);
            using var mutation = BeginStructuralMutation();
            if (count > outputCapacity) count = outputCapacity;
            CompleteActiveJobs();
            using (EnterStructural())
            {
                var targetArch = GetOrCreateArchetype(types);
                int created = 0;
                int sharedChunk = -1;
                for (int i = 0; i < count; i++)
                {
                    var newEntity = AllocateEntityId();
                    AddNewEntityWithDefaultShared(targetArch, newEntity, ref sharedChunk, out var chunkIndex, out var slotInChunk);
                    UpdateEntityLocation(newEntity.Id, targetArch, chunkIndex, slotInChunk, newEntity.Version);
                    RecordEntityCreated(newEntity, targetArch);
                    output[created++] = newEntity;
                }
                InvalidateStructuralQueries();
                if (_observerCount > 0 && _observers != null)
                    DispatchCreateEntitiesAdded(targetArch, types, output, created);
                return created;
            }
        }

        /// <summary>
        /// 单实体组件写入：关系写入走本方法的关系分支，其余类型转调 <see cref="Set{T}"/>，
        /// 与 <see cref="WriteComponentRange"/> 一样只保留一条实际写入路径。
        /// </summary>
        public unsafe void SetComponent<T>(Entity entity, T value) where T : struct
        {
            // 非关系类型收敛到 Set<T>：它自带 CheckDisposed、类型化直写与变更位处理，这里不再重复校验。
            if (!ComponentTypeManager.IsRelationType<T>())
            {
                Set(entity, value);
                return;
            }
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            var componentType = ComponentTypeManager.GetComponentType<T>();
            if (!componentType.IsMultiRelation && RequiredComponentRegistry.GetDirectForAdd(componentType.Type).Length > 0)
                CompleteActiveJobs();
            else
                CompleteRelationWriteJobs(entity, componentType);
            using var changes = BeginRelationChanges();
            using (EnterStructural())
            {
                ValidateEntity(entity);
                if (!GetEntityInfoRef(entity.Id).Archetype.Has(componentType.Type))
                    throw new InvalidOperationException($"Entity {entity} has no '{componentType.Type}' column.");
                if (!componentType.IsMultiRelation)
                    AddMissingRequiredComponents(entity, componentType);
                SetSingleRelationCore(entity, componentType, (byte*)Unsafe.AsPointer(ref value), sizeof(T));
            }
        }

        /// <summary>
        /// 经定位表解析"某实体某组件列的可写指针"（单实体路径）。
        /// 返回 false 的四种情形：Id 越界 / 未分配或已销毁 / 版本不匹配（悬垂）/ Archetype 无该组件列。
        /// </summary>
        internal unsafe bool TryGetComponentPointer(Entity entity, int componentTypeId, int elemSize, out void* ptr)
        {
            ptr = null;
            if (!_entityLocations.Contains(entity.Id)) return false;
            var loc = _entityLocations.GetLocation(entity.Id);
            if (loc.ChunkMemory == null || loc.SlotInChunk < 0) return false;
            if (loc.Version != entity.Version) return false;
            var arch = GetEntityInfoRef(entity.Id).Archetype;
            if (arch == null) return false;
            var ct = new ComponentType(componentTypeId);
            if (!arch.HasComponent(ct)) return false;
            int compIdx = arch.GetComponentTypeIndex(ct);
            ptr = (byte*)loc.ChunkMemory + loc.ChunkOffsets[compIdx] + loc.SlotInChunk * elemSize;
            return true;
        }

        /// <summary>单条写入后置位：实体位与列位。</summary>
        internal void MarkComponentWritten(Entity entity, int componentTypeId)
        {
            ref var info = ref GetEntityInfoRef(entity.Id);
            var archetype = info.Archetype;
            if (archetype == null) return;
            if (!archetype.TryGetComponentTypeIndex(new ComponentType(componentTypeId), out int column)) return;
            archetype.NotifyComponentChanged(info.ChunkIndex, info.SlotInChunk, column);
        }

        /// <summary>
        /// 把一段连续取值批量写进指定实体的某组件列（ECB 回放走这条零反射路径）；逐实体经 blittable 定位表解析列基址
        /// （见 <see cref="EntityLocateB"/>），不做反射/装箱。
        /// </summary>
        /// <param name="componentTypeId">目标组件类型 Id。</param>
        /// <param name="elemSize">组件元素字节数（= sizeof(T)）。</param>
        /// <param name="srcEntities">实体列表（长度 ≥ count）。</param>
        /// <param name="srcValues">取值缓冲（长度 ≥ count × elemSize，与 srcEntities 一一对应）。</param>
        /// <param name="count">元素数。</param>
        /// <returns>实际写入数（实体无效/无该组件列的项被跳过）。</returns>
        internal unsafe int WriteComponentRange(int componentTypeId, int elemSize, Entity* srcEntities, byte* srcValues, int count)
        {
            if (count <= 0 || elemSize <= 0 || srcEntities == null || srcValues == null) return 0;
            using var mutation = BeginStructuralMutation();
            var metadata = ComponentTypeManager.GetComponentType(componentTypeId);
            if (metadata.IsRelation) return WriteRelationRange(metadata, elemSize, srcEntities, srcValues, count);

            using var structural = EnterStructural();
            int written = 0;
            int cachedArchetypeId = -1;
            int compIdx = -1;
            for (int i = 0; i < count; i++)
            {
                int id = srcEntities[i].Id;
                if (!_entityLocations.Contains(id)) continue;
                var loc = _entityLocations.GetLocation(id);
                if (loc.ChunkMemory == null || loc.SlotInChunk < 0) continue;
                if (loc.Version != srcEntities[i].Version) continue;
                var arch = GetEntityInfoRef(id).Archetype;
                if (arch == null) continue;
                // 同一批通常同原型：只在切换时重解析列下标（这是字典查询）。
                if (arch.ArchetypeId != cachedArchetypeId)
                {
                    cachedArchetypeId = arch.ArchetypeId;
                    var ct = new ComponentType(componentTypeId);
                    compIdx = arch.HasComponent(ct) ? arch.GetComponentTypeIndex(ct) : -1;
                }
                if (compIdx < 0) continue;
                byte* dst = (byte*)loc.ChunkMemory + loc.ChunkOffsets[compIdx] + loc.SlotInChunk * elemSize;
                ComponentTypeManager.DestroyComponentValue(metadata, dst);
                Buffer.MemoryCopy(srcValues + (long)i * elemSize, dst, elemSize, elemSize);
                ref var info = ref GetEntityInfoRef(id);
                arch.NotifyComponentChanged(info.ChunkIndex, info.SlotInChunk, compIdx);
                written++;
            }
            return written;
        }

        // 关系列必须走关系 API：逐条按单值关系语义设置，槽位可能因此发生结构变更。
        private unsafe int WriteRelationRange(ComponentType metadata, int elemSize, Entity* srcEntities, byte* srcValues, int count)
        {
            if (metadata.Size != elemSize) throw new ArgumentException("Relationship value size does not match its column.");
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using var changes = BeginRelationChanges();
            using (EnterStructural())
            {
                int updated = 0;
                for (int i = 0; i < count; i++)
                {
                    // 已销毁的实体按"命令作废"跳过；缺列是调用方错误，必须显式抛出——
                    // 静默丢弃会让延迟写入与 SetComponent<T> 的语义分叉。
                    if (!IsAlive(srcEntities[i])) continue;
                    if (!GetEntityInfoRef(srcEntities[i].Id).Archetype.Has(metadata.Type))
                        throw new InvalidOperationException(
                            $"Entity {srcEntities[i].Id} has no {metadata.Type} column; add the component before writing it.");
                    if (!metadata.IsMultiRelation)
                        AddMissingRequiredComponents(srcEntities[i], metadata);
                    SetSingleRelationCore(srcEntities[i], metadata, srcValues + (long)i * elemSize, elemSize);
                    updated++;
                }
                return updated;
            }
        }

        /// <summary>
        /// 批量创建实体：一次原型查找、一次批量添加、一次 CompleteActiveJobs。
        /// 相比逐个 NewEntity，省去了每次调用的锁与作业同步开销。
        /// </summary>
        public unsafe Entity[] CreateEntities(int count, params ComponentType[] types)
        {
            CheckDisposed();
            if (count <= 0) return Array.Empty<Entity>();
            types ??= Array.Empty<ComponentType>();
            if (RequiredComponentRegistry.TryExpand(types, out ComponentType[] expanded))
                types = expanded;
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using (EnterStructural())
            {
                var targetArch = GetOrCreateArchetype(types);
                var result = new Entity[count];
                int sharedChunk = -1;

                for (int i = 0; i < count; i++)
                {
                    var newEntity = AllocateEntityId();
                    AddNewEntityWithDefaultShared(targetArch, newEntity, ref sharedChunk, out var chunkIndex, out var slotInChunk);
                    UpdateEntityLocation(newEntity.Id, targetArch, chunkIndex, slotInChunk, newEntity.Version);
                    RecordEntityCreated(newEntity, targetArch);
                    result[i] = newEntity;
                }

                InvalidateStructuralQueries();

                // Observer：Added（批量合并——循环内收集，锁外一次派发）
                if (_observerCount > 0 && _observers != null)
                {
                    fixed (Entity* resultPtr = result)
                        DispatchCreateEntitiesAdded(targetArch, types, resultPtr, count);
                }
                return result;
            }
        }

        /// <summary>
        /// CreateEntities 批量 Added 派发：按组件类型分桶，每类型一次回调（ReadOnlySpan）。
        /// 调用方保证在主线程、锁外（回调内结构变更需走 ECB）。
        /// </summary>
        private unsafe void DispatchCreateEntitiesAdded(Archetype targetArch, ComponentType[] types, Entity* result, int count)
        {
            foreach (var t in types)
            {
                if (t.IsRelation) continue;
                if (!_observers!.TryGetValue(t.Id, out var reg) || (reg.Added.Count == 0 && reg.ManagedAdded.Count == 0)) continue;

                int compIdx = targetArch.GetComponentTypeIndex(t);
                if (t.IsManagedShared)
                {
                    if (reg.ManagedAdded.Count != 0)
                        DispatchManagedSharedEntities(reg.ManagedAdded, result, count, compIdx);
                    continue;
                }
                int compSize = targetArch.Types[compIdx].Size;
                int totalBytes = count * compSize;
                // 值不连续（实体跨块），先拷进连续缓冲再派发。
                if (totalBytes <= StackBufferLimit)
                {
                    byte* stackValues = stackalloc byte[totalBytes == 0 ? 1 : totalBytes];
                    GatherCreatedValues(result, count, compIdx, compSize, stackValues);
                    DispatchAdded(reg.Added, result, stackValues, count);
                    continue;
                }
                DispatchLargeAdded(reg.Added, result, count, compIdx, compSize, totalBytes);
            }
        }

        // 超过栈缓冲上限改用 ArrayPool；pin 必须覆盖拷贝与派发全过程。
        private unsafe void DispatchLargeAdded(List<IComponentObserver> observers, Entity* result, int count,
            int compIdx, int compSize, int totalBytes)
        {
            var pooled = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                fixed (byte* valuesPtr = pooled)
                {
                    GatherCreatedValues(result, count, compIdx, compSize, valuesPtr);
                    DispatchAdded(observers, result, valuesPtr, count);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pooled);
            }
        }

        // 拷贝上限：超过这个字节数改用池化数组，避免大组件数组撑爆栈。
        private const int StackBufferLimit = 4096;

        private unsafe void GatherCreatedValues(Entity* result, int count, int compIdx, int compSize, byte* destination)
        {
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                var loc = GetEntityInfoRef(result[i].Id);
                var arch = loc.Archetype!;
                var chunk = arch.ChunkListInternal[loc.ChunkIndex];
                void* srcPtr = arch.Types[compIdx].IsShared
                    ? (void*)chunk.GetSharedValuePointer(compIdx)
                    : (void*)(chunk.GetComponentArrayPointer(compIdx) + loc.SlotInChunk * compSize);
                Unsafe.CopyBlock(destination + write, srcPtr, (uint)compSize);
                write += compSize;
            }
        }

        private unsafe void DispatchAddedForNewEntity(Entity entity, Archetype archetype, ReadOnlySpan<ComponentType> types)
        {
            if (_observerCount == 0 || _observers == null) return;
            ref var info = ref GetEntityInfoRef(entity.Id);
            var chunk = archetype.ChunkListInternal[info.ChunkIndex];
            foreach (var type in types)
            {
                if (type.IsRelation) continue;
                if (!_observers.TryGetValue(type.Id, out var reg) || (reg.Added.Count == 0 && reg.ManagedAdded.Count == 0)) continue;
                int compIdx = archetype.GetComponentTypeIndex(type);
                if (type.IsManagedShared)
                {
                    if (reg.ManagedAdded.Count != 0)
                        DispatchManagedSharedEntities(reg.ManagedAdded, &entity, 1, compIdx);
                    continue;
                }
                int compSize = archetype.Types[compIdx].Size;
                void* valuePtr = type.IsShared
                    ? (void*)chunk.GetSharedValuePointer(compIdx)
                    : (void*)(chunk.GetComponentArrayPointer(compIdx) + info.SlotInChunk * compSize);
                DispatchAdded(reg.Added, &entity, valuePtr, 1);
            }
        }

    }
}
