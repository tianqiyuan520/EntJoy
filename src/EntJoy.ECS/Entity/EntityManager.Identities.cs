using System;
using System.Collections.Generic;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        private record struct EntityIdCursor(int Limit, int GapIndex = 0, int NextGapId = 0);
        private readonly record struct EntityIdGap(int Start, int End);

        private EntityIdCursor _idCursor;
        private EntityIdGap[] _snapshotIdGaps = Array.Empty<EntityIdGap>();
        private Dictionary<int, uint>? _priorEntityVersions;

        private Entity AllocateEntityId()
        {
            var cursor = _idCursor;
            int recycled = _recycleCount;
            var entity = ReserveEntityId(ref cursor, ref recycled);
            _entityLocations.Ensure(entity.Id);
            _idCursor = cursor;
            _recycleCount = recycled;
            return entity;
        }

        // Selection advances a local cursor so clone preparation can reserve multiple IDs before publishing.
        private Entity ReserveEntityId(ref EntityIdCursor cursor, ref int recycled)
        {
            while (recycled > 0)
            {
                var entity = _recycleStack[--recycled];
                uint highest = unchecked((uint)entity.Version);
                if (_priorEntityVersions?.TryGetValue(entity.Id, out uint prior) == true)
                    highest = Math.Max(highest, prior);
                if (highest < uint.MaxValue)
                    return new Entity { Id = entity.Id, Version = unchecked((int)(highest + 1)) };
            }

            while (true)
            {
                int id;
                if (cursor.Limit < int.MaxValue)
                {
                    id = cursor.Limit++;
                }
                else
                {
                    if (cursor.GapIndex >= _snapshotIdGaps.Length)
                        throw new InvalidOperationException("Entity ID space exhausted.");
                    var gap = _snapshotIdGaps[cursor.GapIndex];
                    id = Math.Max(gap.Start, cursor.NextGapId);
                    cursor.NextGapId = id + 1;
                    if (cursor.NextGapId == gap.End) cursor.GapIndex++;
                }

                if (_priorEntityVersions == null || !_priorEntityVersions.TryGetValue(id, out uint prior))
                    return new Entity { Id = id };
                if (prior < uint.MaxValue)
                    return new Entity { Id = id, Version = unchecked((int)(prior + 1)) };
            }
        }

        private static EntityIdGap[] GetSnapshotIdGaps(HashSet<int> occupied, int limit)
        {
            if (occupied.Count == limit) return Array.Empty<EntityIdGap>();
            var ordered = new int[occupied.Count];
            occupied.CopyTo(ordered);
            Array.Sort(ordered);
            var gaps = new List<EntityIdGap>();
            int next = 0;
            foreach (int id in ordered)
            {
                if (next < id) gaps.Add(new(next, id));
                next = id + 1;
            }
            return gaps.ToArray();
        }

        private Dictionary<int, uint>? CapturePriorEntityVersions()
        {
            if (_idCursor.Limit == 0 && _priorEntityVersions == null) return null;
            var versions = _priorEntityVersions == null
                ? new Dictionary<int, uint>()
                : new Dictionary<int, uint>(_priorEntityVersions);
            _entityLocations.CollectIssuedVersions(versions);
            return versions;
        }
    }
}
