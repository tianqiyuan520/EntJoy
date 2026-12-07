using System;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// Chunk 元数据：每个 Archetype 构造时创建一份，所有该 Archetype 的 Chunk 共享。
    /// 包含组件布局信息（偏移、大小、enableable 位图位置）、Shared values 区布局，
    /// 这些在 Chunk 生命周期内不变。
    /// </summary>
    public sealed class ChunkMetadata
    {
        public readonly Archetype Archetype;
        public readonly int EntityCapacity;
        public readonly int TotalSize;
        public readonly int ComponentCount;
        internal int Alignment { get; private init; }

        // 组件数据在块内的偏移和大小，索引与 Archetype.Types 一一对应
        public readonly int[] ComponentOffsets;
        public readonly int[] ComponentSizes;

        // enableable 位图信息，索引与 Archetype.Types 对应，-1 表示不可 enable
        public readonly int[] EnableBitOffsets;
        public readonly int[] EnableStrideBytes;

        /// <summary>是否存在 enableable 列：为假时追加/移除实体无需遍历位图。</summary>
        public readonly bool HasEnableables;

        // 实体级变更位掩码在块内的偏移与字节数（-1/0 表示不启用变更追踪）
        public readonly int ChangedBitMaskOffset;
        public readonly int ChangedBitMaskSize;

        /// <summary>列级变更掩码（每列一位，-1 表示不启用）：哪些组件列在本帧被写过。</summary>
        public readonly int ChangedColumnMaskOffset;
        public readonly int ChangedColumnMaskSize;

        /// <summary>块内最后一次变更所属的世代（8 字节；-1 表示未启用变更追踪）。</summary>
        public readonly int ChangeVersionOffset;

        // Shared values 区

        /// <summary>
        /// Shared values 区起点（chunk 内存块内偏移；-1 表示无 shared 组件）。
        /// blittable shared 内联存值；managed shared 只存 int 索引（指向 EntityManager 哈希桶数组）。
        /// </summary>
        public readonly int SharedValuesOffset;

        /// <summary>每个 shared 类型在 Shared values 区内的偏移（索引与 Archetype.Types 对应，非 shared 为 -1）。</summary>
        public readonly int[] SharedValueOffsets;

        /// <summary>每个 shared 类型的大小：blittable = 类型大小；managed = sizeof(int)。</summary>
        public readonly int[] SharedValueSizes;

        /// <summary>managed shared 类型个数（chunk 槽位只存索引，值在 EntityManager）。</summary>
        public readonly int ManagedSharedCount;

        /// <summary>逐列是否关系列（索引同 <see cref="ComponentOffsets"/>）。关系列只能读，
        /// 逐次访问的可写引取用要判它；放元数据里省掉回查 Archetype.Types。</summary>
        internal readonly bool[] RelationColumns;

        public ChunkMetadata(
            Archetype archetype,
            int entityCapacity,
            int totalSize,
            int[] componentOffsets,
            int[] componentSizes,
            int[] enableBitOffsets,
            int[] enableStrideBytes,
            int changedBitMaskOffset = -1,
            int changedBitMaskSize = 0,
            int changedColumnMaskOffset = -1,
            int changedColumnMaskSize = 0,
            int changeVersionOffset = -1,
            int sharedValuesOffset = -1,
            int[] sharedValueOffsets = null,
            int[] sharedValueSizes = null,
            int managedSharedCount = 0,
            bool[] relationColumns = null)
        {
            Archetype = archetype;
            EntityCapacity = entityCapacity;
            TotalSize = totalSize;
            ComponentCount = componentOffsets.Length;
            ComponentOffsets = componentOffsets;
            ComponentSizes = componentSizes;
            EnableBitOffsets = enableBitOffsets;
            EnableStrideBytes = enableStrideBytes;
            HasEnableables = HasAnyEnableable(enableBitOffsets);
            ChangedBitMaskOffset = changedBitMaskOffset;
            ChangedBitMaskSize = changedBitMaskSize;
            ChangedColumnMaskOffset = changedColumnMaskOffset;
            ChangedColumnMaskSize = changedColumnMaskSize;
            ChangeVersionOffset = changeVersionOffset;
            SharedValuesOffset = sharedValuesOffset;
            SharedValueOffsets = sharedValueOffsets;
            SharedValueSizes = sharedValueSizes;
            ManagedSharedCount = managedSharedCount;
            RelationColumns = relationColumns ?? new bool[ComponentCount];
        }

        /// <summary>
        /// 计算指定容量的完整布局。Archetype 保存最终元数据并供其所有 Chunk 共享。
        /// </summary>
        public static ChunkMetadata Create(Archetype archetype, int entityCapacity, ComponentType[] componentTypes, bool enableChangeTracking = true)
            => Create(archetype, entityCapacity, componentTypes, enableChangeTracking, ChunkCacheLayout.Current);

        internal static ChunkMetadata Create(Archetype archetype, int entityCapacity, ComponentType[] componentTypes,
            bool enableChangeTracking, ChunkCacheLayout cacheLayout)
        {
            int lineSize = cacheLayout.LineSize;
            int alignment = Math.Max(lineSize, sizeof(ulong));
            int componentCount = componentTypes.Length;
            var componentOffsets = new int[componentCount];
            var componentSizes = new int[componentCount];
            var enableBitOffsets = new int[componentCount];
            var enableStrideBytes = new int[componentCount];
            var sharedValueOffsets = new int[componentCount];
            var sharedValueSizes = new int[componentCount];
            for (int i = 0; i < componentCount; i++)
            {
                enableBitOffsets[i] = -1;
                sharedValueOffsets[i] = -1;
            }

            // Entity 数组固定在偏移 0，其后依次是组件列、各 enableable 位图、变更位图、shared 区。
            // 布局用 64 位累加：超大组件 × 最小容量会超过 32 位，静默回绕会让列偏移变成负数。
            long offset = (long)entityCapacity * Unsafe.SizeOf<Entity>();
            offset = LayoutColumns(componentTypes, entityCapacity, cacheLayout, componentOffsets, componentSizes,
                enableBitOffsets, enableStrideBytes, offset, ref alignment);
            LayoutChangedBitMask(entityCapacity, lineSize, enableChangeTracking, ref offset,
                out int changedBitMaskOffset, out int changedBitMaskSize);
            LayoutChangedColumnMask(componentCount, enableChangeTracking, ref offset,
                out int changedColumnMaskOffset, out int changedColumnMaskSize);
            LayoutChangeVersion(enableChangeTracking, ref offset, out int changeVersionOffset);
            int sharedValuesOffset = LayoutSharedValues(componentTypes, lineSize, ref offset,
                sharedValueOffsets, sharedValueSizes, out int managedSharedCount, ref alignment);

            if (offset > int.MaxValue)
                throw new InvalidOperationException(
                    $"Chunk layout needs {offset} bytes for {componentCount} component(s) at capacity {entityCapacity}: " +
                    "a component is too large for a 32-bit chunk offset.");

            var relationColumns = new bool[componentCount];
            for (int i = 0; i < componentCount; i++) relationColumns[i] = componentTypes[i].IsRelation;

            return new ChunkMetadata(
                archetype,
                entityCapacity,
                (int)offset,
                componentOffsets,
                componentSizes,
                enableBitOffsets,
                enableStrideBytes,
                changedBitMaskOffset,
                changedBitMaskSize,
                changedColumnMaskOffset,
                changedColumnMaskSize,
                changeVersionOffset,
                sharedValuesOffset,
                sharedValueOffsets,
                sharedValueSizes,
                managedSharedCount,
                relationColumns) { Alignment = alignment };
        }

        // 有任一组件带启用位图才算 HasEnableables：偏移全为 -1 表示整块没有位图。
        private static bool HasAnyEnableable(int[] enableBitOffsets)
        {
            for (int i = 0; i < enableBitOffsets.Length; i++)
                if (enableBitOffsets[i] != -1) return true;
            return false;
        }

        // 每列按缓存行对齐；相邻列起点对缓存检测周期取余相同时再错开一行，分散组索引。返回新的游标。
        private static long LayoutColumns(ComponentType[] componentTypes, int entityCapacity, ChunkCacheLayout cacheLayout,
            int[] componentOffsets, int[] componentSizes, int[] enableBitOffsets, int[] enableStrideBytes, long offset,
            ref int alignment)
        {
            int lineSize = cacheLayout.LineSize;
            int conflictPeriod = cacheLayout.ConflictPeriod;
            long previousColumnOffset = 0;
            for (int i = 0; i < componentTypes.Length; i++)
            {
                var type = componentTypes[i];
                int componentSize = type.Size;
                int columnAlignment = componentSize > 0 && !type.IsShared
                    ? Math.Max(lineSize, ManagedValueLayout.AlignmentOf(type.Type)) : lineSize;
                alignment = Math.Max(alignment, columnAlignment);
                offset = ManagedValueLayout.Align(offset, columnAlignment);
                if (componentSize > 0)
                {
                    if (offset % conflictPeriod == previousColumnOffset % conflictPeriod)
                        offset += columnAlignment;
                    previousColumnOffset = offset;
                }

                componentOffsets[i] = (int)offset;
                componentSizes[i] = componentSize;
                offset += (long)entityCapacity * componentSize;

                if (type.IsEnableable)
                {
                    offset = ManagedValueLayout.Align(offset, sizeof(ulong));
                    int bitMapBytes = ChunkEnabledMask.GetWordCount(entityCapacity) * sizeof(ulong);
                    enableBitOffsets[i] = (int)offset;
                    enableStrideBytes[i] = bitMapBytes;
                    offset += bitMapBytes;
                }
            }
            return offset;
        }

        // 实体级变更位掩码占每实体 1 bit；不启用变更追踪时两个输出都是 -1 / 0。
        private static void LayoutChangedBitMask(int entityCapacity, int lineSize, bool enabled, ref long offset,
            out int maskOffset, out int maskSize)
        {
            if (!enabled)
            {
                maskOffset = -1;
                maskSize = 0;
                return;
            }
            offset = ManagedValueLayout.Align(offset, Math.Max(lineSize, sizeof(ulong)));
            maskOffset = (int)offset;
            maskSize = ChunkEnabledMask.GetWordCount(entityCapacity) * sizeof(ulong);
            offset += maskSize;
        }

        // 列级变更掩码：每列一位，紧跟在实体级掩码之后，落在同一段对齐区内。
        // 768 实体的实体级掩码是 96 字节、区间按 64 字节对齐，多出的 8 字节基本被尾部填充吸收。
        private static void LayoutChangedColumnMask(int componentCount, bool enabled, ref long offset,
            out int maskOffset, out int maskSize)
        {
            if (!enabled || componentCount <= 0)
            {
                maskOffset = -1;
                maskSize = 0;
                return;
            }
            maskSize = ChunkEnabledMask.GetWordCount(componentCount) * sizeof(ulong);
            maskOffset = (int)offset;
            offset += maskSize;
        }

        // 变更世代：8 字节，随变更位一起分配；未启用变更追踪时偏移为 -1。
        private static void LayoutChangeVersion(bool enabled, ref long offset, out int versionOffset)
        {
            if (!enabled)
            {
                versionOffset = -1;
                return;
            }
            versionOffset = (int)offset;
            offset += sizeof(ulong);
        }

        // blittable shared 内联存值；managed shared 只存 int 索引（值在 EntityManager 哈希桶数组）。
        private static int LayoutSharedValues(ComponentType[] componentTypes, int lineSize, ref long offset,
            int[] sharedValueOffsets, int[] sharedValueSizes, out int managedSharedCount, ref int alignment)
        {
            managedSharedCount = 0;
            bool hasShared = false;
            for (int i = 0; i < componentTypes.Length; i++)
            {
                if (!componentTypes[i].IsShared) continue;
                hasShared = true;
                if (componentTypes[i].IsManagedShared) managedSharedCount++;
            }
            if (!hasShared) return -1;

            offset = ManagedValueLayout.Align(offset, lineSize);
            int sharedValuesOffset = (int)offset;
            for (int i = 0; i < componentTypes.Length; i++)
            {
                var type = componentTypes[i];
                if (!type.IsShared) continue;
                bool managed = type.IsManagedShared;
                int valueAlignment = managed ? sizeof(int) : ManagedValueLayout.AlignmentOf(type.Type);
                alignment = Math.Max(alignment, valueAlignment);
                offset = ManagedValueLayout.Align(offset, valueAlignment);
                sharedValueOffsets[i] = (int)offset;
                sharedValueSizes[i] = managed ? sizeof(int) : type.Size;
                offset += sharedValueSizes[i];
            }
            return sharedValuesOffset;
        }
    }
}
