using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 目标块描述是值类型：每次分配一个引用对象会直接落到销毁热路径的分配里。
        private struct DeletionDestination
        {
            public Archetype Archetype;
            public nint Memory;
            public int Index, Reserved;
        }

        private struct DeletionUnlink
        {
            public Entity Source;
            public DeletionDestination Destination;
            public int FirstEdge, LastEdge, EdgeCount;
        }

        private struct DeletionEdge
        {
            public ComponentType Type;
            public RelationSlot Target;
            public RelationNotification Notification;
            // 下标从 1 起，0 表示本 source 没有下一条边。
            public int Next;
        }

        // 通知写进调用方提供的列表：销毁路径不新建集合。
        private void CaptureDestroyedNotifications(Entity entity, List<RelationNotification> notifications)
        {
            if (_observerCount == 0 || _observers == null) return;
            var info = GetEntityInfoRef(entity.Id);
            var arch = info.Archetype;
            foreach (var type in arch.Types)
            {
                if (type.IsDisposable)
                {
                    // Disposable resources may already be (or soon be) released. Deliver a zeroed
                    // logical value so subscribers are notified without observing dangling handles.
                    if (_observers.TryGetValue(type.Id, out var disposableRegistry) && disposableRegistry.Destroyed.Count != 0)
                        notifications.Add(new RelationNotification(entity, type.Id, ObserverEvents.Destroyed, new byte[type.Size]));
                    continue;
                }
                int column = arch.GetComponentTypeIndex(type);
                var chunk = arch.ChunkListInternal[info.ChunkIndex];
                if (type.IsManagedShared)
                {
                    if (_observers.TryGetValue(type.Id, out var managedRegistry) && managedRegistry.ManagedDestroyed.Count != 0)
                    {
                        object managedValue = ReadManagedSharedValue(chunk, column);
                        notifications.Add(new RelationNotification(entity, type.Id, ObserverEvents.Destroyed,
                            null, managedValues: new[] { managedValue }));
                    }
                    continue;
                }
                byte* value = type.IsShared ? (byte*)chunk.GetSharedValuePointer(column)
                    : (byte*)chunk.GetComponentArrayPointer(column) + info.SlotInChunk * type.Size;
                if (type.IsMultiRelation)
                {
                    if (type.MultiRelationMaxSlots == 0) continue;
                    foreach (var target in GetMultiTargets(entity, type))
                    {
                        var edge = CaptureMultiNotification(entity, type, ObserverEvents.Destroyed, target);
                        if (edge.Value != null) notifications.Add(edge);
                    }
                    continue;
                }
                if (type.IsRelation && !Unsafe.ReadUnaligned<RelationSlot>(value).IsValid) continue;
                var notification = CaptureRelationNotification(entity, type, ObserverEvents.Destroyed, value);
                if (notification.Value != null) notifications.Add(notification);
            }
            foreach (var entry in _relationListStore.ForSource(entity))
            {
                var type = ComponentTypeManager.GetComponentType(entry.TypeId);
                foreach (var target in entry.Targets)
                {
                    var edge = CaptureMultiNotification(entity, type, ObserverEvents.Destroyed, target);
                    if (edge.Value != null) notifications.Add(edge);
                }
            }
        }


        private readonly struct DeletionPlan
        {
            public readonly List<DeletionUnlink> Unlinks;
            public readonly List<(Entity Source, Entity Target, int TypeId)> Multi;
            public readonly Dictionary<(Entity Source, int TypeId), HashSet<Entity>> BulkLists;
            public readonly List<RelationNotification> Notifications;

            public DeletionPlan(List<DeletionUnlink> unlinks, List<(Entity Source, Entity Target, int TypeId)> multi,
                Dictionary<(Entity Source, int TypeId), HashSet<Entity>> bulkLists, List<RelationNotification> notifications)
            {
                Unlinks = unlinks; Multi = multi; BulkLists = bulkLists; Notifications = notifications;
            }
        }

        // 候选目标与解绑必须移除同一组类型：按区间比较，不复制数组。
        private bool SameRemovedSet(in LayoutChoice choice, in DeletionUnlink unlink)
        {
            if (choice.TypeCount != unlink.EdgeCount) return false;
            var removed = _deletionScratch.RemovedTypes;
            var edges = _deletionScratch.EdgeArena;
            for (int node = unlink.FirstEdge; node != 0; node = edges[node - 1].Next)
                if (!ContainsType(removed, choice.TypeStart, choice.TypeCount, edges[node - 1].Type.Id)) return false;
            return true;
        }

        private static bool ContainsType(List<int> ids, int start, int count, int id)
        {
            for (int i = 0; i < count; i++) if (ids[start + i] == id) return true;
            return false;
        }

        // 把入边分成「单值关系要搬去新原型」与「多值关系只需解绑」两类，并预先取好观察者通知。
        private DeletionPlan BuildDeletionPlan(List<Entity> order, List<(Entity Source, Entity Target, int TypeId)> incoming)
        {
            var scratch = _deletionScratch;
            int singleCount = CountSingleRelationEdges(incoming, out bool groupSources);
            var unlinks = scratch.Unlinks;
            if (unlinks.Capacity < singleCount) unlinks.Capacity = singleCount;
            var sourcePlans = groupSources ? scratch.SourcePlans : null;
            var plan = new DeletionPlan(unlinks, scratch.Multi, scratch.BulkLists, scratch.Notifications);
            foreach (var edge in incoming)
            {
                var type = ComponentTypeManager.GetComponentType(edge.TypeId);
                if (type.IsMultiRelation)
                {
                    PlanMultiUnlink(plan, order, edge, type);
                    continue;
                }
                PlanSingleUnlink(unlinks, sourcePlans, edge, type);
            }
            return plan;
        }

        // 单值边数决定 unlink 列表的初始容量；多个关系类型混在同一批时才需要按 source 去重。
        private static int CountSingleRelationEdges(List<(Entity Source, Entity Target, int TypeId)> incoming, out bool groupSources)
        {
            int singleCount = 0, firstType = -1;
            groupSources = false;
            foreach (var edge in incoming)
            {
                var type = ComponentTypeManager.GetComponentType(edge.TypeId);
                if (type.IsMultiRelation) continue;
                singleCount++;
                if (firstType < 0) firstType = type.Id;
                else if (firstType != type.Id) groupSources = true;
            }
            return singleCount;
        }

        // 多值边只需解绑；托管多值关系的 source 边数超过阈值时改用整批摘除。
        private void PlanMultiUnlink(DeletionPlan plan, List<Entity> order, (Entity Source, Entity Target, int TypeId) edge, ComponentType type)
        {
            plan.Multi.Add(edge);
            if (order.Count > 1 && type.MultiRelationMaxSlots == 0
                && _relationListStore.GetCount(type.Id, edge.Source) > 32)
            {
                var key = (edge.Source, type.Id);
                if (!plan.BulkLists.TryGetValue(key, out var targets)) plan.BulkLists.Add(key, targets = new());
                targets.Add(edge.Target);
            }
            var removed = CaptureMultiNotification(edge.Source, type, ObserverEvents.Removed, RelationSlot.From(edge.Target));
            if (removed.Value != null) plan.Notifications.Add(removed);
        }

        // 单值边要按 source 归组：同一 source 的全部出边要一起搬去新原型。
        private void PlanSingleUnlink(List<DeletionUnlink> unlinks, Dictionary<Entity, int> sourcePlans,
            (Entity Source, Entity Target, int TypeId) edge, ComponentType type)
        {
            int position;
            if (sourcePlans == null || !sourcePlans.TryGetValue(edge.Source, out position))
            {
                position = unlinks.Count;
                unlinks.Add(new DeletionUnlink { Source = edge.Source });
                sourcePlans?.Add(edge.Source, position);
            }
            ref var unlink = ref CollectionsMarshal.AsSpan(unlinks)[position];
            var edges = _deletionScratch.EdgeArena;
            int node = edges.Count + 1;
            edges.Add(new DeletionEdge
            {
                Type = type,
                Target = RelationSlot.From(edge.Target),
                Notification = CaptureRelationNotification(edge.Source, type, ObserverEvents.Removed, GetRelationValue(edge.Source, type))
            });
            if (unlink.LastEdge == 0) unlink.FirstEdge = node;
            else CollectionsMarshal.AsSpan(edges)[unlink.LastEdge - 1].Next = node;
            unlink.LastEdge = node;
            unlink.EdgeCount++;
        }

        // 为每个解绑计划选定目标原型与目标块：优先复用空块，shared 列从源块拷入。
        private void AssignDeletionDestinations(List<DeletionUnlink> unlinks, out HashSet<Archetype> affected)
        {
            var scratch = _deletionScratch;
            affected = scratch.Affected;
            var destinations = scratch.Destinations;
            var reservedChunks = scratch.ReservedChunks;
            var heads = scratch.LayoutHeads;
            var choices = scratch.LayoutChoices;
            var removedTypes = scratch.RemovedTypes;
            var edges = scratch.EdgeArena;
            for (int planIndex = 0; planIndex < unlinks.Count; planIndex++)
            {
                ref var unlink = ref CollectionsMarshal.AsSpan(unlinks)[planIndex];
                var info = GetEntityInfoRef(unlink.Source.Id);
                var source = info.Archetype;
                heads.TryGetValue(source, out int head);
                Archetype target = null;
                for (int node = head; node != 0; node = choices[node - 1].Next)
                {
                    var choice = choices[node - 1];
                    if (!SameRemovedSet(in choice, in unlink)) continue;
                    target = choice.Target;
                    break;
                }
                if (target == null)
                {
                    int typeStart = removedTypes.Count;
                    for (int node = unlink.FirstEdge; node != 0; node = edges[node - 1].Next)
                        removedTypes.Add(edges[node - 1].Type.Id);
                    if (unlink.EdgeCount == 1)
                    {
                        target = GetComponentDestination(source, edges[unlink.FirstEdge - 1].Type, false);
                    }
                    else
                    {
                        var filter = scratch.TypeFilter;
                        filter.Clear();
                        foreach (var type in source.Types)
                            if (!ContainsType(removedTypes, typeStart, unlink.EdgeCount, type.Id)) filter.Add(type);
                        target = GetOrCreateArchetype(CollectionsMarshal.AsSpan(filter));
                    }
                    choices.Add(new LayoutChoice
                    {
                        Target = target, TypeStart = typeStart, TypeCount = unlink.EdgeCount, Next = head
                    });
                    heads[source] = choices.Count;
                }
                var types = target.Types;
                var sourceChunk = source.ChunkListInternal[info.ChunkIndex];
                nint shared = HasSharedColumns(target) ? sourceChunk.MemoryBlock : 0;
                var key = (target, shared);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(destinations, key, out bool hasSlot);
                if (!hasSlot || slot.Reserved >= target.ChunkListInternal[slot.Index].Capacity)
                {
                    int index = target.FindEmptyUnreservedChunkIndex(reservedChunks);
                    if (index < 0) index = target.CreateChunk();
                    var chunk = target.ChunkListInternal[index];
                    reservedChunks.Add(chunk.MemoryBlock);
                    foreach (var type in types)
                        if (type.IsShared)
                        {
                            int from = source.GetComponentTypeIndex(type), to = target.GetComponentTypeIndex(type);
                            if (type.IsManagedShared) chunk.SetSharedValueIndex(to, sourceChunk.GetSharedValueIndex(from));
                            else Buffer.MemoryCopy((void*)sourceChunk.GetSharedValuePointer(from), (void*)chunk.GetSharedValuePointer(to), type.Size, type.Size);
                        }
                    slot.Archetype = target;
                    slot.Index = index;
                    slot.Memory = chunk.MemoryBlock;
                    slot.Reserved = 0;
                }
                slot.Reserved++;
                unlink.Destination = slot;
                affected.Add(source); affected.Add(target);
            }
        }

        private int CommitPreparedDeletion(List<Entity> order, List<(Entity Source, Entity Target, int TypeId)> incoming)
        {
            var deletion = BuildDeletionPlan(order, incoming);
            AssignDeletionDestinations(deletion.Unlinks, out var affected);
            var destroyed = PrepareDestroyedNotifications(order, affected);
            ReserveDeletionNotifications(deletion, destroyed);
            CheckRelationshipPreparation("delete-storage-prepared");

            // 通知随结构变更一起提交：任何一步的副作用都伴随它自己的事件，
            // 中途失败不会留下"边已解绑、观察者没收到"的半状态。
            foreach (var unlink in deletion.Unlinks)
            {
                CheckRelationshipPreparation("delete-commit-move");
                MoveUnlinkedSource(unlink);
            }
            CheckRelationshipPreparation("delete-commit-unlink");
            RemoveSurvivingEdges(deletion);
            foreach (var notification in deletion.Notifications) CommitRelationNotification(notification);
            for (int i = 0; i < order.Count; i++) DestroyEntityCore(order[i], destroyed[i], notificationsPrepared: true);
            return order.Count;
        }

        // 待删实体的销毁通知先收集，并让它们的原型准备好本轮批量移除。
        private List<List<RelationNotification>> PrepareDestroyedNotifications(List<Entity> order, HashSet<Archetype> affected)
        {
            var destroyed = _deletionScratch.DestroyedLists;
            while (destroyed.Count < order.Count) destroyed.Add(new List<RelationNotification>());
            for (int i = 0; i < order.Count; i++)
            {
                destroyed[i].Clear();
                CaptureDestroyedNotifications(order[i], destroyed[i]);
                var info = GetEntityInfoRef(order[i].Id);
                affected.Add(info.Archetype);
                _relationListStore.PrepareSourceRemoval(order[i], _multiRelRemovedBuffer);
            }
            foreach (var arch in affected) { arch.PrepareEntityRemoval(arch.ChunkCount); arch.GetChunkOffsetsNative(); }
            GrowRecycleStack(checked(_recycleCount + order.Count));
            return destroyed;
        }

        private void ReserveDeletionNotifications(DeletionPlan deletion, List<List<RelationNotification>> destroyed)
        {
            int total = deletion.Notifications.Count;
            foreach (var edge in _deletionScratch.EdgeArena)
                if (edge.Notification.Value != null) total = checked(total + 1);
            for (int i = 0; i < destroyed.Count; i++) total = checked(total + destroyed[i].Count);
            if (total == 0) return;
            _relationNotifications ??= new();
            _relationNotifications.EnsureCapacity(checked(_relationNotifications.Count + total));
        }

        // 集合外的 source 要搬到它的关系列所在原型，再消掉指向待删实体的边。
        private void MoveUnlinkedSource(DeletionUnlink unlink)
        {
            var location = GetEntityInfoRef(unlink.Source.Id);
            var source = location.Archetype;
            var oldChunk = source.ChunkListInternal[location.ChunkIndex];
            var destination = unlink.Destination;
            if (destination.Index >= destination.Archetype.ChunkCount
                || destination.Archetype.ChunkListInternal[destination.Index].MemoryBlock != destination.Memory)
                destination.Index = destination.Archetype.FindChunkIndexByMemory(destination.Memory);
            int slot = destination.Archetype.ChunkListInternal[destination.Index].EntityCount;
            destination.Archetype.AddEntityToChunk(unlink.Source, destination.Index);
            ref var chunk = ref CollectionsMarshal.AsSpan(destination.Archetype.ChunkListInternal)[destination.Index];
            for (int c = 0; c < destination.Archetype.ComponentCount; c++)
            {
                var type = destination.Archetype.Types[c];
                if (type.IsShared) continue;
                int from = source.GetComponentTypeIndex(type);
                ComponentTypeManager.MoveComponentValue(type,
                    (byte*)oldChunk.GetComponentArrayPointer(from) + location.SlotInChunk * type.Size,
                    (byte*)chunk.GetComponentArrayPointer(c) + slot * type.Size);
                if (type.IsEnableable) chunk.SetComponentEnabled(c, slot, oldChunk.GetComponentEnabled(from, location.SlotInChunk));
            }
            CopyEntityChangeState(source, location.ChunkIndex, location.SlotInChunk,
                destination.Archetype, destination.Index, slot);
            RemoveAndFixup(source, location.ChunkIndex, location.SlotInChunk, skipDisposal: true);
            UpdateEntityLocation(unlink.Source.Id, destination.Archetype, destination.Index, slot);
            var edges = _deletionScratch.EdgeArena;
            for (int node = unlink.FirstEdge; node != 0; node = edges[node - 1].Next)
            {
                var edge = edges[node - 1];
                _relationIndex.RemoveRelTypeId(edge.Type.Id, unlink.Source, edge.Target);
            }
            InvalidateStructuralQueries();
            InvalidateRelationshipQueries(unlink.EdgeCount);
            for (int node = unlink.FirstEdge; node != 0; node = edges[node - 1].Next)
            {
                var notification = edges[node - 1].Notification;
                if (notification.Value != null) CommitRelationNotification(notification);
            }
        }

        // 存活实体的多值关系边：没进批量列表的逐条解绑，进了的整批摘除。
        private void RemoveSurvivingEdges(DeletionPlan deletion)
        {
            foreach (var edge in deletion.Multi)
                if (deletion.BulkLists == null || !deletion.BulkLists.ContainsKey((edge.Source, edge.TypeId)))
                    UnlinkDeletedTarget(edge.Source, edge.Target, edge.TypeId);
            if (deletion.BulkLists == null) return;
            foreach (var entry in deletion.BulkLists)
            {
                int removed = _relationListStore.RemoveMany(entry.Key.TypeId, entry.Key.Source, entry.Value);
                foreach (var target in entry.Value)
                    _relationIndex.RemoveRelTypeId(entry.Key.TypeId, entry.Key.Source, RelationSlot.From(target));
                ref var location = ref GetEntityInfoRef(entry.Key.Source.Id);
                location.Archetype.NotifyComponentChanged(location.ChunkIndex, location.SlotInChunk);
                InvalidateRelationshipQueries(removed);
            }
        }
    }
}
