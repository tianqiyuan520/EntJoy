using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    public unsafe partial class DeferredCommandBuffer : IDisposable
    {
        private static int GetComponentTypeId<T>() where T : struct
        {
            try
            {
                return ComponentTypeManager.GetComponentType<T>().Id;
            }
            catch (TypeInitializationException error) when (error.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        /// <summary>记录 CreateEntity 命令（单实体；等价于 <c>CreateEntitiesRange(1, types)</c>）。</summary>
        public void CreateEntity(params ComponentType[] componentTypes)
        {
            CreateEntitiesRange(1, componentTypes);
        }

        /// <summary>批量创建：一次记录 N 个同原型实体，回放期走零分配批量路径。
        /// 返回 batchId，供 <see cref="SetComponentRange{T}"/> 引用本批实体。
        /// <paramref name="count"/> 为 0 时是合法的空操作并返回 -1；负数或无组件类型属于调用方错误，直接抛出。</summary>
        public int CreateEntitiesRange(int count, params ComponentType[] types)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), count, "Entity count must not be negative.");
            if (count == 0) return -1;
            if (types == null || types.Length == 0)
                throw new ArgumentException("At least one component type is required.", nameof(types));
            lock (_sync)
            {
                CloseDestroyRun();
                EnsureCapacity(sizeof(int) * 4);
                int typeSetIndex = GetOrAddTypeSet(types);
                int batchId = _recordedBatchCount;
                WriteInt(OP_CREATE_ENTITIES_RANGE);
                WriteInt(typeSetIndex);
                WriteInt(count);
                WriteInt(batchId);
                _recordedBatchCount = batchId + 1;
                CommandCount++;
                return batchId;
            }
        }

        /// <summary>批量写组件列：把 values 逐元素写进第 batchId 批实体的该列，记录期就拷进 staging，
        /// 回放期经定位表直接落列（无反射、无装箱）。</summary>
        public unsafe void SetComponentRange<T>(int batchId, NativeArray<T> values) where T : unmanaged
        {
            if (batchId < 0) return;
            int elemSize = Unsafe.SizeOf<T>();
            int n = values.Length;
            if (n <= 0) return;
            long payload = (long)n * elemSize;
            int total = CheckedSize(sizeof(int) * 5 + payload);
            var metadata = ComponentTypeManager.GetComponentType(typeof(T));
            if (metadata.IsShared)
                throw new NotSupportedException(
                    $"Shared component '{typeof(T).FullName}' cannot be written through SetComponentRange.");
            int typeId = metadata.Id;
            lock (_sync)
            {
                if (batchId >= _recordedBatchCount)
                    throw new ArgumentOutOfRangeException(nameof(batchId), batchId,
                        "batchId must refer to an earlier CreateEntitiesRange in this buffer.");
                CloseDestroyRun();
                EnsureCapacity(total);
                WriteInt(OP_SET_COMPONENT_RANGE);
                WriteInt(batchId);
                WriteInt(typeId);
                WriteInt(elemSize);
                WriteInt(n);
                Buffer.MemoryCopy(values.GetUnsafePtr(), _staging + _stagingOffset, payload, payload);
                _stagingOffset += (int)payload;
                CommandCount++;
            }
        }

        /// <summary>取某 batch 在 <see cref="CreatedEntities"/> 中的区间（回放期产出）。</summary>
        public void GetBatch(int batchId, out int start, out int count)
        {
            if (batchId >= 0 && batchId < _batchStarts.Count)
            {
                start = _batchStarts[batchId];
                count = _batchCounts[batchId];
                return;
            }
            start = -1;
            count = 0;
        }

        // 往 staging 追写一个 int 并前移游标；调用方保证容量已预留。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteInt(int value)
        {
            Unsafe.WriteUnaligned(_staging + _stagingOffset, value);
            _stagingOffset += sizeof(int);
        }

        /// <summary>组件类型集合去重池（集合种类很少，线性比较足够）。</summary>
        private int GetOrAddTypeSet(ComponentType[] types)
        {
            for (int i = 0; i < types.Length; i++)
                for (int j = i + 1; j < types.Length; j++)
                    if (types[i].Id == types[j].Id)
                        throw new ArgumentException($"Duplicate component type Id {types[i].Id} in CreateEntitiesRange.", nameof(types));
            for (int i = 0; i < _typeSets.Count; i++)
            {
                var set = _typeSets[i];
                if (set.Length != types.Length) continue;
                bool same = true;
                for (int k = 0; k < set.Length; k++)
                    if (set[k].Id != types[k].Id) { same = false; break; }
                if (same) return i;
            }
            // 记录期与回放期跨帧：类型数组必须独立持有，不能跟随调用方复用的临时数组变化。
            _typeSets.Add((ComponentType[])types.Clone());
            return _typeSets.Count - 1;
        }

        private unsafe void EnsureCreatedEntityCapacity(int needed)
            => GrowEntityTable(ref _createdEntities, ref _createdEntityCapacity, _createdEntityCount, needed, 1024);

        /// <summary>
        /// 记录 DestroyEntity 命令。连续的 destroy 会在回放期合并成一次批量销毁：
        /// 记录期把实体 append 到非托管表，staging 里只留 `[OP_DESTROY_RANGE][startIndex][count]` 一条
        /// <c>EntityManager.DestroyEntities</c>（每批一次 job 等待 + 一次锁）。
        /// </summary>
        public void DestroyEntity(Entity entity)
        {
            lock (_sync)
            {
                EnsureDestroyCapacity(checked(_destroyEntityCount + 1));
                if (!_destroyRunOpen)
                {
                    EnsureCapacity(sizeof(int) * 3);
                    WriteInt(OP_DESTROY_RANGE);
                    _destroyRunStart = _destroyEntityCount;
                    WriteInt(_destroyRunStart);
                    _destroyCountFieldOffset = _stagingOffset;
                    WriteInt(0);
                    _destroyRunOpen = true;
                    CommandCount++;   // 一条命令 = 一个连续段
                }
                _destroyEntities[_destroyEntityCount++] = entity;
                Unsafe.WriteUnaligned(_staging + _destroyCountFieldOffset, _destroyEntityCount - _destroyRunStart);
            }
        }

        /// <summary>
        /// 批量记录销毁：同一连续段只取一次锁、只写一条范围命令。
        /// 回放仍走 <c>EntityManager.DestroyEntities</c>，与逐条销毁顺序等价。
        /// </summary>
        public void DestroyEntities(ReadOnlySpan<Entity> entities)
        {
            if (entities.IsEmpty) return;
            lock (_sync)
            {
                EnsureDestroyCapacity(checked(_destroyEntityCount + entities.Length));
                if (!_destroyRunOpen)
                {
                    EnsureCapacity(sizeof(int) * 3);
                    WriteInt(OP_DESTROY_RANGE);
                    _destroyRunStart = _destroyEntityCount;
                    WriteInt(_destroyRunStart);
                    _destroyCountFieldOffset = _stagingOffset;
                    WriteInt(0);
                    _destroyRunOpen = true;
                    CommandCount++;
                }
                fixed (Entity* source = entities)
                    Buffer.MemoryCopy(source, _destroyEntities + _destroyEntityCount,
                        (long)(_destroyEntityCapacity - _destroyEntityCount) * sizeof(Entity),
                        (long)entities.Length * sizeof(Entity));
                _destroyEntityCount += entities.Length;
                Unsafe.WriteUnaligned(_staging + _destroyCountFieldOffset, _destroyEntityCount - _destroyRunStart);
            }
        }

        /// <summary>记录 AddComponent 命令</summary>
        public void AddComponent<T>(Entity entity, T value) where T : struct
        {
            var metadata = ComponentTypeManager.GetComponentType(typeof(T));
            if (metadata.IsShared)
                throw new NotSupportedException(
                    $"Shared component '{typeof(T).FullName}' cannot be added through the command buffer; create the entity with its shared value or use SetSharedComponent<T>.");
            int typeId = metadata.Id;
            // 单条命令的字节数是编译期常量，直接折叠，不必逐条做溢出检查。
            int compSize = Unsafe.SizeOf<T>();
            int totalSize = sizeof(int) * 3 + sizeof(Entity) + compSize;
            lock (_sync) RecordAddComponentCore(entity, typeId, &value, compSize, totalSize);
        }

        private unsafe void RecordAddComponentCore(Entity entity, int typeId, void* value, int compSize, int totalSize)
        {
            CloseDestroyRun();
            // 绝大多数命令落在已预留区间内，先做一次比较，满时才走扩容路径。
            // 比较写成"剩余空间 - 命令字节数"，两者都非负，不会在加法上溢出。
            if (totalSize > _stagingCapacity - _stagingOffset) EnsureCapacity(totalSize);

            int offset = _stagingOffset;
            Unsafe.WriteUnaligned(_staging + offset, OP_ADD_COMPONENT);
            offset += sizeof(int);
            Unsafe.WriteUnaligned(_staging + offset, entity);
            offset += sizeof(Entity);
            Unsafe.WriteUnaligned(_staging + offset, typeId);
            offset += sizeof(int);
            Unsafe.WriteUnaligned(_staging + offset, compSize);
            offset += sizeof(int);
            Unsafe.CopyBlockUnaligned(_staging + offset, value, (uint)compSize);
            offset += compSize;
            _stagingOffset = offset;
            CommandCount++;
        }

        /// <summary>记录 RemoveComponent 命令</summary>
        public void RemoveComponent<T>(Entity entity) where T : struct
        {
            int typeId = GetComponentTypeId<T>();
            lock (_sync) RecordRemoveComponentCore(entity, typeId);
        }

        private void RecordRemoveComponentCore(Entity entity, int typeId)
        {
            CloseDestroyRun();
            if (_stagingOffset + sizeof(int) + sizeof(Entity) + sizeof(int) > _stagingCapacity)
                EnsureCapacity(sizeof(int) + sizeof(Entity) + sizeof(int));

            int offset = _stagingOffset;
            Unsafe.WriteUnaligned(_staging + offset, OP_REMOVE_COMPONENT);
            offset += sizeof(int);
            Unsafe.WriteUnaligned(_staging + offset, entity);
            offset += sizeof(Entity);
            Unsafe.WriteUnaligned(_staging + offset, typeId);
            offset += sizeof(int);
            _stagingOffset = offset;
            CommandCount++;
        }

    }
}
