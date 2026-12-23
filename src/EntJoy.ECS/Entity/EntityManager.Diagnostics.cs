using System.Collections.Generic;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 内存分析

        /// <summary>
        /// 生成内存分析报告（纯观测快照）：原生分配/释放/泄漏、Chunk 数、碎片率、slab 占用。
        /// </summary>
        public MemoryReport GetMemoryReport(float thinThresholdPercent = 30f)
        {
            var alloc = PersistentAllocator.GetStats();
            var report = new MemoryReport
            {
                NativeAllocs = alloc.Allocs,
                NativeFrees = alloc.Frees,
                NativeHits = alloc.Hits,
                NativeMisses = alloc.Misses,
                NativeForeign = alloc.Foreign,
                LeakedContainers = DisposeSentinel.LeakedCount,
                TotalEntityCount = LiveEntityCount,
                Archetypes = new List<ArchetypeMemoryInfo>(),
            };

            for (int i = 0; i < archetypeCount; i++)
            {
                var arch = allArchetypes[i];
                if (arch == null) continue;
                report.TotalChunkCount += arch.ChunkCount;
                report.TotalSlabBytes += arch.SlabBytes;
                report.ThinChunkCount += CountThinChunks(arch, thinThresholdPercent);
                report.Archetypes.Add(DescribeArchetype(arch));
            }
            return report;
        }

        // 瘦块（利用率低于阈值）是碎片信号，空块不算。
        private static int CountThinChunks(Archetype arch, float thinThresholdPercent)
        {
            int thin = 0;
            foreach (var chunk in arch.ChunkListInternal)
                if (chunk.EntityCount > 0 && chunk.EntityCount * 100f < chunk.Capacity * thinThresholdPercent) thin++;
            return thin;
        }

        private static ArchetypeMemoryInfo DescribeArchetype(Archetype arch)
        {
            var names = new string[arch.ComponentCount];
            for (int c = 0; c < arch.ComponentCount; c++)
                names[c] = arch.Types[c].Type.Name;
            return new ArchetypeMemoryInfo
            {
                TypeSignature = string.Join(", ", names),
                ChunkCount = arch.ChunkCount,
                EntityCount = arch.EntityCount,
                Capacity = arch.ChunkCount > 0 ? arch.ChunkListInternal[0].Capacity : 0,
                SlabCount = arch.SlabCount,
                SlabBytes = arch.SlabBytes,
            };
        }
    }
}
