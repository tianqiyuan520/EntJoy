using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.ECS;

namespace EntJoy.ECS.JobSystem
{
    /// <summary>共同收集器：archetype 扫描 + chunk 收集 + payload 填充。
    /// 生产调度经 <see cref="ChunkJobScheduler"/> 的缓存构建（Cache.cs）取 payload；
    /// 本类的 CollectAndBuildNative / CollectAndBuildEntityBatch 仅供测试直接构造 payload 并检查 filter，
    /// 不承担生产调度入口的职责。</summary>
    public static unsafe partial class ChunkJobCollector
    {
        internal static void ValidateJobQuery(QueryBuilder query)
        {
            if (query.HasRelationshipFilter && (query.RelationshipFilterType.Size < sizeof(RelationSlot)
                || !query.RelationshipFilterType.IsRelation))
                throw new ArgumentException("A relationship query requires a registered relationship type.", nameof(query));
        }

        internal static int CheckedBytes(long count, int elementSize)
        {
            if (count < 0 || count > int.MaxValue / (long)elementSize)
                throw new OverflowException("Chunk job payload exceeds Int32.MaxValue.");
            return (int)(count * elementSize);
        }

        // 共享缓冲
        [ThreadStatic] private static Chunk[] s_chunkBuffer;
        [ThreadStatic] private static List<Archetype> s_archetypeBuffer;

        // 核心：archetype 扫描 + chunk 收集
        /// <summary>
        /// 扫描所有 archetype，收集匹配 query 的非空 chunk 到 s_chunkBuffer，返回 chunk 数量。
        /// </summary>
        internal static int CollectMatchingChunks(EntityManager entityManager, QueryBuilder query, List<Archetype> matchingArchetypes)
        {
            ValidateJobQuery(query);
            s_chunkBuffer ??= new Chunk[64];
            int count = 0;
            for (int i = 0; i < entityManager.ArchetypeCount; i++)
            {
                var arch = entityManager.Archetypes[i];
                if (arch != null && arch.IsMatch(query))
                {
                    matchingArchetypes.Add(arch);
                    foreach (var c in arch.ChunkSpan)
                        if (entityManager.MatchesChunk(query, c))
                        {
                            if (count >= s_chunkBuffer.Length)
                                Array.Resize(ref s_chunkBuffer, s_chunkBuffer.Length * 2);
                            s_chunkBuffer[count++] = c;
                        }
                }
            }
            return count;
        }

        /// <summary>本次收集到的 chunk；长度取 <see cref="CollectMatchingChunks"/> 的返回值。
        /// 内容位于线程本地复用缓冲，只在该线程下一次收集之前有效。</summary>
        internal static ReadOnlySpan<Chunk> ChunkBuffer(int count) => s_chunkBuffer.AsSpan(0, count);
        // 托管路径：轻量 payload（entityCount + componentCount + enableBitMaps + chunkId）
        /// <summary>
        /// 构建托管路径的 ChunkJobData* 表：只填 entityCount、componentCount、enableBitMaps、chunkHandle(=chunkId)。
        /// 组件数组指针/大小/类型索引/required 均 null——组件数据走 Chunk 对象（不跨边界）。
        /// </summary>
        internal static ChunkJobData* BuildManagedPayload(Chunk[] chunks, int count, bool fillBitmaps, out Chunk[] chunkArray)
        {
            chunkArray = chunks;
            var tablePtr = (ChunkJobData*)Marshal.AllocHGlobal(CheckedBytes(count, sizeof(ChunkJobData)));
            Unsafe.InitBlockUnaligned(tablePtr, 0, (uint)CheckedBytes(count, sizeof(ChunkJobData)));
            try
            {
                for (int ci = 0; ci < count; ci++)
                {
                    var chunk = chunks[ci];
                    int compCount = chunk.ComponentCount;
                    void** bitmaps = null;
                    if (fillBitmaps)
                    {
                        bitmaps = (void**)Marshal.AllocHGlobal(CheckedBytes(compCount, sizeof(void*)));
                        for (int c = 0; c < compCount; c++)
                            bitmaps[c] = chunk.GetEnableBitMapPointer(c);
                    }
                    tablePtr[ci] = new ChunkJobData
                    {
                        entityArray = null, entityCount = chunk.EntityCount,
                        componentCount = compCount, componentArrays = null, componentSizes = null,
                        enableBitMaps = bitmaps, componentTypeIndices = null,
                        chunkHandle = (IntPtr)ci,
                        requiredComponentArrays = null, requiredComponentCount = 0
                    };
                }
                return tablePtr;
            }
            catch
            {
                FreeChunkJobDataPayload(tablePtr, count);
                throw;
            }
        }

        // Native/ISPC 路径：完整 payload（所有组件指针）
        internal static ChunkJobData* BuildNativePayload(Chunk[] chunks, int count, int[]? requiredIds, GCHandle[]? gcHandles, QueryBuilder query = default)
        {
            int bytes = CheckedBytes(count, sizeof(ChunkJobData));
            var tablePtr = (ChunkJobData*)Marshal.AllocHGlobal(bytes);
            Unsafe.InitBlockUnaligned(tablePtr, 0, (uint)bytes);
            try
            {
                for (int ci = 0; ci < count; ci++)
                {
                    IntPtr handle = gcHandles != null ? (IntPtr)gcHandles[ci] : IntPtr.Zero;
                    tablePtr[ci] = ChunkJobScheduler.BuildChunkJobData(chunks[ci], requiredIds, requiredIds?.Length ?? 0, handle, query, withComponentSizes: true);
                }
                return tablePtr;
            }
            catch
            {
                FreeChunkJobDataPayload(tablePtr, count);
                throw;
            }
        }

