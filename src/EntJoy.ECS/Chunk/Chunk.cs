using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EntJoy.ECS
{
    /// <summary>
    /// 一个数据块：持有指向非托管内存的指针与共享元数据，组件按 SoA 排布；布局信息（列偏移、列大小、启用位图、
    /// 变更位图、shared 区）都在 <see cref="ChunkMetadata"/> 里，同原型各块共享。
    /// </summary>
    /// <remarks>
    /// 值类型：经 <c>ChunkList[i]</c> 或 <c>foreach</c> 取到的是副本；<see cref="AddEntity"/>、<see cref="RemoveEntity"/>
    /// 是 internal，只能由 <see cref="Archetype"/> 经 <c>ref</c> 调用；位图与组件数据都在非托管内存里，副本指向同一块内存，读写都生效。
    /// </remarks>
    public unsafe struct Chunk
    {
        private const int EntityArrayOffset = 0;

        public readonly ChunkMetadata Meta;
        public readonly nint MemoryBlock;

        private int _entityCount;
        // 块寿命租约：回收时置失效，所有副本一起失效；仍在使用的块不受影响。
        private readonly ChunkBlockLease _lease;
        // 用过的最大槽位数 + 1。低于它的槽位可能残留旧实体的数据，追加时要再清一次。
        private int _highWater;

        public Archetype Archetype => Meta.Archetype;
        public readonly int EntityCount => _entityCount;
        internal long StructuralVersion => _lease == null ? 0 : Volatile.Read(ref _lease.StructuralVersion);
        public int Capacity => Meta.EntityCapacity;
        public int TotalSize => Meta.TotalSize;
        public int ComponentCount => Meta.ComponentCount;
        public bool HasSharedValues => Meta.SharedValuesOffset != -1;

        /// <summary>在 Archetype 的 slab 内存上构造块：清零位图与非托管数据区，使新块呈空状态。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Chunk(ChunkMetadata meta, nint memoryBlock)
        {
            Meta = meta;
            MemoryBlock = memoryBlock;
            _entityCount = 0;
            _highWater = 0;
            _lease = new ChunkBlockLease();
            ClearBitMaps(meta, memoryBlock);
            ClearComponentData(meta, memoryBlock);
            ClearSharedValues(meta, memoryBlock);
        }

        // slab 内存来自池、跨 World 复用，位图必须清零：残留位会让启用状态与 WithChanged 过滤出假阳性。
        private static void ClearBitMaps(ChunkMetadata meta, nint memoryBlock)
        {
            for (int i = 0; i < meta.ComponentCount; i++)
            {
                if (meta.EnableBitOffsets[i] != -1 && meta.EnableStrideBytes[i] > 0)
                    Unsafe.InitBlock((byte*)memoryBlock + meta.EnableBitOffsets[i], 0, (uint)meta.EnableStrideBytes[i]);
            }
            if (meta.ChangedBitMaskOffset != -1 && meta.ChangedBitMaskSize > 0)
                Unsafe.InitBlock((byte*)memoryBlock + meta.ChangedBitMaskOffset, 0, (uint)meta.ChangedBitMaskSize);
            if (meta.ChangedColumnMaskOffset != -1 && meta.ChangedColumnMaskSize > 0)
                Unsafe.InitBlock((byte*)memoryBlock + meta.ChangedColumnMaskOffset, 0, (uint)meta.ChangedColumnMaskSize);
            if (meta.ChangeVersionOffset != -1)
                *(ulong*)((byte*)memoryBlock + meta.ChangeVersionOffset) = 0UL;
        }

        // 未使用槽位不被读取，整块清一次即可；追加时只补清复用过的槽位。
        private static void ClearComponentData(ChunkMetadata meta, nint memoryBlock)
        {
            for (int i = 0; i < meta.ComponentCount; i++)
            {
                if (meta.ComponentSizes[i] > 0)
                    Unsafe.InitBlock((byte*)memoryBlock + meta.ComponentOffsets[i], 0,
                        (uint)(meta.EntityCapacity * meta.ComponentSizes[i]));
            }
        }

        // shared 区残留旧值会让按值分组查询把不同组的实体混进同一块。
        private static void ClearSharedValues(ChunkMetadata meta, nint memoryBlock)
        {
            if (meta.SharedValuesOffset != -1)
                Unsafe.InitBlock((byte*)memoryBlock + meta.SharedValuesOffset, 0,
                    (uint)(meta.TotalSize - meta.SharedValuesOffset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void AddEntity(Entity entity)
        {
            if (_entityCount >= Meta.EntityCapacity)
                throw new InvalidOperationException("Chunk is full");

            int slot = _entityCount;
            ((Entity*)((byte*)MemoryBlock + EntityArrayOffset))[slot] = entity;
            InitializeSlot(slot);
            _entityCount = slot + 1;
            BumpStructuralVersion();
        }

        // 首次使用的槽位由构造时的整块清零保证为零；复用过的槽位要逐列再清。
        // 关系列的空槽必须是 -1（全零代表真实实体 0/v0），无论是否复用都要写。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InitializeSlot(int slot)
        {
            bool reused = slot < _highWater;
            if (!reused) _highWater = slot + 1;

            bool relations = Meta.Archetype.HasRelationships;
            if (reused || relations)
            {
                for (int i = 0; i < Meta.ComponentCount; i++)
                {
                    int size = Meta.ComponentSizes[i];
                    byte* column = (byte*)MemoryBlock + Meta.ComponentOffsets[i] + slot * size;
                    if (reused) BufferCopy.Zero(column, size);
                    if (relations) InitializeRelationSlots(i, column);
                }
            }

            if (!Meta.HasEnableables && Meta.ChangedBitMaskOffset == -1 && Meta.ChangedColumnMaskOffset == -1) return;
            for (int i = 0; i < Meta.ComponentCount; i++)
            {
                if (Meta.EnableBitOffsets[i] != -1)
                    *EnableWordAt(i, slot) |= 1UL << (slot & 63);
            }
            ClearChangedBitsForSlot(slot);
        }

        // 复用槽位要清掉上一任实体的变更标记：否则新实体会凭空"本帧被写过"。
        // 列级掩码是整块共享的保守标记（每列一位，不代表某个槽位），不随槽位复用修改。
        private void ClearChangedBitsForSlot(int slot)
        {
            if (Meta.ChangedBitMaskOffset == -1) return;
            ((ulong*)((byte*)MemoryBlock + Meta.ChangedBitMaskOffset))[slot >> 6] &= ~(1UL << (slot & 63));
        }

        private void InitializeRelationSlots(int componentIndex, byte* column)
        {
            var type = Meta.Archetype.Types[componentIndex];
            if (!type.IsRelation) return;
            int slotCount = Math.Max(1, type.MultiRelationMaxSlots);
            for (int s = 0; s < slotCount; s++)
            {
                // RelationSlot 是 8 字节：TargetId 与 TargetVersion，空槽两个都写 -1。
                ((int*)column)[s * 2] = -1;
                ((int*)column)[s * 2 + 1] = -1;
            }
        }

        /// <summary>
        /// 移除指定槽位：析构其组件、把末位实体搬进空洞。调用者负责后续的位置索引修正。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RemoveEntity(int index, bool continueOnDisposeError, bool skipDisposal = false)
        {
            if (index < 0 || index >= _entityCount)
                throw new IndexOutOfRangeException();

            int last = _entityCount - 1;
            if (!skipDisposal) DisposeSlotComponents(index, continueOnDisposeError);

            if (last > index)
                MoveSlot(last, index);
            else
            {
                ClearEnableBits(index);
                // 末位删除不搬槽位：变更位留在这里会被下一次扫描算进"本帧有改动"。
                ClearChangedBitsForSlot(index);
            }

            _entityCount = last;
            BumpStructuralVersion();
        }

        private void DisposeSlotComponents(int slot, bool continueOnDisposeError)
        {
            if (!Meta.Archetype.HasDisposableComponents) return;
            var types = Meta.Archetype.Types;
            for (int i = 0; i < Meta.ComponentCount; i++)
            {
                byte* value = (byte*)MemoryBlock + Meta.ComponentOffsets[i] + slot * Meta.ComponentSizes[i];
                try
                {
                    ComponentTypeManager.DestroyComponentValue(types[i], value);
                }
                catch (Exception exception) when (continueOnDisposeError)
                {
                    Console.Error.WriteLine($"[ECS] Dispose failed for '{types[i].Type}': {exception}");
                }
            }
        }

        // 纯位拷贝：持有原生内存的组件转移所有权即可，不做析构。
        private void MoveSlot(int from, int to)
        {
            Entity* entities = (Entity*)((byte*)MemoryBlock + EntityArrayOffset);
            entities[to] = entities[from];
            MoveChangedBit(from, to);

            for (int i = 0; i < Meta.ComponentCount; i++)
            {
                int size = Meta.ComponentSizes[i];
                byte* src = (byte*)MemoryBlock + Meta.ComponentOffsets[i] + from * size;
                byte* dst = (byte*)MemoryBlock + Meta.ComponentOffsets[i] + to * size;
                BufferCopy.Copy(dst, src, size);
            }

            if (!Meta.HasEnableables) return;
            for (int i = 0; i < Meta.ComponentCount; i++)
            {
                if (Meta.EnableBitOffsets[i] == -1) continue;
                bool enabled = (*EnableWordAt(i, from) & (1UL << (from & 63))) != 0;
                SetEnableBit(i, to, enabled);
                SetEnableBit(i, from, false);
            }
        }

        /// <summary>
        /// 把源槽的"实体已修改"位搬到目标槽并清掉源位。
        /// 不搬会让搬进空洞的实体现"被删实体的变更状态"，而它自己的位留在越界槽上。
        /// </summary>
        private void MoveChangedBit(int from, int to)
        {
            ulong* bitMap = ChangedBitMask();
            if (bitMap == null) return;
            ulong fromBit = 1UL << (from & 63);
            ulong toBit = 1UL << (to & 63);
            if ((bitMap[from >> 6] & fromBit) != 0) bitMap[to >> 6] |= toBit;
            else bitMap[to >> 6] &= ~toBit;
            bitMap[from >> 6] &= ~fromBit;
        }

        private void ClearEnableBits(int slot)
        {
            if (!Meta.HasEnableables) return;
            for (int i = 0; i < Meta.ComponentCount; i++)
            {
                if (Meta.EnableBitOffsets[i] != -1) SetEnableBit(i, slot, false);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>只读逐实体访问；可写访问只允许经 Archetype/EntityManager 的受控写入口。</summary>
        public ref readonly T GetComponent<T>(int entityIndex, int componentIndex) where T : struct
        {
            ref readonly var value = ref GetComponentStorage<T>(entityIndex, componentIndex);
            if (Meta.RelationColumns[componentIndex])
                throw new InvalidOperationException(
                    "Relationship columns require GetComponentReadOnly; change values through EntityManager or DeferredCommandBuffer.");
            return ref value;
        }

        /// <summary>受控写入口：仅供 Archetype 的写 API 使用，包含关系列/可写访问校验。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref T GetComponentWritable<T>(int entityIndex, int componentIndex) where T : struct
        {
            ComponentTypeManager.CheckWritableAccess<T>();
            ref var value = ref GetComponentStorage<T>(entityIndex, componentIndex);
            if (Meta.RelationColumns[componentIndex])
                throw new InvalidOperationException(
                    "Relationship columns require GetComponentReadOnly; change values through EntityManager or DeferredCommandBuffer.");
            return ref value;
        }

        public ref readonly T GetComponentReadOnly<T>(int entityIndex, int componentIndex) where T : struct
            => ref GetComponentStorage<T>(entityIndex, componentIndex);

        /// <summary>调用方已校验实体句柄与列下标时使用：省掉处置与两处越界复查，仍拒绝写关系列。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref T GetComponentUnchecked<T>(int entityIndex, int componentIndex) where T : struct
        {
            ComponentTypeManager.CheckWritableAccess<T>();
            if (Meta.Archetype.Types[componentIndex].IsShared)
                throw new NotSupportedException("Shared components have no per-entity column.");
            if (Meta.RelationColumns[componentIndex])
                throw new InvalidOperationException(
                    "Relationship columns require GetComponentReadOnly; change values through EntityManager or DeferredCommandBuffer.");
            return ref Unsafe.AsRef<T>(
                (byte*)MemoryBlock + Meta.ComponentOffsets[componentIndex] + entityIndex * Meta.ComponentSizes[componentIndex]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref T GetComponentStorage<T>(int entityIndex, int componentIndex) where T : struct
        {
            ValidateView();
            Meta.Archetype.CheckReadable();
            if ((uint)entityIndex >= (uint)_entityCount)
                throw new IndexOutOfRangeException($"Entity index {entityIndex} out of range (count={_entityCount}).");
            if ((uint)componentIndex >= (uint)Meta.ComponentCount)
                throw new IndexOutOfRangeException($"Component index {componentIndex} out of range (count={Meta.ComponentCount}).");
            var type = Meta.Archetype.Types[componentIndex];
            if (type.Type != typeof(T))
                throw new InvalidOperationException($"Column {componentIndex} does not store {typeof(T)} values.");
            if (type.IsShared)
                throw new NotSupportedException("Shared components have no per-entity column.");
            return ref Unsafe.AsRef<T>(
                (byte*)MemoryBlock + Meta.ComponentOffsets[componentIndex] + entityIndex * Meta.ComponentSizes[componentIndex]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref Entity GetEntity(int entityIndex)
        {
            ValidateView();
            if ((uint)entityIndex >= (uint)_entityCount)
                throw new IndexOutOfRangeException($"Entity index {entityIndex} out of range (count={_entityCount}).");
            return ref ((Entity*)((byte*)MemoryBlock + EntityArrayOffset))[entityIndex];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nint GetEntityPointer()
        {
            ValidateView();
            return MemoryBlock + EntityArrayOffset;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly nint GetComponentArrayPointer(int componentIndex)
        {
            ValidateView();
            return MemoryBlock + Meta.ComponentOffsets[componentIndex];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetComponentOffset(int componentIndex)
        {
            ValidateView();
            return Meta.ComponentOffsets[componentIndex];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong* GetEnableBitMapPointer(int componentIndex)
        {
            ValidateView();
            return Meta.EnableBitOffsets[componentIndex] == -1
                ? null
                : (ulong*)((byte*)MemoryBlock + Meta.EnableBitOffsets[componentIndex]);
        }

        // 块被回收后租约失效，所有副本一起拒绝访问；零值 Chunk 没有租约，同样视为不可用。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void ValidateView()
        {
            if (_lease != null && _lease.Alive) return;
            throw new ObjectDisposedException(
                nameof(Chunk),
                "Chunk memory was released or moved; re-acquire the chunk from a fresh query.");
        }

        // 块内存被回收时由 Archetype 调用：只置租约失效，副本的后续访问由 ValidateView 拒绝。
        internal void InvalidateLease() => _lease.Alive = false;

        private void BumpStructuralVersion()
        {
            if (_lease != null) Interlocked.Increment(ref _lease.StructuralVersion);
        }

        // 不经实体数校验的位图字指针：追加时槽位下标等于当前实体数，两种校验在此都不成立。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong* EnableWordAt(int componentIndex, int slot)
            => (ulong*)((byte*)MemoryBlock + Meta.EnableBitOffsets[componentIndex]) + (slot >> 6);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetEnableBit(int componentIndex, int slot, bool enabled)
        {
            ulong* word = EnableWordAt(componentIndex, slot);
            ulong mask = 1UL << (slot & 63);
            if (enabled) *word |= mask;
            else *word &= ~mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool GetComponentEnabled(int componentIndex, int entityIndex)
        {
            CheckEnableableEntity(componentIndex, entityIndex, out ulong* word, out ulong mask);
            return (*word & mask) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetComponentEnabled(int componentIndex, int entityIndex, bool enabled)
        {
            CheckEnableableEntity(componentIndex, entityIndex, out ulong* word, out ulong mask);
            if (enabled) *word |= mask;
            else *word &= ~mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckEnableableEntity(int componentIndex, int entityIndex, out ulong* word, out ulong mask)
        {
            if ((uint)entityIndex >= (uint)_entityCount)
                throw new IndexOutOfRangeException($"Entity index {entityIndex} out of range (count={_entityCount}).");
            if (GetEnableBitMapPointer(componentIndex) == null)
                throw new InvalidOperationException("Component is not enableable.");
            word = EnableWordAt(componentIndex, entityIndex);
            mask = 1UL << (entityIndex & 63);
        }

        // shared 区：blittable 类型内联存值，managed 类型只存哈希桶索引。同块内所有实体共享同一组值。

        /// <summary>读取 managed shared 索引（指向 EntityManager 的哈希桶值数组）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetSharedValueIndex(int componentIndex)
        {
            ValidateView();
            return *(int*)((byte*)MemoryBlock + RequireSharedOffset(componentIndex));
        }

        /// <summary>写入 managed shared 索引（指向 EntityManager 的哈希桶值数组）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetSharedValueIndex(int componentIndex, int index)
        {
            ValidateView();
            *(int*)((byte*)MemoryBlock + RequireSharedOffset(componentIndex)) = index;
        }

        /// <summary>shared 组件在块内的槽位指针（NativeTranspiler ABI：blittable 值或 int 索引）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nint GetSharedValuePointer(int componentIndex)
        {
            ValidateView();
            int offset = Meta.SharedValueOffsets[componentIndex];
            return offset == -1 ? nint.Zero : MemoryBlock + offset;
        }

        private int RequireSharedOffset(int componentIndex)
        {
            int offset = Meta.SharedValueOffsets[componentIndex];
            if (offset == -1)
                throw new InvalidOperationException($"Component index {componentIndex} is not a shared component.");
            return offset;
        }

        // 变更追踪：每实体一位，标记本帧被写过的实体，供 WithChanged 过滤。

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong* ChangedBitMask()
            => Meta.ChangedBitMaskOffset == -1 ? null : (ulong*)((byte*)MemoryBlock + Meta.ChangedBitMaskOffset);

        /// <summary>列级变更掩码基址，供原生作业就地置位；未启用变更追踪时为 null。</summary>
        public ulong* GetChangedColumnMaskPointer()
        {
            ValidateView();
            return ChangedColumnMask();
        }

        /// <summary>本块最后一次变更所属世代（未启用变更追踪时返回 0）。</summary>
        public ulong ChangeVersion
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                ulong* version = ChangeVersionPtr();
                return version == null ? 0UL : *version;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong* ChangeVersionPtr()
            => Meta.ChangeVersionOffset == -1 ? null : (ulong*)((byte*)MemoryBlock + Meta.ChangeVersionOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void BumpChangeVersion() => BumpChangeVersionTo(Archetype.Owner.ChangeVersion);

        /// <summary>把本块的变更世代写成 generation（供提交方覆盖原生内核写入）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void BumpChangeVersionTo(ulong generation)
        {
            ulong* version = ChangeVersionPtr();
            if (version != null) *version = generation;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong* ChangedColumnMask()
            => Meta.ChangedColumnMaskOffset == -1 ? null : (ulong*)((byte*)MemoryBlock + Meta.ChangedColumnMaskOffset);

        /// <summary>标记该列在本帧被写过（列索引同 Archetype.Types）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void MarkColumnChanged(int componentIndex)
        {
            ValidateView();
            ulong* mask = ChangedColumnMask();
            if (mask == null || (uint)componentIndex >= (uint)Meta.ComponentCount) return;
            ref long word = ref *(long*)&mask[componentIndex >> 6];
            Interlocked.Or(ref word, unchecked((long)(1UL << (componentIndex & 63))));
            BumpChangeVersion();
        }

        /// <summary>该列在本帧是否被写过。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasColumnChanged(int componentIndex)
        {
            ValidateView();
            ulong* mask = ChangedColumnMask();
            if (mask == null || (uint)componentIndex >= (uint)Meta.ComponentCount) return false;
            return (mask[componentIndex >> 6] & (1UL << (componentIndex & 63))) != 0;
        }

        /// <summary>检查指定实体是否在本帧被修改过。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEntityChanged(int entityIndex)
        {
            ValidateView();
            if ((uint)entityIndex >= (uint)_entityCount)
                throw new IndexOutOfRangeException($"Entity index {entityIndex} out of range (count={_entityCount}).");
            ulong* bitMap = ChangedBitMask();
            if (bitMap == null) return false;
            return (bitMap[entityIndex >> 6] & (1UL << (entityIndex & 63))) != 0;
        }

        /// <summary>标记指定实体已修改。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void MarkEntityChanged(int entityIndex)
        {
            ValidateView();
            if ((uint)entityIndex >= (uint)_entityCount)
                throw new IndexOutOfRangeException($"Entity index {entityIndex} out of range (count={_entityCount}).");
            ulong* bitMap = ChangedBitMask();
            if (bitMap == null) return;
            bitMap[entityIndex >> 6] |= 1UL << (entityIndex & 63);
            BumpChangeVersion();
        }

        /// <summary>清除本块所有变更标记（帧末调用）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearChangedBitMask()
        {
            ValidateView();
            ulong* bitMap = ChangedBitMask();
            if (bitMap != null)
                for (int i = 0; i < ChunkEnabledMask.GetWordCount(Meta.EntityCapacity); i++) bitMap[i] = 0;
            ulong* columnMask = ChangedColumnMask();
            if (columnMask != null)
                for (int i = 0; i < ChunkEnabledMask.GetWordCount(Meta.ComponentCount); i++) columnMask[i] = 0;
        }

        /// <summary>本块是否有任何实体被修改过。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasAnyEntityChanged()
        {
            ValidateView();
            ulong* bitMap = ChangedBitMask();
            if (bitMap == null) return false;
            for (int i = 0; i < ChunkEnabledMask.GetWordCount(_entityCount); i++)
            {
                if (bitMap[i] != 0) return true;
            }
            return false;
        }
    }
}
