using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        private readonly Dictionary<int, HashSet<Entity>> _addedEntitiesByType = new();
        private readonly Dictionary<int, HashSet<Entity>> _removedEntitiesByType = new();

        internal void RecordEntityCreated(Entity entity, Archetype archetype)
        {
            var types = archetype.Types;
            for (int i = 0; i < types.Length; i++)
                RecordComponentAdded(entity, types[i]);
        }

        internal void RecordComponentAdded(Entity entity, ComponentType type)
        {
            if (type.IsShared || type.IsRelation) return;
            if (_removedEntitiesByType.TryGetValue(type.Id, out var removed))
                removed.Remove(entity);
            if (!_addedEntitiesByType.TryGetValue(type.Id, out var added))
            {
                added = new HashSet<Entity>();
                _addedEntitiesByType.Add(type.Id, added);
            }
            added.Add(entity);
        }

        internal void RecordComponentRemoved(Entity entity, ComponentType type)
        {
            if (type.IsShared || type.IsRelation) return;
            if (_addedEntitiesByType.TryGetValue(type.Id, out var added))
                added.Remove(entity);
            if (!_removedEntitiesByType.TryGetValue(type.Id, out var removed))
            {
                removed = new HashSet<Entity>();
                _removedEntitiesByType.Add(type.Id, removed);
            }
            removed.Add(entity);
        }

        internal void ClearComponentEvents()
        {
            foreach (var pair in _addedEntitiesByType) pair.Value.Clear();
            foreach (var pair in _removedEntitiesByType) pair.Value.Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasEvent(Dictionary<int, HashSet<Entity>> events, int typeId, Entity entity)
            => events.TryGetValue(typeId, out var set) && set.Contains(entity);

        internal ulong ComponentEventWord(Chunk chunk, int wordIndex, ComponentType[] added, ComponentType[] removed)
        {
            int wordStart = wordIndex << 6;
            int validBits = System.Math.Min(64, chunk.EntityCount - wordStart);
            ulong result = 0;
            for (int bit = 0; bit < validBits; bit++)
            {
                Entity entity = chunk.GetEntity(wordStart + bit);
                bool matches = true;
                for (int i = 0; i < added.Length; i++)
                {
                    if (HasEvent(_addedEntitiesByType, added[i].Id, entity)) continue;
                    matches = false;
                    break;
                }
                if (matches)
                {
                    for (int i = 0; i < removed.Length; i++)
                    {
                        if (HasEvent(_removedEntitiesByType, removed[i].Id, entity)) continue;
                        matches = false;
                        break;
                    }
                }
                if (matches) result |= 1UL << bit;
            }
            return result;
        }
    }
}