        // 逐行释放复用单块版本：字段清单只维护一处，加字段不会漏。
        internal static void FreeChunkJobDataPayload(ChunkJobData* tablePtr, int count)
        {
            if (tablePtr == null) return;
            for (int i = 0; i < count; i++)
                ChunkJobScheduler.FreeChunkJobData(in tablePtr[i]);
            Marshal.FreeHGlobal((IntPtr)tablePtr);
        }

        // Cpp entity batch 路径：EntityBatchData*。行填充复用 ChunkJobScheduler.FillEntityBatches，
        // 本路径不持有块级变更跟踪的分配，故 enableBitMaps 与变更跟踪字段留空。
        internal static void BuildEntityBatchPayload(Chunk[] chunks, int count, int[]? requiredIds,
            out EntityBatchData* batchesPtr, out int batchCount, out void* compArraysBlock, out void* enableBitMapsBlock, QueryBuilder query = default)
        {
            enableBitMapsBlock = null;
            if (count == 0) { batchesPtr = null; batchCount = 0; compArraysBlock = null; return; }
            batchCount = count;
            int reqCount = requiredIds?.Length ?? 0;
            batchesPtr = (EntityBatchData*)Marshal.AllocHGlobal(CheckedBytes(count, sizeof(EntityBatchData)));
            compArraysBlock = null;
            try
            {
                Unsafe.InitBlockUnaligned(batchesPtr, 0, (uint)CheckedBytes(count, sizeof(EntityBatchData)));
                compArraysBlock = ChunkJobScheduler.AllocateFlatBlock(count, reqCount);
                ChunkJobScheduler.FillEntityBatches(batchesPtr, chunks.AsSpan(0, count), query, requiredIds,
                    reqCount, compArraysBlock, enableBitMapsBlock: null, enableBitmapCount: 0, enableBitmapStride: 0);
            }
            catch
            {
                for (int i = 0; i < count; i++) ChunkJobScheduler.FreeNativeFilter(batchesPtr[i].filter);
                if (compArraysBlock != null) Marshal.FreeHGlobal((IntPtr)compArraysBlock);
                Marshal.FreeHGlobal((IntPtr)batchesPtr);
                batchesPtr = null;
                batchCount = 0;
                throw;
            }
        }

        /// <summary>收集匹配 chunk 并（可选）构建托管 payload。
        /// `chunkArray` 必须是本次调度的独立快照：`s_chunkBuffer` 是 [ThreadStatic] 复用缓冲，
        /// 下一次收集会原地覆盖它的前 count 项，job 就会遍历到别的查询的 chunk。</summary>
        internal static void CollectAndBuildManaged(EntityManager em, QueryBuilder query, bool fillBitmaps, bool hasEnabledFilter,
            out ChunkJobData* ptr, out Chunk[] chunkArray, out int chunkCount, out Archetype[] archetypes,
            bool buildPayload = true)
        {
            (s_archetypeBuffer ??= new()).Clear();
            int count = CollectMatchingChunks(em, query, s_archetypeBuffer);
            chunkCount = count;
            if (count == 0) { ptr = null; chunkArray = Array.Empty<Chunk>(); archetypes = Array.Empty<Archetype>(); return; }

            chunkArray = new Chunk[count];
            Array.Copy(s_chunkBuffer, chunkArray, count);

            // 只需要 Chunk[] 的调用方（托管回退直接遍历 Chunk 对象）不应构建 payload：
            // 那份 ChunkJobData 表 + 每 chunk 的位图块是 HGlobal，构建了又没人释放就是每调度泄漏。
            ptr = buildPayload
                ? BuildManagedPayload(chunkArray, count, fillBitmaps: hasEnabledFilter && fillBitmaps, out _)
                : null;
            archetypes = s_archetypeBuffer.ToArray();
        }

        // 仅测试用：生产调度走 ChunkJobScheduler 的缓存构建（见类注释）。
        internal static void CollectAndBuildNative(EntityManager em, QueryBuilder query, int[]? requiredIds,
            out ChunkJobData* ptr, out int chunkCount, out Archetype[] archetypes)
        {
            (s_archetypeBuffer ??= new()).Clear();
            chunkCount = CollectMatchingChunks(em, query, s_archetypeBuffer);
            if (chunkCount == 0) { ptr = null; archetypes = Array.Empty<Archetype>(); return; }
            ptr = BuildNativePayload(s_chunkBuffer, chunkCount, requiredIds, gcHandles: null, query: query);
            archetypes = s_archetypeBuffer.ToArray();
        }

        // 仅测试用：生产调度走 ChunkJobScheduler 的缓存构建（见类注释）。
        internal static void CollectAndBuildEntityBatch(EntityManager em, QueryBuilder query, int[]? requiredIds,
            out EntityBatchData* ptr, out int batchCount, out Archetype[] archetypes)
        {
            (s_archetypeBuffer ??= new()).Clear();
            int chunkCount = CollectMatchingChunks(em, query, s_archetypeBuffer);
            if (chunkCount == 0) { ptr = null; batchCount = 0; archetypes = Array.Empty<Archetype>(); return; }
            BuildEntityBatchPayload(s_chunkBuffer, chunkCount, requiredIds, out ptr, out batchCount, out _, out _, query);
            archetypes = s_archetypeBuffer.ToArray();
        }

    }
}
