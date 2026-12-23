using System;

namespace EntJoy.ECS
{
    internal static unsafe class QueryFilterMask
    {
        /// <summary>Combines enabled bitmaps and relationship target matches for one Chunk.</summary>
        internal static ChunkEnabledMask Compute(Chunk chunk, ComponentType[] enabledTypes,
            QueryBuilder query, Span<ulong> scratch)
        {
            // 无过滤时返回"整块参与"，不返回 default——否则"无过滤"和"空块"都表现为长度 0。
            bool hasEvents = query.HasStructuralEventFilter;
            bool hasDisabled = query.Disabled is { Length: > 0 };
            if ((enabledTypes == null || enabledTypes.Length == 0) && !query.HasRelationshipFilter
                && !hasEvents && !hasDisabled)
                return ChunkEnabledMask.All(chunk.EntityCount);

            var archetype = chunk.Archetype;
            int entityCount = chunk.EntityCount;
            int wordCount = ChunkEnabledMask.GetWordCount(entityCount);
            var combined = scratch.Slice(0, wordCount);
            combined.Fill(ulong.MaxValue);

            for (int i = 0; i < (enabledTypes?.Length ?? 0); i++)
            {
                int column = archetype.GetComponentTypeIndex(enabledTypes[i]);
                if (column < 0) { combined.Clear(); break; }
                ulong* bitmap = chunk.GetEnableBitMapPointer(column);
                if (bitmap == null) continue;
                for (int word = 0; word < wordCount; word++) combined[word] &= bitmap[word];
            }

            if (hasDisabled)
            {
                var disabled = query.Disabled;
                for (int i = 0; i < disabled.Length; i++)
                {
                    int column = archetype.GetComponentTypeIndex(disabled[i]);
                    if (column < 0) { combined.Clear(); break; }
                    ulong* bitmap = chunk.GetEnableBitMapPointer(column);
                    if (bitmap == null) continue;
                    for (int word = 0; word < wordCount; word++) combined[word] &= ~bitmap[word];
                }
            }

            if (hasEvents)
            {
                var added = query.Added ?? Array.Empty<ComponentType>();
                var removed = query.Removed ?? Array.Empty<ComponentType>();
                for (int word = 0; word < wordCount; word++)
                    combined[word] &= archetype.Owner.ComponentEventWord(chunk, word, added, removed);
            }

            if (query.HasRelationshipFilter)
            {
                var manager = archetype.Owner;
                manager.CheckDisposed();
                archetype.CheckReadable();
                if (!manager.IsRelationshipTargetAlive(query.RelationshipFilterTarget))
                {
                    combined.Clear();
                }
                else
                {
                    var relationType = query.RelationshipFilterType;
                    bool listRelation = relationType.IsMultiRelation && relationType.MultiRelationMaxSlots == 0;
                    nint relationBase = 0;
                    if (!listRelation)
                    {
                        int relationColumn = archetype.GetComponentTypeIndex(relationType);
                        if (relationColumn < 0) combined.Clear();
                        else relationBase = chunk.MemoryBlock + archetype.GetChunkOffsetsNative()[relationColumn];
                    }

                    for (int word = 0; word < wordCount; word++)
                    {
                        int wordStart = word << 6;
                        int validBits = Math.Min(64, entityCount - wordStart);
                        combined[word] &= RelationshipMatchMask.Compute(manager, chunk, relationBase,
                            wordStart, validBits, combined[word], relationType, query.RelationshipFilterTarget);
                    }
                }
            }

            if (wordCount > 0 && (entityCount & 63) != 0)
                combined[wordCount - 1] &= (1UL << (entityCount & 63)) - 1;
            return new ChunkEnabledMask(combined, entityCount);
        }
    }
}
