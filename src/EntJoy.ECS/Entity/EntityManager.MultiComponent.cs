using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    internal interface IMultiComponentWriter<TValues> where TValues : struct
    {
        void Write(Archetype archetype, int chunkIndex, int slotInChunk, in TValues values,
            ReadOnlySpan<ComponentType> types, bool storageHooks);
        void SetSlow(EntityManager manager, Entity entity, in TValues values);
    }

    internal interface IMultiComponentEntityReader<TValues> where TValues : struct
    {
        TValues Read(Chunk chunk, ReadOnlySpan<int> columns, int slot);
    }

    public unsafe partial class EntityManager
    {
        // 2..16 元公开重载由 EntJoy.ECS.SourceGenerator 的 InternalMultiComponentTupleSourceGenerator 生成。

        private static void ResolveReadColumns(Archetype archetype, ReadOnlySpan<ComponentType> types,
            Entity entity, Span<int> columns)
        {
            for (int i = 0; i < types.Length; i++)
            {
                var type = types[i];
                if (!archetype.TryGetComponentTypeIndex(type, out columns[i]))
                    throw new InvalidOperationException($"Entity {entity} does not have component {type.Type.Name}.");
                if (type.IsShared)
                    throw new NotSupportedException($"Shared component '{type.Type.FullName}' has no per-entity value; use GetSharedComponent<{type.Type.Name}>.");
            }
        }

        private TValues GetMultiComponentTuple<TValues, TReader>(Entity entity, ReadOnlySpan<ComponentType> types)
            where TValues : struct
            where TReader : struct, IMultiComponentEntityReader<TValues>
        {
            CheckDisposed();
            ValidateEntity(entity);
            ref var info = ref GetEntityInfoRef(entity.Id);
            Span<int> columns = stackalloc int[types.Length];
            ResolveReadColumns(info.Archetype, types, entity, columns);
            var reader = default(TReader);
            return reader.Read(info.Archetype.ChunkListInternal[info.ChunkIndex], columns, info.SlotInChunk);
        }

        private bool TryGetMultiComponentTuple<TValues, TReader>(Entity entity, ReadOnlySpan<ComponentType> types,
            out TValues value)
            where TValues : struct
            where TReader : struct, IMultiComponentEntityReader<TValues>
        {
            CheckDisposed();
            value = default;
            if (!IsAlive(entity)) return false;
            ref var info = ref GetEntityInfoRef(entity.Id);
            var archetype = info.Archetype;
            Span<int> columns = stackalloc int[types.Length];
            for (int i = 0; i < types.Length; i++)
            {
                var type = types[i];
                if (!archetype.TryGetComponentTypeIndex(type, out columns[i])) return false;
                if (type.IsShared)
                    throw new NotSupportedException($"Shared component '{type.Type.FullName}' has no per-entity value; use GetSharedComponent<{type.Type.Name}>.");
            }
            var reader = default(TReader);
            value = reader.Read(archetype.ChunkListInternal[info.ChunkIndex], columns, info.SlotInChunk);
            return true;
        }

        private static void RequireValueSetMetadata(ComponentType type)
        {
            if (type.IsShared)
                throw new NotSupportedException($"Shared component '{type.Type.FullName}' must be updated through SetSharedComponent<T>.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteComponent<T>(Archetype archetype, int chunkIndex, int slotInChunk,
            ComponentType type, T value, bool storageHooks) where T : struct
        {
            if (storageHooks)
                archetype.SetStorageRaw(chunkIndex, slotInChunk, type, value);
            else
                archetype.SetUnchecked(chunkIndex, slotInChunk, value);
        }

        private static void ValidateValueSetTypes(ReadOnlySpan<ComponentType> types)
        {
            for (int i = 0; i < types.Length; i++)
                for (int j = i + 1; j < types.Length; j++)
                    if (types[i].Id == types[j].Id)
                        throw new ArgumentException("Multi-component Set requires distinct component types.");
            for (int i = 0; i < types.Length; i++)
                RequireValueSetMetadata(types[i]);
        }

        private void SetMultiComponentValues<TValues, TWriter>(Entity entity, in TValues values,
            TWriter writer, ReadOnlySpan<ComponentType> types)
            where TValues : struct
            where TWriter : struct, IMultiComponentWriter<TValues>
        {
            CheckDisposed();
            ValidateValueSetTypes(types);
            ValidateEntity(entity);
            ref var info = ref GetEntityInfoRef(entity.Id);
            var archetype = info.Archetype;
            for (int i = 0; i < types.Length; i++)
                if (!archetype.Has(types[i]))
                    throw new InvalidOperationException($"Entity {entity} does not have every requested component.");
            bool useSlowPath = _observerCount != 0 || archetype.HasDisposableComponents || archetype.HasSharedColumns;
            for (int i = 0; i < types.Length && !useSlowPath; i++)
                useSlowPath = types[i].IsRelation;
            if (useSlowPath)
            {
                writer.SetSlow(this, entity, in values);
                return;
            }
            using var mutation = BeginStructuralMutation();
            if (!JobBookkeepingIdle()) CompleteEntityJobs(entity);
            using (EnterStructural())
            {
                writer.Write(archetype, info.ChunkIndex, info.SlotInChunk, in values, types, false);
            }
        }

        internal int SetComponentsHeterogeneousCore<TValues, TWriter>(ReadOnlySpan<Entity> entities,
            ReadOnlySpan<TValues> values, TWriter writer, ReadOnlySpan<ComponentType> types)
            where TValues : struct
            where TWriter : struct, IMultiComponentWriter<TValues>
        {
            CheckDisposed();
            if (entities.Length != values.Length)
                throw new ArgumentException("Entity and value batches must have the same length.", nameof(values));
            ValidateValueSetTypes(types);
            if (entities.IsEmpty) return 0;
            bool useSlowPath = _observerCount != 0;
            for (int i = 0; i < types.Length && !useSlowPath; i++)
                useSlowPath = types[i].IsRelation;
            if (useSlowPath)
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    TValues row = values[i];
                    SetMultiComponentValues(entities[i], row, writer, types);
                }
                return entities.Length;
            }
            using var mutation = BeginStructuralMutation();
            if (!JobBookkeepingIdle())
                for (int i = 0; i < entities.Length; i++) CompleteEntityJobs(entities[i]);
            using (EnterStructural())
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    ref var check = ref GetAliveInfoRef(entities[i]);
                    for (int j = 0; j < types.Length; j++)
                        if (!check.Archetype.Has(types[j]))
                            throw new InvalidOperationException($"Entity {entities[i]} does not have every requested component.");
                }
                for (int i = 0; i < entities.Length; i++)
                {
                    ref var info = ref GetEntityInfoRef(entities[i].Id);
                    var archetype = info.Archetype;
                    TValues row = values[i];
                    bool storageHooks = archetype.HasDisposableComponents || archetype.HasSharedColumns;
                    writer.Write(archetype, info.ChunkIndex, info.SlotInChunk, in row, types, storageHooks);
                }
            }
            return entities.Length;
        }

        /// <summary>同一普通组件的值批量添加到多个实体；一次结构作用域，逐实体提交。失败保留已提交前缀。</summary>
        public void AddComponents<T>(ReadOnlySpan<Entity> entities, in T value) where T : struct
        {
            CheckDisposed();
            if (entities.IsEmpty) return;
            var metadata = ComponentTypeManager.GetComponentType<T>();
            var values = new T[entities.Length];
            Array.Fill(values, value);
            int applied = 0;
            fixed (Entity* entityPtr = entities)
            fixed (T* valuePtr = values)
            {
                AddComponentRawBatch(entityPtr, (byte*)valuePtr, metadata.Id, entities.Length, Unsafe.SizeOf<T>(), ref applied);
            }
        }

        /// <summary>批量移除同一组件；一次结构作用域，逐实体提交。实体原本缺少该组件时该项为空操作。</summary>
        public void RemoveComponents<T>(ReadOnlySpan<Entity> entities) where T : struct
        {
            CheckDisposed();
            if (entities.IsEmpty) return;
            var metadata = ComponentTypeManager.GetComponentType<T>();
            int applied = 0;
            fixed (Entity* entityPtr = entities)
                RemoveComponentRawBatch(entityPtr, metadata.Id, entities.Length, ref applied);
        }

        /// <summary>逐实体写入同组件的一一对应值。参数在写入前全量校验，普通组件共享一个结构作用域。</summary>
        public void SetComponents<T>(ReadOnlySpan<Entity> entities, ReadOnlySpan<T> values) where T : struct
        {
            CheckDisposed();
            if (entities.Length != values.Length)
                throw new ArgumentException("Entity and value batches must have the same length.", nameof(values));
            if (entities.IsEmpty) return;
            var metadata = ComponentTypeManager.GetComponentType<T>();
            if (metadata.IsShared)
                throw new NotSupportedException($"Shared component '{typeof(T).FullName}' must be updated through SetSharedComponent<T>.");
            if (metadata.IsRelation || _observerCount != 0)
            {
                for (int i = 0; i < entities.Length; i++) Set(entities[i], values[i]);
                return;
            }
            using var mutation = BeginStructuralMutation();
            if (!JobBookkeepingIdle())
            {
                for (int i = 0; i < entities.Length; i++) CompleteEntityJobs(entities[i]);
            }
            using (EnterStructural())
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    ref var info = ref GetAliveInfoRef(entities[i]);
                    if (!info.Archetype.Has(metadata))
                        throw new InvalidOperationException($"Entity {entities[i]} does not have component {typeof(T).Name}.");
                }
                for (int i = 0; i < entities.Length; i++)
                {
                    ref var info = ref GetEntityInfoRef(entities[i].Id);
                    var archetype = info.Archetype;
                    if (archetype.HasDisposableComponents || archetype.HasSharedColumns)
                        archetype.SetStorageRaw(info.ChunkIndex, info.SlotInChunk, metadata, values[i]);
                    else
                        archetype.SetUnchecked(info.ChunkIndex, info.SlotInChunk, values[i]);
                }
            }
        }

        /// <summary>创建一个实体组并写入一一对应的普通组件 T；“一次批量调用”不等于单次结构提交或事务回滚。</summary>
        public Entity[] SpawnBatch<T>(ReadOnlySpan<T> values, params ComponentType[] additionalTypes) where T : struct
        {
            CheckDisposed();
            if (values.IsEmpty) return Array.Empty<Entity>();
            var metadata = ComponentTypeManager.GetComponentType<T>();
            if (metadata.IsShared || metadata.IsRelation)
                throw new NotSupportedException($"SpawnBatch<T> supports ordinary components only; '{typeof(T).FullName}' has shared or relation semantics.");
            var types = new List<ComponentType>((additionalTypes?.Length ?? 0) + 1);
            bool hasValueType = false;
            if (additionalTypes != null)
            {
                for (int i = 0; i < additionalTypes.Length; i++)
                {
                    if (additionalTypes[i].Id == metadata.Id) hasValueType = true;
                    types.Add(additionalTypes[i]);
                }
            }
            if (!hasValueType) types.Add(metadata);
            Entity[] entities = CreateEntities(values.Length, types.ToArray());
            SetComponents(entities, values);
            return entities;
        }
    }
}
