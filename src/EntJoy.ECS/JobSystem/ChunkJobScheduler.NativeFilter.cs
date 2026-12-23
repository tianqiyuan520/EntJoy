using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobScheduler
    {
        // A table owns its rows and all of their metadata in one aligned allocation.
        // The same traversal computes the size and fills the slices.
        private struct PayloadLayout
        {
            public readonly byte* Buffer;
            public long Size;

            public PayloadLayout(byte* buffer) => Buffer = buffer;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public T* Take<T>(int count) where T : unmanaged
            {
                if (count == 0) return null;
                long start = ManagedValueLayout.Align(Size, ManagedValueLayout.AlignmentOf<T>());
                Size = checked(start + (long)count * sizeof(T));
                return Buffer == null ? null : (T*)(Buffer + start);
            }
        }

        internal static ChunkJobData* BuildNativePayload(ReadOnlySpan<Chunk> chunks, QueryBuilder query,
            ReadOnlySpan<int> required, bool includeComponentSizes = false)
        {
            if (chunks.IsEmpty) return null;
            var layout = new PayloadLayout();
            WriteChunkRows(ref layout, chunks, query, required, includeComponentSizes);
            byte* buffer = (byte*)Marshal.AllocHGlobal(checked((nint)layout.Size));
            try
            {
                layout = new PayloadLayout(buffer);
                return WriteChunkRows(ref layout, chunks, query, required, includeComponentSizes);
            }
            catch
            {
                Marshal.FreeHGlobal((IntPtr)buffer);
                throw;
            }
        }

        private static ChunkJobData* WriteChunkRows(ref PayloadLayout layout, ReadOnlySpan<Chunk> chunks,
            QueryBuilder query, ReadOnlySpan<int> required, bool includeComponentSizes)
        {
            var rows = layout.Take<ChunkJobData>(chunks.Length);
            for (int i = 0; i < chunks.Length; i++)
            {
                var chunk = chunks[i];
                var archetype = chunk.Archetype;
                int columns = chunk.ComponentCount;
                int sharedCount = 0;
                if (chunk.HasSharedValues)
                    foreach (var type in archetype.Types)
                        if (type.IsShared && !type.IsManagedShared)
                            sharedCount++;

                var arrays = (void**)layout.Take<nint>(columns);
                var bitmaps = (void**)layout.Take<nint>(columns);
                var ids = layout.Take<int>(columns);
                var sizes = layout.Take<int>(includeComponentSizes ? columns : 0);
                var requiredArrays = (void**)layout.Take<nint>(required.Length);
                var requiredBitmaps = (void**)layout.Take<nint>(required.Length);
                var requiredIndices = layout.Take<int>(required.Length);
                var shared = (void**)layout.Take<nint>(sharedCount);
                var filter = WriteFilter(ref layout, chunk, query);
                if (rows == null) continue;

                int sharedIndex = 0;
                for (int c = 0; c < columns; c++)
                {
                    var type = archetype.Types[c];
                    arrays[c] = (void*)chunk.GetComponentArrayPointer(c);
                    bitmaps[c] = chunk.GetEnableBitMapPointer(c);
                    ids[c] = type.Id;
                    if (sizes != null) sizes[c] = type.Size;
                    if (shared != null && type.IsShared && !type.IsManagedShared)
                        shared[sharedIndex++] = (void*)chunk.GetSharedValuePointer(c);
                }
                for (int r = 0; r < required.Length; r++)
                {
                    int column = GetRequiredColumn(archetype, required[r]);
                    requiredArrays[r] = arrays[column];
                    requiredBitmaps[r] = bitmaps[column];
                    requiredIndices[r] = column;
                }

                rows[i] = new ChunkJobData
                {
                    entityArray = (void*)chunk.GetEntityPointer(),
                    entityCount = chunk.EntityCount,
                    componentCount = columns,
                    componentArrays = arrays,
                    componentSizes = sizes,
                    componentTypeIndices = ids,
                    enableBitMaps = bitmaps,
                    requiredComponentCount = required.Length,
                    requiredComponentArrays = requiredArrays,
                    requiredEnableBitMaps = requiredBitmaps,
                    requiredColumnIndices = requiredIndices,
                    sharedValueCount = sharedCount,
                    sharedValuePtrs = shared,
                    changedColumnMask = chunk.GetChangedColumnMaskPointer(),
                    filter = filter
                };
            }
            return rows;
        }

        internal static EntityBatchData* BuildEntityBatchPayload(ReadOnlySpan<Chunk> chunks,
            QueryBuilder query, ReadOnlySpan<int> required)
        {
            if (chunks.IsEmpty) return null;
            var layout = new PayloadLayout();
            WriteEntityBatchRows(ref layout, chunks, query, required);
            byte* buffer = (byte*)Marshal.AllocHGlobal(checked((nint)layout.Size));
            try
            {
                layout = new PayloadLayout(buffer);
                return WriteEntityBatchRows(ref layout, chunks, query, required);
            }
            catch
            {
                Marshal.FreeHGlobal((IntPtr)buffer);
                throw;
            }
        }

        private static EntityBatchData* WriteEntityBatchRows(ref PayloadLayout layout, ReadOnlySpan<Chunk> chunks,
            QueryBuilder query, ReadOnlySpan<int> required)
        {
            var rows = layout.Take<EntityBatchData>(chunks.Length);
            int enabledCount = query.AllEnabled is { Length: > 0 } ? required.Length : 0;
            for (int i = 0; i < chunks.Length; i++)
            {
                var chunk = chunks[i];
                var arrays = (void**)layout.Take<nint>(required.Length);
                var bitmaps = (void**)layout.Take<nint>(required.Length);
                var indices = layout.Take<int>(required.Length);
                var filter = WriteFilter(ref layout, chunk, query);
                if (rows == null) continue;

                for (int r = 0; r < required.Length; r++)
                {
                    int column = GetRequiredColumn(chunk.Archetype, required[r]);
                    arrays[r] = (void*)chunk.GetComponentArrayPointer(column);
                    bitmaps[r] = chunk.GetEnableBitMapPointer(column);
                    indices[r] = column;
                }
                rows[i] = new EntityBatchData
                {
                    componentArrays = arrays,
                    enableBitMaps = bitmaps,
                    enableBitmapCount = enabledCount,
                    entityCount = chunk.EntityCount,
                    filter = filter,
                    changedColumnMask = chunk.GetChangedColumnMaskPointer(),
                    requiredColumnIndices = indices
                };
            }
            return rows;
        }

        private static EntityFilterData WriteFilter(ref PayloadLayout layout, Chunk chunk, QueryBuilder query)
        {
            bool structural = query.HasStructuralEventFilter;
            int words = query.HasRelationshipFilter || structural ? ChunkEnabledMask.GetWordCount(chunk.EntityCount) : 0;
            var filter = new EntityFilterData
            {
                relationshipBits = layout.Take<ulong>(words),
                enabledCount = structural ? 0 : query.AllEnabled?.Length ?? 0
            };
            filter.enabledBitMaps = (void**)layout.Take<nint>(filter.enabledCount);
            if (filter.relationshipBits != null)
            {
                var bits = new Span<ulong>(filter.relationshipBits, words);
                ComputeChunkMask(chunk, structural ? query.AllEnabled : null, query, bits).Bits.CopyTo(bits);
                chunk.Archetype.Owner.CheckRelationshipPreparation("job-filter-bits");
            }
            if (filter.enabledBitMaps != null)
            {
                for (int i = 0; i < filter.enabledCount; i++)
                {
                    int column = chunk.Archetype.GetComponentTypeIndex(query.AllEnabled[i]);
                    if (column < 0)
                        throw new InvalidOperationException("Enabled query component is missing from its candidate Chunk.");
                    filter.enabledBitMaps[i] = chunk.GetEnableBitMapPointer(column);
                }
                chunk.Archetype.Owner.CheckRelationshipPreparation("job-filter-enabled");
            }
            return filter;
        }

        private static int GetRequiredColumn(Archetype archetype, int componentTypeId)
        {
            for (int c = 0; c < archetype.ComponentCount; c++)
                if (archetype.Types[c].Id == componentTypeId)
                    return c;

            string name = ComponentTypeManager.GetComponentType(componentTypeId).Type.Name;
            throw new ArgumentException(
                $"Chunk job requires component '{name}', but a matched archetype does not contain it. " +
                $"Add '{name}' to the job query so every matched archetype carries the column.");
        }

        private static ChunkJobData* BuildManagedPayload(ReadOnlySpan<Chunk> chunks)
        {
            if (chunks.IsEmpty) return null;
            var rows = (ChunkJobData*)Marshal.AllocHGlobal(checked((nint)((long)chunks.Length * sizeof(ChunkJobData))));
            for (int i = 0; i < chunks.Length; i++)
            {
                rows[i] = new ChunkJobData
                {
                    entityCount = chunks[i].EntityCount,
                    componentCount = chunks[i].ComponentCount,
                    chunkHandle = (IntPtr)i
                };
            }
            return rows;
        }
    }
}
