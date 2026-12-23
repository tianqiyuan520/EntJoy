using System;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    internal interface IMultiComponentTupleReader<TValues> where TValues : struct
    {
        void Prepare(Chunk chunk, ReadOnlySpan<int> columns);
        TValues Read(int slot);
    }

    public sealed unsafe partial class EntityQuery
    {
        private static void ValidateTupleComponentTypes(ReadOnlySpan<ComponentType> types)
        {
            for (int i = 0; i < types.Length; i++)
                for (int j = i + 1; j < types.Length; j++)
                    if (types[i].Id == types[j].Id)
                        throw new ArgumentException("Multi-component access requires distinct component types.");
            for (int i = 0; i < types.Length; i++)
                if (types[i].IsShared)
                    throw new NotSupportedException($"Shared component '{types[i].Type.FullName}' has no per-entity value.");
        }

        private static bool TryResolveColumns(Archetype archetype, ReadOnlySpan<ComponentType> types, Span<int> columns)
        {
            for (int i = 0; i < types.Length; i++)
                if (!archetype.TryGetComponentTypeIndex(types[i], out columns[i])) return false;
            return true;
        }

        private NativeArray<TValues> ToComponentTupleArrayCore<TValues, TReader>(Allocator allocator,
            ReadOnlySpan<ComponentType> types, TReader reader)
            where TValues : unmanaged
            where TReader : struct, IMultiComponentTupleReader<TValues>
        {
            EnsureUpToDate();
            ValidateTupleComponentTypes(types);
            Span<int> columns = stackalloc int[types.Length];
            Span<ulong> stackScratch = stackalloc ulong[64];
            int total = 0;
            foreach (var chunk in _chunks)
            {
                if (!TryResolveColumns(chunk.Archetype, types, columns)) continue;
                total = checked(total + CountMask(ComputeChunkMask(chunk, stackScratch)));
            }
            var result = new NativeArray<TValues>(total, allocator);
            int destination = 0;
            foreach (var chunk in _chunks)
            {
                if (!TryResolveColumns(chunk.Archetype, types, columns)) continue;
                reader.Prepare(chunk, columns);
                var mask = ComputeChunkMask(chunk, stackScratch);
                int next = 0;
                while (mask.TryGetNextRange(ref next, out int start, out int end))
                    for (int slot = start; slot < end; slot++)
                        result[destination++] = reader.Read(slot);
            }
            return result;
        }

        private int SetComponentsCore<TValues, TWriter>(ReadOnlySpan<TValues> values, TWriter writer,
            ReadOnlySpan<ComponentType> types)
            where TValues : struct
            where TWriter : struct, IMultiComponentWriter<TValues>
        {
            using var entities = ToEntityArray(Allocator.Temp);
            return EntityManager.SetComponentsHeterogeneousCore(entities.AsSpan(), values, writer, types);
        }
    }
}
