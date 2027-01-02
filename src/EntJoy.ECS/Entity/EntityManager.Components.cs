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
    // Component
    public unsafe partial class EntityManager
    {
        /// <summary>
        /// 添加组件（泛型版本，调用 AddComponentRaw）
        /// </summary>
        public unsafe void AddComponent<T0>(Entity entity, T0 t0) where T0 : struct
        {
            var deferred = CurrentDeferredBuffer();
            if (deferred != null)
            {
                deferred.AddComponent(entity, t0);
                return;
            }
            // 走字节路径：泛型值直接取地址，不经 object 装箱，也不重复查类型字典。
            AddComponentRaw(entity, ComponentTypeManager.GetComponentType<T0>(), (byte*)&t0, Unsafe.SizeOf<T0>());
        }


        /// <summary>
        /// 移除组件（泛型版本，调用 RemoveComponentRaw）
        /// </summary>
        public void RemoveComponent<T0>(Entity entity) where T0 : struct
        {
            var deferred = CurrentDeferredBuffer();
            if (deferred != null)
            {
                deferred.RemoveComponent<T0>(entity);
                return;
            }
            RemoveComponentRaw(entity, ComponentTypeManager.GetComponentType<T0>());
        }

        // 非泛型方法（供 ECB Playback 使用）

        /// <summary>
        /// 添加组件并写入原始字节值（ECB 回放去反射路径：无 <c>Marshal.PtrToStructure</c>、无装箱）。
        /// 组件已存在时等价于原地写列（与 <see cref="WriteComponentRange"/> 同源）。
        /// </summary>
        public unsafe void AddComponentRaw(Entity entity, int componentTypeId, byte* value, int elemSize)
        {
            AddComponentRaw(entity, ComponentTypeManager.GetComponentType(componentTypeId), value, elemSize);
        }

        /// <summary>批量添加同一组件：一次结构作用域、一次元数据解析，逐实体搬移。<paramref name="applied"/> 逐实体推进，供调用方报告失败位置。</summary>
        internal unsafe void AddComponentRawBatch(Entity* entities, byte* values, int componentTypeId, int count, int compSize,
            ref int applied)
        {
            var metadata = ComponentTypeManager.GetComponentType(componentTypeId);
            if (count <= 0) return;
            if (metadata.IsRelation)
            {
                // 关系组件要走完整入口：关系写作业的完成与关系变更作用域都在那条路径上。
                for (int i = 0; i < count; i++)
                {
                    AddComponentRaw(entities[i], metadata, values + (nint)i * compSize, compSize);
                    applied++;
                }
                return;
            }
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            using (EnterStructural())
            {
                for (int i = 0; i < count; i++)
                {
                    Entity entity = entities[i];
                    Archetype? targetArch = ResolveAddTarget(entity, metadata);
                    if (!JobBookkeepingIdle()) CompleteEntityJobs(entity, targetArch);
                    AddComponentRawCore(entity, metadata, null, values + (nint)i * compSize, compSize, knownTarget: targetArch);
                    applied++;
                }
            }
        }

        /// <summary>批量移除同一组件：一次结构作用域，逐实体解析迁移目标后搬移。<paramref name="applied"/> 逐实体推进，供调用方报告失败位置。</summary>
        internal unsafe void RemoveComponentRawBatch(Entity* entities, int componentTypeId, int count, ref int applied)
        {
            var metadata = ComponentTypeManager.GetComponentType(componentTypeId);
            if (count <= 0) return;
            if (metadata.IsRelation)
            {
                // 关系组件要走完整入口：解除关系要连带更新反向索引与关系版本。
                for (int i = 0; i < count; i++)
                {
                    RemoveComponentRaw(entities[i], metadata);
                    applied++;
                }
                return;
            }
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            using (EnterStructural())
            {
                for (int i = 0; i < count; i++)
                {
                    Entity entity = entities[i];
                    Archetype? targetArch = null;
                    if (_entityLocations.Contains(entity.Id))
                    {
                        ref var info = ref GetEntityInfoRef(entity.Id);
                        if (info.Archetype != null && info.Archetype.HasComponent(metadata))
                            targetArch = info.Archetype.GetRemoveEdge(metadata);
                    }
                    if (!JobBookkeepingIdle()) CompleteEntityJobs(entity, targetArch);
                    RemoveComponentRawCore(entity, metadata, knownTarget: targetArch);
                    applied++;
                }
            }
        }

        /// <summary>按已解析的组件元数据添加：泛型入口不必再查类型字典。</summary>
        public unsafe void AddComponentRaw(Entity entity, ComponentType metadata, byte* value, int elemSize)
        {
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            bool relationship = metadata.IsRelation;
            if (relationship) CompleteRelationWriteJobs(entity, metadata.Type);
            using var relationChanges = relationship ? BeginRelationChanges() : default;
            Archetype? targetArch = ResolveAddTarget(entity, metadata);
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity, targetArch);
            using (EnterStructural())
            {
                AddComponentRawCore(entity, metadata, null, value, elemSize, knownTarget: targetArch);
            }
        }

        /// <summary>
        /// 添加组件（非泛型版本，核心实现）
        /// </summary>
        public unsafe void AddComponentRaw(Entity entity, Type componentType, object value)
        {
            var metadata = ComponentTypeManager.GetComponentType(componentType);
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            bool relationship = metadata.IsRelation;
            if (relationship) CompleteRelationWriteJobs(entity, metadata.Type);
            using var relationChanges = relationship ? BeginRelationChanges() : default;
            Archetype? targetArch = ResolveAddTarget(entity, metadata);
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity, targetArch);
            using (EnterStructural())
            {
                AddComponentRawCore(entity, metadata, value);
            }
        }

        // 组件不存在时才需要迁移目标原型；已存在则原地写值，只等实体所属原型。
        private Archetype? ResolveAddTarget(Entity entity, ComponentType metadata)
        {
            if (!_entityLocations.Contains(entity.Id)) return null;
            ref var info = ref GetEntityInfoRef(entity.Id);
            return info.Archetype != null && !info.Archetype.HasComponent(metadata)
                ? info.Archetype.GetAddEdge(metadata)
                : null;
        }

        /// <summary>
        /// 把原始字节写进某实体所在 chunk 的组件列（结构变更后的落值步骤，无反射/无装箱）。
        /// </summary>
        private static unsafe void WriteColumnBytes(Archetype arch, int chunkIndex, int slotInChunk, ComponentType componentType, byte* src, int elemSize)
        {
            ref readonly var chunk = ref CollectionsMarshal.AsSpan(arch.ChunkListInternal)[chunkIndex];
            int componentIndex = arch.GetComponentTypeIndex(componentType);
            byte* colBase = (byte*)chunk.GetComponentArrayPointer(componentIndex);
            BufferCopy.Copy(colBase + (long)slotInChunk * elemSize, src, elemSize);
            chunk.MarkEntityChanged(slotInChunk);
            chunk.MarkColumnChanged(componentIndex);
        }

        // 跨 Chunk/原型迁移时保留源槽的实体变更位、按类型映射的列变更位与块变更世代。
        private static unsafe void CopyEntityChangeState(Archetype sourceArch, int sourceChunkIndex, int sourceSlot,
            Archetype targetArch, int targetChunkIndex, int targetSlot)
        {
            var sourceChunk = sourceArch.ChunkListInternal[sourceChunkIndex];
            var targetChunk = targetArch.ChunkListInternal[targetChunkIndex];
            ulong sourceVersion = sourceChunk.ChangeVersion;
            if (sourceChunk.IsEntityChanged(sourceSlot))
                targetChunk.MarkEntityChanged(targetSlot);
            var sourceTypes = sourceArch.Types;
            for (int i = 0; i < sourceTypes.Length; i++)
            {
                if (!sourceChunk.HasColumnChanged(i)) continue;
                if (targetArch.TryGetComponentTypeIndex(sourceTypes[i], out int targetColumn))
                    targetChunk.MarkColumnChanged(targetColumn);
            }
            if (sourceVersion > targetChunk.ChangeVersion)
                targetChunk.BumpChangeVersionTo(sourceVersion);
        }

        /// <summary>解析并缓存增删组件后的目标 Archetype。</summary>
        private Archetype GetComponentDestination(Archetype source, ComponentType type, bool adding)
        {
            var target = adding ? source.GetAddEdge(type) : source.GetRemoveEdge(type);
            if (target != null) return target;
            Span<ComponentType> types = stackalloc ComponentType[source.ComponentCount + (adding ? 1 : -1)];
            int count = 0;
            foreach (var item in source.Types)
                if (adding || item.Id != type.Id) types[count++] = item;
            if (adding) types[count] = type;
            target = GetOrCreateArchetype(types);
            if (adding) source.SetAddEdge(type, target);
            else source.SetRemoveEdge(type, target);
            return target;
        }

        /// <summary>
        /// Adds all direct requirements missing from the entity. Called before any destination
        /// archetype is prepared, so relation and ordinary component adds share one requirement path.
        /// </summary>
        private unsafe bool AddMissingRequiredComponents(Entity entity, ComponentType metadata)
        {
            ComponentType[] required = RequiredComponentRegistry.GetDirectForAdd(metadata.Type);
            if (required.Length == 0) return false;
            bool added = false;
            for (int i = 0; i < required.Length; i++)
            {
                ref var current = ref GetAliveInfoRef(entity);
                if (current.Archetype.HasComponent(required[i])) continue;
                byte[] defaults = new byte[required[i].Size];
                fixed (byte* defaultPtr = defaults)
                    AddComponentRawCore(entity, required[i], null, defaultPtr, defaults.Length);
                added = true;
            }
            return added;
        }

        /// <summary>
        /// 添加组件核心（调用方必须已持有 _structuralLock）。
        /// <paramref name="rawValue"/> 非 null 时走原始字节写入（值以字节为准，忽略 <paramref name="value"/>）。
        /// </summary>
        private unsafe void AddComponentRawCore(Entity entity, ComponentType metadata, object value, byte* rawValue = null, int rawSize = 0,
            bool relationStorageOnly = false, PreparedChunk preparedChunk = default, Archetype knownTarget = null)
        {
            ComponentTypeManager.ValidateLifecycleHooks(metadata);
            if (metadata.IsShared)
                throw new NotSupportedException(
                    $"Shared component '{metadata.Type.FullName}' cannot be added through AddComponent; create the entity with its shared value or update it through SetSharedComponent<T>.");
            if (rawValue != null && rawSize != metadata.Size)
                throw new ArgumentException(
                    $"Raw component value size {rawSize} does not match component '{metadata.Type.FullName}' size {metadata.Size}.",
                    nameof(rawSize));
            if (!relationStorageOnly)
            {
                if (AddMissingRequiredComponents(entity, metadata))
                    knownTarget = null;
            }
            if (metadata.IsRelation && !relationStorageOnly)
            {
                if (rawValue != null) SetSingleRelationCore(entity, metadata, rawValue, rawSize);
                else
                {
                    if (value == null) throw new ArgumentNullException(nameof(value));
                    if (value.GetType() != metadata.Type) throw new ArgumentException("Relation value type does not match its column.", nameof(value));
                    var pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
                    try { SetSingleRelationCore(entity, metadata, (byte*)pinned.AddrOfPinnedObject(), metadata.Size); }
                    finally { pinned.Free(); }
                }
                return;
            }
            ref var entityInfoRef = ref GetAliveInfoRef(entity);
            var oldArch = entityInfoRef.Archetype;
            if (oldArch.HasComponent(metadata))
            {
                if (rawValue != null)
                {
                    ref readonly var oldChunk = ref CollectionsMarshal.AsSpan(oldArch.ChunkListInternal)[entityInfoRef.ChunkIndex];
                    int oldColumn = oldArch.GetComponentTypeIndex(metadata);
                    byte* destination = (byte*)oldChunk.GetComponentArrayPointer(oldColumn) + (long)entityInfoRef.SlotInChunk * metadata.Size;
                    ComponentTypeManager.DestroyComponentValue(metadata, destination);
                    WriteColumnBytes(oldArch, entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, metadata, rawValue, rawSize);
                }
                else
                    oldArch.SetStorageRaw(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, metadata, value);
                return;
            }

            // 命中缓存的原型边，跳过重新匹配
            var compType = metadata;
            var targetArch = knownTarget ?? GetComponentDestination(oldArch, compType, adding: true);
            AddToPreparedChunk(targetArch, entity, preparedChunk, out var chunkIndex, out var slotInChunk);

            // 复制组件数据
            oldArch.CopyComponentsTo(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, targetArch, chunkIndex, slotInChunk);
            CopyEntityChangeState(oldArch, entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk,
                targetArch, chunkIndex, slotInChunk);

            // 从旧原型移除（含 swap-pop 搬移实体与空 chunk 压缩的位置修正）
            RemoveAndFixup(oldArch, entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk,
                continueOnDisposeError: true, skipDisposal: metadata.IsRelation);

            UpdateEntityLocation(entity.Id, targetArch, chunkIndex, slotInChunk);
            RecordComponentAdded(entity, compType);
            if (rawValue != null)
                WriteColumnBytes(targetArch, chunkIndex, slotInChunk, metadata, rawValue, rawSize);
            else
                targetArch.SetStorageRaw(chunkIndex, slotInChunk, metadata, value);
            InvalidateStructuralQueries();

            // Observer：Added（迁移完成后派发，回调内实体可查、新组件已存在；count=1）
            if (!metadata.IsRelation && _observerCount > 0 && _observers != null &&
                _observers.TryGetValue(compType.Id, out var reg) &&
                (reg.Added.Count > 0 || reg.ManagedAdded.Count > 0))
            {
                int compIdx = targetArch.GetComponentTypeIndex(compType);
                if (compType.IsManagedShared)
                {
                    if (reg.ManagedAdded.Count != 0)
                        DispatchManagedSharedEntities(reg.ManagedAdded, &entity, 1, compIdx);
                }
                else if (reg.Added.Count != 0)
                {
                    void* valPtr = (void*)(targetArch.ChunkListInternal[chunkIndex].GetComponentArrayPointer(compIdx) + slotInChunk * compType.Size);
                    DispatchAdded(reg.Added, &entity, valPtr, 1);
                }
            }
        }

        /// <summary>
        /// 移除组件（非泛型版本，核心实现）
        /// </summary>
        public void RemoveComponentRaw(Entity entity, Type componentType)
        {
            RemoveComponentRaw(entity, ComponentTypeManager.GetComponentType(componentType));
        }

        /// <summary>按已解析的组件元数据移除：泛型入口不必再查类型字典。</summary>
        public void RemoveComponentRaw(Entity entity, ComponentType metadata)
        {
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            bool relationship = metadata.IsRelation;
            if (relationship && !JobBookkeepingIdle()) CompleteActiveJobs();
            using var relationChanges = relationship ? BeginRelationChanges() : default;
            // 组件存在时才解析迁移目标 Archetype（不存在时核心直接 return，只等实体所属 Archetype）。
            Archetype? targetArch = null;
            if (_entityLocations.Contains(entity.Id))
            {
                ref var info = ref GetEntityInfoRef(entity.Id);
                if (info.Archetype != null && info.Archetype.HasComponent(metadata))
                    targetArch = info.Archetype.GetRemoveEdge(metadata);
            }
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity, targetArch);
            using (EnterStructural())
            {
                RemoveComponentRawCore(entity, metadata, knownTarget: targetArch);
            }
        }

        /// <summary>
        /// 移除组件核心（调用方必须已持有 _structuralLock）。
        /// </summary>
        private unsafe void RemoveComponentRawCore(Entity entity, ComponentType metadata, bool relationStorageOnly = false, PreparedChunk preparedChunk = default, Archetype knownTarget = null)
        {
            if (metadata.IsRelation && !relationStorageOnly)
            {
                RemoveRelationStorage(entity, metadata);
                return;
            }

            ref var entityInfoRef = ref GetAliveInfoRef(entity);
            var oldArch = entityInfoRef.Archetype;
            if (!oldArch.HasComponent(metadata)) return;

            // 快照必须在迁移前取：迁移后旧值就从原位置搬走了。
            byte* oldValueSnapshot = SnapshotRemovedValue(metadata, oldArch, entityInfoRef);
            object managedOldValue = null;
            bool dispatchManagedRemoved = false;
            if (metadata.IsManagedShared && _observerCount > 0 && _observers != null
                && _observers.TryGetValue(metadata.Id, out var managedRegistry)
                && managedRegistry.ManagedRemoved.Count != 0)
            {
                int managedColumn = oldArch.GetComponentTypeIndex(metadata);
                managedOldValue = ReadManagedSharedValue(oldArch.ChunkListInternal[entityInfoRef.ChunkIndex], managedColumn);
                dispatchManagedRemoved = true;
            }
            try
            {
                var targetArch = knownTarget ?? GetComponentDestination(oldArch, metadata, adding: false);
                AddToPreparedChunk(targetArch, entity, preparedChunk, out var chunkIndex, out var slotInChunk);
                oldArch.CopyComponentsTo(entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk, targetArch, chunkIndex, slotInChunk);
                CopyEntityChangeState(oldArch, entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk,
                    targetArch, chunkIndex, slotInChunk);
                RemoveAndFixup(oldArch, entityInfoRef.ChunkIndex, entityInfoRef.SlotInChunk,
                    continueOnDisposeError: true, skipDisposal: metadata.IsRelation);
                UpdateEntityLocation(entity.Id, targetArch, chunkIndex, slotInChunk);
                ref var targetChunk = ref CollectionsMarshal.AsSpan(targetArch.ChunkListInternal)[chunkIndex];
                targetChunk.MarkEntityChanged(slotInChunk);
                InvalidateStructuralQueries();
                RecordComponentRemoved(entity, metadata);
                if (oldValueSnapshot != null && _observers!.TryGetValue(metadata.Id, out var registry) && registry.Removed.Count > 0)
                    DispatchRemoved(registry.Removed, &entity, oldValueSnapshot, 1);
                if (dispatchManagedRemoved && _observers!.TryGetValue(metadata.Id, out var managed))
                    DispatchManagedRemoved(managed.ManagedRemoved, &entity, new[] { managedOldValue }, 1);
            }
            finally
            {
                NativeMemory.AlignedFree(oldValueSnapshot);
            }
        }

        // 关系列的移除走各自的关系 API：多值关系先清列表/列，单值关系交给 RemoveRelationCore。
        private void RemoveRelationStorage(Entity entity, ComponentType metadata)
        {
            if (!metadata.IsMultiRelation)
            {
                RemoveRelationCore(entity, metadata);
                return;
            }
            if (!IsAlive(entity)) return;
            var source = GetEntityInfoRef(entity.Id).Archetype;
            bool hasColumn = source.HasComponent(metadata);
            PreparedChunk destination = hasColumn ? PrepareRelationSlot(GetComponentDestination(source, metadata, false), entity) : PreparedChunk.None;
            if (hasColumn) source.PrepareEntityRemoval();
            ClearMultiRelationshipsRaw(entity, metadata);
            if (hasColumn) RemoveComponentRawCore(entity, metadata, relationStorageOnly: true, preparedChunk: destination);
        }

        // 迁移前拷贝一份旧值给 Removed 观察者；IDisposable 组件改为交付清零值，避免暴露悬垂句柄。
        private unsafe byte* SnapshotRemovedValue(ComponentType metadata, Archetype oldArch, in EntityIndexInWorld info)
        {
            if (metadata.IsRelation || _observerCount == 0 || _observers == null) return null;
            if (metadata.IsManagedShared) return null;
            if (!_observers.TryGetValue(metadata.Id, out var registry) || registry.Removed.Count == 0) return null;
            int alignment = Math.Max(IntPtr.Size, ManagedValueLayout.AlignmentOf(metadata.Type));
            var snapshot = (byte*)NativeMemory.AlignedAlloc(
                (nuint)ManagedValueLayout.Align(Math.Max(1, metadata.Size), alignment), (nuint)alignment);
            if (metadata.IsDisposable)
            {
                Unsafe.InitBlock(snapshot, 0, (uint)metadata.Size);
                return snapshot;
            }
            int compIdx = oldArch.GetComponentTypeIndex(metadata);
            var chunk = oldArch.ChunkListInternal[info.ChunkIndex];
            void* srcPtr = metadata.IsShared
                ? (void*)chunk.GetSharedValuePointer(compIdx)
                : (void*)(chunk.GetComponentArrayPointer(compIdx) + info.SlotInChunk * metadata.Size);
            Unsafe.CopyBlock(snapshot, srcPtr, (uint)metadata.Size);
            return snapshot;
        }

    }
}
