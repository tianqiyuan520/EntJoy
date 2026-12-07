using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        private int _relationChangeDepth;
        private List<RelationNotification> _relationNotifications;
        private long _relationshipVersion;
        public long RelationshipVersion => _relationshipVersion;


        private readonly struct RelationNotification
        {
            public readonly Entity Entity;
            public readonly int TypeId;
            public readonly ObserverEvents Event;
            public readonly byte[] Value;
            public readonly Entity[] Batch;
            public readonly object[] ManagedValues;

            public RelationNotification(Entity entity, int typeId, ObserverEvents kind, byte[] value,
                Entity[] batch = null, object[] managedValues = null)
            {
                Entity = entity;
                TypeId = typeId;
                Event = kind;
                Value = value;
                Batch = batch;
                ManagedValues = managedValues;
            }
        }

        private readonly struct RelationChangeScope : IDisposable
        {
            private readonly EntityManager _manager;
            public RelationChangeScope(EntityManager manager)
            {
                _manager = manager;
                manager._relationChangeDepth++;
            }
            public void Dispose() => _manager?.EndRelationChanges();
        }

        private RelationChangeScope BeginRelationChanges() => new(this);

        private void CompleteRelationWriteJobs(Entity source, ComponentType type)
        {
            if (!type.IsMultiRelation && !type.IsExclusiveTarget && IsAlive(source)
                && GetEntityInfoRef(source.Id).Archetype.Has(type.Type))
                CompleteEntityJobs(source);
            else
                CompleteActiveJobs();
        }

        // 按事件类型取该组件注册的观察者列表。
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static List<IComponentObserver> SelectObservers(in ObserverRegistry registry, ObserverEvents kind)
            => kind switch
            {
                ObserverEvents.Added => registry.Added,
                ObserverEvents.Set => registry.Set,
                ObserverEvents.Removed => registry.Removed,
                _ => registry.Destroyed
            };

        private RelationNotification CaptureRelationNotification(Entity entity, ComponentType type,
            ObserverEvents kind, void* value)
        {
            if (_observerCount == 0 || _observers == null || kind == ObserverEvents.None
                || !_observers.TryGetValue(type.Id, out var registry)) return default;
            var observers = SelectObservers(registry, kind);
            if (observers.Count == 0) return default;
            _relationNotifications ??= new List<RelationNotification>();
            _relationNotifications.EnsureCapacity(_relationNotifications.Count + 2);
            var bytes = new byte[type.Size];
            Marshal.Copy((IntPtr)value, bytes, 0, bytes.Length);
            return new RelationNotification(entity, type.Id, kind, bytes);
        }

        private void CommitRelationNotification(in RelationNotification notification)
        {
            if (notification.Value != null || notification.ManagedValues != null)
            {
                _relationNotifications ??= new List<RelationNotification>();
                _relationNotifications.Add(notification);
            }
        }

        private void EndRelationChanges()
        {
            if (--_relationChangeDepth != 0 || _relationNotifications == null) return;
            var notifications = _relationNotifications;
            _relationNotifications = null;
            try
            {
                foreach (var notification in notifications)
                {
                    if (_observers == null || !_observers.TryGetValue(notification.TypeId, out var registry)) continue;
                    var observers = SelectObservers(registry, notification.Event);
                    Entity entity = notification.Entity;
                    if (notification.ManagedValues != null)
                    {
                        var managedObservers = SelectManagedObservers(registry, notification.Event);
                        fixed (Entity* batch = notification.Batch)
                        {
                            Entity* items = batch != null ? batch : &entity;
                            int count = notification.Batch?.Length ?? 1;
                            if (notification.Event == ObserverEvents.Added || notification.Event == ObserverEvents.Set)
                                DispatchManagedAdded(managedObservers, items, notification.ManagedValues, count);
                            else
                                DispatchManagedRemoved(managedObservers, items, notification.ManagedValues, count);
                        }
                        continue;
                    }
                    fixed (Entity* batch = notification.Batch)
                    fixed (byte* value = notification.Value)
                    {
                        Entity* items = batch != null ? batch : &entity;
                        int count = notification.Batch?.Length ?? 1;
                        if (notification.Event == ObserverEvents.Added || notification.Event == ObserverEvents.Set)
                            DispatchAdded(observers, items, value, count);
                        else
                            DispatchRemoved(observers, items, value, count);
                    }
                }
            }
            finally
            {
                notifications.Clear();
                _relationNotifications ??= notifications;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static List<IManagedSharedObserver> SelectManagedObservers(in ObserverRegistry registry, ObserverEvents kind)
            => kind switch
            {
                ObserverEvents.Added => registry.ManagedAdded,
                ObserverEvents.Set => registry.ManagedSet,
                ObserverEvents.Removed => registry.ManagedRemoved,
                _ => registry.ManagedDestroyed
            };

        private byte* GetRelationValue(Entity source, ComponentType type)
        {
            ref var info = ref GetEntityInfoRef(source.Id);
            int index = info.Archetype.GetComponentTypeIndex(type);
            return (byte*)info.Archetype.ChunkListInternal[info.ChunkIndex].GetComponentArrayPointer(index)
                + info.SlotInChunk * type.Size;
        }

        private void ValidateRelationshipEntity(Entity entity, ComponentType type, string role)
        {
            if (!IsAlive(entity))
                throw new InvalidOperationException($"Relation '{type.Type}' {role}=({entity.Id}, v{entity.Version}) is invalid, destroyed or stale.");
        }

        private void ValidateRelationTarget(Entity source, ComponentType type, in RelationSlot target)
        {
            if (!target.IsValid)
            {
                if (!target.Matches(RelationSlot.Default))
                    throw new InvalidOperationException($"Relation '{type.Type}' requires a live target or RelationSlot.Default.");
                return;
            }
            ValidateRelationshipEntity(target.ToEntity(), type, "target");
            if (!type.IsHierarchy) return;
            _relVisited.Clear();
            Entity current = target.ToEntity();
            while (IsAlive(current))
            {
                if (current.Id == source.Id || !_relVisited.Add(current.Id))
                    throw new InvalidOperationException($"Relation '{type.Type}' from ({source.Id}, v{source.Version}) to {target} would form a cycle.");
                if (!GetEntityInfoRef(current.Id).Archetype.Has(type.Type)) break;
                var next = Unsafe.ReadUnaligned<RelationSlot>(GetRelationValue(current, type));
                if (!next.IsValid) break;
                current = next.ToEntity();
            }
        }

        // A prepared chunk may move within the list during swap-pop; its native address stays stable.
        private static bool HasSharedColumns(Archetype archetype) => archetype.HasSharedColumns;



        // 同时给出地址与块下标：地址是稳定身份，下标让落盘时直接命中，省掉按地址回扫块表。
        private PreparedChunk PrepareRelationSlot(Archetype target, Entity source, nint excluded = 0)
        {
            var location = GetEntityInfoRef(source.Id);
            var sourceArch = location.Archetype;
            if (HasSharedColumns(target))
            {
                var sourceChunk = sourceArch.ChunkListInternal[location.ChunkIndex];
                var set = new bool[target.ComponentCount];
                var indices = new int[target.ComponentCount];
                var values = new object[target.ComponentCount];
                for (int c = 0; c < target.ComponentCount; c++)
                {
                    var type = target.Types[c];
                    if (!type.IsShared || !sourceArch.Has(type.Type)) continue;
                    set[c] = true;
                    int from = sourceArch.GetComponentTypeIndex(type);
                    if (type.IsManagedShared) indices[c] = sourceChunk.GetSharedValueIndex(from);
                    else values[c] = ReadBlittableSharedBoxed(sourceChunk, from, type.Type);
                }
                int index = FindExistingChunkForShared(target, set, indices, values, excluded: excluded);
                if (index < 0)
                {
                    index = target.CreateChunk();
                    var chunk = target.ChunkListInternal[index];
                    for (int c = 0; c < target.ComponentCount; c++)
                        if (set[c])
                        {
                            int from = sourceArch.GetComponentTypeIndex(target.Types[c]);
                            Buffer.MemoryCopy((void*)sourceChunk.GetSharedValuePointer(from), (void*)chunk.GetSharedValuePointer(c), target.Types[c].Size, target.Types[c].Size);
                        }
                }
                return new PreparedChunk(target.ChunkListInternal[index].MemoryBlock, index);
            }
            var chunks = target.ChunkListInternal;
            for (int i = chunks.Count - 1; i >= 0; i--)
                if (chunks[i].MemoryBlock != excluded && chunks[i].EntityCount < chunks[i].Capacity)
                    return new PreparedChunk(chunks[i].MemoryBlock, i);
            int created = target.CreateChunk();
            return new PreparedChunk(chunks[created].MemoryBlock, created);
        }

        private void AddToPreparedChunk(Archetype target, Entity entity, PreparedChunk prepared,
            out int chunkIndex, out int slot)
        {
            if (!prepared.IsValid && HasSharedColumns(target)) prepared = PrepareRelationSlot(target, entity);
            if (!prepared.IsValid) { target.AddEntity(entity, out chunkIndex, out slot); return; }
            var chunks = target.ChunkListInternal;
            // 地址才是稳定身份（块会在列表里 swap-pop），所以先验证下标仍指向同一个块，对不上才回扫。
            if ((uint)prepared.Index < (uint)chunks.Count && chunks[prepared.Index].MemoryBlock == prepared.Pointer)
            {
                chunkIndex = prepared.Index;
                slot = chunks[chunkIndex].EntityCount;
                target.AddEntityToChunk(entity, chunkIndex);
                return;
            }
            for (int offset = 0; offset < chunks.Count; offset++)
            {
                int i = chunks.Count - 1 - offset;
                if (chunks[i].MemoryBlock != prepared.Pointer) continue;
                chunkIndex = i;
                slot = chunks[i].EntityCount;
                target.AddEntityToChunk(entity, i);
                return;
            }
            throw new InvalidOperationException("Prepared relationship storage is no longer available.");
        }

        private void SetSingleRelationCore(Entity source, ComponentType type, byte* value, int size)
        {
            ValidateRelationshipEntity(source, type, "source");
            if (type.IsMultiRelation)
                throw new InvalidOperationException($"Use the multi-relationship API for '{type.Type}'.");
            if (value == null || size != type.Size)
                throw new ArgumentException($"Relation '{type.Type}' requires its complete {type.Size}-byte value.");
            var target = Unsafe.ReadUnaligned<RelationSlot>(value);
            ValidateRelationTarget(source, type, target);

            ref var sourceInfo = ref GetEntityInfoRef(source.Id);
            var sourceArch = sourceInfo.Archetype;
            bool hadColumn = sourceArch.Has(type.Type);
            var old = hadColumn ? Unsafe.ReadUnaligned<RelationSlot>(GetRelationValue(source, type)) : RelationSlot.Default;
            bool hadEdge = old.IsValid && IsAlive(old.ToEntity());

            Entity previousOwner = default;
            bool hasPreviousOwner = type.IsExclusiveTarget && target.IsValid
                && FindExclusiveOwner(source, type, target, out previousOwner);
            var eventKind = hadEdge ? (target.IsValid ? ObserverEvents.Set : ObserverEvents.Removed)
                : (target.IsValid ? ObserverEvents.Added : ObserverEvents.None);
            var notification = CaptureRelationNotification(source, type, eventKind,
                eventKind == ObserverEvents.Removed ? GetRelationValue(source, type) : value);
            var ownerNotification = hasPreviousOwner
                ? CaptureRelationNotification(previousOwner, type, ObserverEvents.Removed, GetRelationValue(previousOwner, type))
                : default;

            var (sourceSlot, sourceTarget, ownerSlot, ownerTarget) = PrepareRelationSlots(
                source, type, sourceArch, hadColumn, sourceInfo.ChunkIndex, previousOwner, hasPreviousOwner);

            HashSet<Entity> newSources = PrepareIndexEntry(type, target);
            ApplyRelationChange(source, type, value, size, target, old, previousOwner, hasPreviousOwner,
                newSources, sourceSlot, ownerSlot, notification, ownerNotification, sourceTarget, ownerTarget);
        }

        // 独占关系下找当前持有该 target 的 source；索引里出现多个时说明索引已损坏。
        private bool FindExclusiveOwner(Entity source, ComponentType type, RelationSlot target, out Entity previousOwner)
        {
            previousOwner = default;
            var sources = _relationIndex.GetSourcesOfType(target.ToEntity(), type.Id);
            if (sources == null) return false;
            bool found = false;
            foreach (var candidate in sources)
            {
                if (candidate.Equals(source) || !StillPointsToRelation(candidate, target.ToEntity(), type.Id)) continue;
                if (found) throw new InvalidOperationException("Exclusive relationship index contains multiple owners.");
                previousOwner = candidate;
                found = true;
            }
            return found;
        }

        // 预留写入槽位：source 若还没有关系列则建列；旧主需要从它自己的关系列里移除。
        private (PreparedChunk SourceSlot, Archetype SourceTarget, PreparedChunk OwnerSlot, Archetype OwnerTarget) PrepareRelationSlots(Entity source, ComponentType type,
            Archetype sourceArch, bool hadColumn, int sourceChunkIndex, Entity previousOwner, bool hasPreviousOwner)
        {
            Archetype sourceTarget = hadColumn ? null : GetComponentDestination(sourceArch, type, true);
            PreparedChunk sourceSlot = hadColumn ? PreparedChunk.None : PrepareRelationSlot(sourceTarget, source);
            if (!hadColumn) sourceArch.PrepareEntityRemoval();
            CheckRelationshipPreparation("relation-column-prepared");
            if (!hasPreviousOwner) return (sourceSlot, sourceTarget, PreparedChunk.None, null);

            var ownerArch = GetEntityInfoRef(previousOwner.Id).Archetype;
            ownerArch.PrepareEntityRemoval();
            var ownerDestination = GetComponentDestination(ownerArch, type, false);
            // 旧主可能被搬进 source 刚腾出的那一块，避免把同一块既当来源又当目的。
            nint excluded = !hadColumn && ownerDestination == sourceArch
                ? sourceArch.ChunkListInternal[sourceChunkIndex].MemoryBlock : 0;
            PreparedChunk ownerSlot = PrepareRelationSlot(ownerDestination, previousOwner, excluded);
            CheckRelationshipPreparation("relation-owner-prepared");
            return (sourceSlot, sourceTarget, ownerSlot, ownerDestination);
        }

        // 预留反向索引条目；失败时把刚建的空桶丢掉，保持索引与实体状态一致。
        private HashSet<Entity> PrepareIndexEntry(ComponentType type, RelationSlot target)
        {
            if (!target.IsValid) return null;
            try
            {
                var newSources = _relationIndex.PrepareAdd(type.Id, target.ToEntity());
                CheckRelationshipPreparation("relation-prepared");
                return newSources;
            }
            catch
            {
                _relationIndex.DiscardEmpty(type.Id, target.ToEntity());
                throw;
            }
        }

        // 落盘：写新关系列、摘掉旧主的列、维护反向索引，最后派发通知。
        private void ApplyRelationChange(Entity source, ComponentType type, byte* value, int size, RelationSlot target,
            RelationSlot old, Entity previousOwner, bool hasPreviousOwner, HashSet<Entity> newSources,
            PreparedChunk sourceSlot, PreparedChunk ownerSlot, RelationNotification notification, RelationNotification ownerNotification,
            Archetype sourceTarget = null, Archetype ownerTarget = null)
        {
            // The new owner's reserved chunk may be the old owner's current chunk.
            AddComponentRawCore(source, type, null, value, size, relationStorageOnly: true, preparedChunk: sourceSlot, knownTarget: sourceTarget);
            if (hasPreviousOwner)
                RemoveComponentRawCore(previousOwner, type, relationStorageOnly: true, preparedChunk: ownerSlot, knownTarget: ownerTarget);
            if (!old.Matches(target)) _relationIndex.RemoveRelTypeId(type.Id, source, old);
            newSources?.Add(source);
            if (hasPreviousOwner) _relationIndex.RemoveRelTypeId(type.Id, previousOwner, target);
            ref var updated = ref GetEntityInfoRef(source.Id);
            updated.Archetype.NotifyComponentChanged(updated.ChunkIndex, updated.SlotInChunk);
            InvalidateRelationshipQueries();
            CommitRelationNotification(ownerNotification);
            CommitRelationNotification(notification);
        }


        private void RemoveRelationCore(Entity source, ComponentType type)
        {
            if (!IsAlive(source)) return;
            var arch = GetEntityInfoRef(source.Id).Archetype;
            if (!arch.Has(type.Type)) return;
            byte* value = GetRelationValue(source, type);
            var old = Unsafe.ReadUnaligned<RelationSlot>(value);
            var notification = !type.IsMultiRelation && old.IsValid && IsAlive(old.ToEntity())
                ? CaptureRelationNotification(source, type, ObserverEvents.Removed, value) : default;
            int count = Math.Max(1, type.MultiRelationMaxSlots);
            Span<RelationSlot> slots = count <= 64 ? stackalloc RelationSlot[count] : new RelationSlot[count];
            for (int i = 0; i < count; i++) slots[i] = Unsafe.ReadUnaligned<RelationSlot>((RelationSlot*)value + i);
            PreparedChunk prepared = PrepareRelationSlot(GetComponentDestination(arch, type, false), source);
            arch.PrepareEntityRemoval();
            CheckRelationshipPreparation("unlink-prepared");
            RemoveComponentRawCore(source, type.Type, relationStorageOnly: true, preparedChunk: prepared);
            foreach (var target in slots) _relationIndex.RemoveRelTypeId(type.Id, source, target);
            InvalidateRelationshipQueries();
            CommitRelationNotification(notification);
        }
    }
}
