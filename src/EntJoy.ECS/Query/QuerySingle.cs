using System;
using System.ComponentModel;

namespace EntJoy.ECS
{
    /// <summary>QuerySelection.Single/TrySingle 的共用游标实现，完整应用查询规则与实体过滤。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class QuerySingleHelper
    {
        public static bool TrySingle(EntityManager entityManager, QueryBuilder builder, out Entity entity, out int matchCount)
        {
            if (entityManager == null) throw new ArgumentNullException(nameof(entityManager));
            entity = default;
            matchCount = 0;
            var query = entityManager.GetArchetypeQuery(builder);
            var lease = entityManager.EnterQueryIteration();
            ChunkIterationState state;
            try
            {
                state = new ChunkIterationState(
                    new QueryTraversalCursor(query, builder, Array.Empty<ComponentType>()), lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            try
            {
                while (state.TryMoveNext())
                {
                    var cursor = state.Cursor;
                    int count = cursor.RangeEnd - cursor.Slot;
                    if (count <= 0) continue;
                    if ((long)matchCount + count > 1)
                    {
                        matchCount = 2;
                        return false;
                    }
                    entity = cursor.Chunk.GetEntity(cursor.Slot);
                    matchCount += count;
                }
                return matchCount == 1;
            }
            finally
            {
                state.Dispose();
            }
        }
    }
}
