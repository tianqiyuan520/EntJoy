using System;
using System.Collections.Generic;

namespace EntJoy.ECS.JobSystem
{
    public static unsafe partial class ChunkJobCollector
    {
        internal static void ValidateJobQuery(QueryBuilder query, bool nativeRaw = false)
        {
            if (query.HasRelationshipFilter && (query.RelationshipFilterType.Size < sizeof(RelationSlot)
                || !query.RelationshipFilterType.IsRelation))
                throw new ArgumentException("A relationship query requires a registered relationship type.", nameof(query));
        }

        internal static List<Chunk> CollectMatchingChunks(EntityManager entityManager, QueryBuilder query,
            out Archetype[] matchingArchetypes)
        {
            ValidateJobQuery(query);
            var archetypes = entityManager.GetArchetypeQuery(query).MatchingArchetypesSnapshot;
            var chunks = new List<Chunk>();
            for (int i = 0; i < archetypes.Length; i++)
            {
                var archetype = archetypes[i];
                foreach (var chunk in archetype.ChunkSpan)
                    if (entityManager.MatchesChunk(query, chunk))
                        chunks.Add(chunk);
            }
            matchingArchetypes = archetypes;
            return chunks;
        }
    }
}
