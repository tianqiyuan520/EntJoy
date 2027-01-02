using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using EntJoy.ECS.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 校验一条 source 行的全部关系槽：空槽必须规范、目标必须存活、同类型内不得重复、
        // 独占关系不得有第二个持有者；有环约束的关系同时记下边供后续检测。
        private void ValidateSnapshotRow(ComponentType type, Entity source, RelationSlot* targets, RelationIndex index,
            Dictionary<int, Dictionary<Entity, Entity>> acyclic)
        {
            int count = Math.Max(1, type.MultiRelationMaxSlots);
            for (int i = 0; i < count; i++)
            {
                var target = Unsafe.ReadUnaligned<RelationSlot>(targets + i);
                if (!target.IsValid)
                {
                    if (!target.Matches(RelationSlot.Default))
                        throw new InvalidDataException("Snapshot contains a noncanonical empty relationship.");
                    continue;
                }
                if (type.IsMultiRelation && type.MultiRelationMaxSlots == 0)
                    throw new InvalidDataException("A managed relationship column must remain empty; its edges belong to the side table.");
                for (int prior = 0; prior < i; prior++)
                    if (Unsafe.ReadUnaligned<RelationSlot>(targets + prior).Matches(target))
                        throw new InvalidDataException("Snapshot contains duplicate relationship targets.");
                if (!IsAlive(target.ToEntity()))
                    throw new InvalidDataException("Snapshot relationship target is missing or stale.");
                var sources = index.PrepareAdd(type.Id, target.ToEntity());
                if (type.IsExclusiveTarget && sources.Count != 0)
                    throw new InvalidDataException("Snapshot contains conflicting exclusive relationships.");
                sources.Add(source);
                if (!type.IsHierarchy) continue;
                if (!acyclic.TryGetValue(type.Id, out var edges)) acyclic[type.Id] = edges = new();
                edges.Add(source, target.ToEntity());
            }
        }

        private RelationIndex ValidateSnapshotRelationships()
        {
            var index = new RelationIndex();
            var acyclic = new Dictionary<int, Dictionary<Entity, Entity>>();
            for (int a = 0; a < archetypeCount; a++)
            {
                var arch = allArchetypes[a];
                if (!arch.HasRelationships) continue;
                foreach (var chunk in arch.ChunkSpan)
                    for (int slot = 0; slot < chunk.EntityCount; slot++)
                    {
                        var source = chunk.GetEntity(slot);
                        for (int c = 0; c < arch.ComponentCount; c++)
                        {
                            var type = arch.Types[c];
                            if (!type.IsRelation) continue;
                            var targets = (RelationSlot*)((byte*)chunk.GetComponentArrayPointer(c) + slot * type.Size);
                            ValidateSnapshotRow(type, source, targets, index, acyclic);
                        }
                    }
            }
            foreach (var entry in _relationListStore.Entries)
            {
                var type = ComponentTypeManager.GetComponentType(entry.TypeId);
                if (!IsAlive(entry.Source)) throw new InvalidDataException("Managed relationship source is missing or stale.");
                var seen = new HashSet<Entity>();
                foreach (var target in entry.Targets)
                {
                    if (!target.IsValid || !IsAlive(target.ToEntity()) || !seen.Add(target.ToEntity()))
                        throw new InvalidDataException("Managed relationship target is missing, stale or duplicated.");
                    var sources = index.PrepareAdd(type.Id, target.ToEntity());
                    if (type.IsExclusiveTarget && sources.Count != 0) throw new InvalidDataException("Managed relationship has conflicting exclusive owners.");
                    sources.Add(entry.Source);
                }
            }
            foreach (var edges in acyclic.Values)
                if (HasRelationCycle(edges)) throw new InvalidDataException("Snapshot contains a cycle in an acyclic relationship.");
            return index;
        }

        private static bool HasRelationCycle(Dictionary<Entity, Entity> edges)
        {
            var complete = new HashSet<Entity>();
            var path = new HashSet<Entity>();
            foreach (var source in edges.Keys)
            {
                if (complete.Contains(source)) continue;
                path.Clear();
                var current = source;
                while (!complete.Contains(current) && edges.TryGetValue(current, out var target))
                {
                    if (!path.Add(current)) return true;
                    current = target;
                }
                complete.UnionWith(path);
            }
            return false;
        }

        private void RestorePreparedSnapshot(WorldSnapshot snapshot)
        {
            CheckDisposed();
            ArgumentNullException.ThrowIfNull(snapshot);
            if (snapshot.Data == null) throw new InvalidDataException("Snapshot data is missing.");
            if (snapshot.SizeBytes > WorldSnapshotLimits.MaxBytes)
                throw new InvalidDataException(
                    $"Snapshot size {snapshot.SizeBytes} bytes exceeds WorldSnapshotLimits.MaxBytes ({WorldSnapshotLimits.MaxBytes}).");
            var data = snapshot.Data;
            using var stream = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(stream);
            var (signatures, entityData, entityIdLimit, gaps, enableable, managed) = ReadSnapshotHeader(reader, data);

            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            // 先装进临时管理器并自检，通过后才把存储整体换过来；失败时旧数据仍在。
            using var prepared = new EntityManager(threadSafe: _threadSafe)
            {
                _idCursor = new EntityIdCursor(entityIdLimit),
                _snapshotIdGaps = gaps,
                _priorEntityVersions = CapturePriorEntityVersions()
            };
            prepared._strings = StringTable.FromEntries(snapshot.Strings);
            LoadSnapshotRows(data, entityData, prepared, signatures, enableable);
            prepared.LoadManagedRelations(managed);
            prepared._relationIndex = prepared.ValidateSnapshotRelationships();
            CheckRelationshipPreparation("restore-prepared");

            using (EnterStructural())
            {
                ChunkJobScheduler.ClearRawChunkScheduleCaches(this);
                SwapStorageWith(prepared);
                ClearComponentEvents();
                InvalidateStructuralQueries();
                archetypeSetVersion++;
                InvalidateRelationshipQueries();
            }
            DisposeReplacedStorage(prepared);
        }

        // 签名表、实体数据起点、可启用状态、托管关系边都要在动存储之前读完并校验。
        private static (SnapshotColumn[][] Signatures, int EntityData, int EntityIdLimit, EntityIdGap[] Gaps,
            SnapshotEnableableState[][] Enableable, List<ManagedSnapshotEdges> Managed) ReadSnapshotHeader(
            BinaryReader reader, byte[] data)
        {
            try
            {
                var signatures = ReadSnapshotSignatures(reader);
                int entityData = (int)reader.BaseStream.Position;
                var rows = new SnapshotRowReader(data, entityData);
                var rowsByArchetype = ValidateSnapshotPayload(ref rows, signatures, out int entityIdLimit, out var gaps);
                reader.BaseStream.Position = rows.Position;
                var enableable = ReadSnapshotEnableable(reader, signatures, rowsByArchetype);
                return (signatures, entityData, entityIdLimit, gaps, enableable, ReadManagedRelations(reader));
            }
            catch (Exception error) when (error is EndOfStreamException || error is FormatException)
            {
                throw new InvalidDataException("Snapshot is malformed or truncated.", error);
            }
        }

        private unsafe void LoadSnapshotRows(byte[] data, int entityData, EntityManager prepared,
            SnapshotColumn[][] signatures, SnapshotEnableableState[][] enableable)
        {
            var archetypes = new SnapshotRestoreArchetype[signatures.Length];
            var payloads = Array.Empty<(int Offset, int Length)>();
            var sharedScratch = Array.Empty<byte>();
            Dictionary<SnapshotSharedKey, int> sharedChunks = null;
            var reader = new SnapshotRowReader(data, entityData);
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                var entity = new Entity { Id = reader.ReadInt32(), Version = reader.ReadInt32() };
                prepared._entityLocations.Ensure(entity.Id);
                int archIndex = reader.ReadInt32();
                var signature = signatures[archIndex];
                var restore = archetypes[archIndex] ??= new SnapshotRestoreArchetype(prepared, signature);
                var arch = restore.Archetype;
                if (payloads.Length < signature.Length) Array.Resize(ref payloads, signature.Length);
                for (int c = 0; c < signature.Length; c++)
                    payloads[c] = reader.ReadComponent(signature[c]);

                int chunk, slotInChunk;
                if (restore.SharedValues == null)
                    arch.AddEntity(entity, out chunk, out slotInChunk);
                else
                {
                    for (int c = 0; c < signature.Length; c++)
                    {
                        var column = signature[c];
                        if (!column.Type.IsShared) continue;
                        var (offset, length) = payloads[c];
                        object value;
                        if (column.UsesHook)
                        {
                            if (sharedScratch.Length < column.Type.Size) Array.Resize(ref sharedScratch, column.Type.Size);
                            Array.Clear(sharedScratch, 0, column.Type.Size);
                            fixed (byte* bytes = sharedScratch)
                            {
                                ReadSnapshotValue(column, data, offset, length, bytes);
                                value = ManagedValueLayout.ReadBoxed(column.Type.Type, (IntPtr)bytes);
                            }
                        }
                        else
                        {
                            fixed (byte* bytes = data.AsSpan(offset, length))
                                value = ManagedValueLayout.ReadBoxed(column.Type.Type, (IntPtr)bytes);
                        }
                        restore.SharedValues[restore.ChunkColumns[c]] = value;
                    }
                    var groups = sharedChunks ??= new();
                    var values = restore.SharedValues;
                    var key = new SnapshotSharedKey(arch, values);
                    bool found = groups.TryGetValue(key, out chunk);
                    if (!found || IsFull(arch.ChunkListInternal[chunk]))
                    {
                        chunk = prepared.CreateSharedChunk(arch, restore.SharedSlots, values, managedIdx: null);
                        // 查找使用本行缓冲。入表的键必须有独立的值数组。
                        if (found) groups[key] = chunk;
                        else groups.Add(new SnapshotSharedKey(arch, (object[])values.Clone()), chunk);
                    }
                    slotInChunk = arch.ChunkListInternal[chunk].EntityCount;
                    arch.AddEntityToChunk(entity, chunk);
                }

                prepared.UpdateEntityLocation(entity.Id, arch, chunk, slotInChunk, entity.Version);

                var target = arch.ChunkListInternal[chunk];
                for (int c = 0; c < signature.Length; c++)
                {
                    var column = signature[c];
                    var type = column.Type;
                    if (type.IsShared) continue;
                    int columnIndex = restore.ChunkColumns[c];
                    byte* value = (byte*)target.GetComponentArrayPointer(columnIndex) + slotInChunk * type.Size;
                    var (offset, length) = payloads[c];
                    ReadSnapshotValue(column, data, offset, length, value);
                }
                var states = enableable[archIndex];
                if (states != null)
                {
                    int ordinal = restore.RowOrdinal++;
                    foreach (var state in states)
                    {
                        int columnIndex = restore.ChunkColumns[state.Column];
                        bool enabled = (state.Bits[ordinal >> 3] & (1 << (ordinal & 7))) != 0;
                        target.SetComponentEnabled(columnIndex, slotInChunk, enabled);
                    }
                }
                CheckRelationshipPreparation("restore-row-loaded");
            }

            static bool IsFull(Chunk chunk) => chunk.EntityCount >= chunk.Capacity;
        }

        private sealed class SnapshotRestoreArchetype
        {
            public readonly Archetype Archetype;
            public readonly int[] ChunkColumns;
            public readonly bool[] SharedSlots;
            public readonly object[] SharedValues;
            public int RowOrdinal;

            public SnapshotRestoreArchetype(EntityManager prepared, SnapshotColumn[] signature)
            {
                var types = Array.ConvertAll(signature, column => column.Type);
                Archetype = prepared.GetOrCreateArchetype(types);
                ChunkColumns = new int[types.Length];
                if (Archetype.HasSharedColumns)
                {
                    SharedSlots = new bool[types.Length];
                    SharedValues = new object[types.Length];
                }
                for (int i = 0; i < types.Length; i++)
                {
                    ChunkColumns[i] = Archetype.GetComponentTypeIndex(types[i]);
                    if (types[i].IsShared) SharedSlots[ChunkColumns[i]] = true;
                }
            }
        }

        private readonly record struct SnapshotSharedKey(Archetype Archetype, object[] Values)
        {
            public bool Equals(SnapshotSharedKey other)
                => ReferenceEquals(Archetype, other.Archetype) && Values.AsSpan().SequenceEqual(other.Values);

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(Archetype);
                foreach (var value in Values) hash.Add(value);
                return hash.ToHashCode();
            }
        }

        private static unsafe void ReadSnapshotValue(SnapshotColumn column, byte[] data, int offset, int length, byte* value)
        {
            if (!column.UsesHook)
            {
                data.AsSpan(offset, length).CopyTo(new Span<byte>(value, column.Type.Size));
                return;
            }
            using var reader = new BinaryReader(new MemoryStream(data, offset, length, writable: false));
            ComponentTypeManager.ReadComponentSnapshot(column.Type, reader, value);
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Snapshot component hook left unread payload bytes.");
        }

        // 两边存储逐项互换，prepared 随后持有旧数据并负责释放。
        private void SwapStorageWith(EntityManager prepared)
        {
            (archetypeMap, prepared.archetypeMap) = (prepared.archetypeMap, archetypeMap);
            (allArchetypes, prepared.allArchetypes) = (prepared.allArchetypes, allArchetypes);
            (archetypeCount, prepared.archetypeCount) = (prepared.archetypeCount, archetypeCount);
            (_nextArchetypeId, prepared._nextArchetypeId) = (prepared._nextArchetypeId, _nextArchetypeId);
            (_entityLocations, prepared._entityLocations) = (prepared._entityLocations, _entityLocations);
            (_idCursor, prepared._idCursor) = (prepared._idCursor, _idCursor);
            (_snapshotIdGaps, prepared._snapshotIdGaps) = (prepared._snapshotIdGaps, _snapshotIdGaps);
            (_priorEntityVersions, prepared._priorEntityVersions) = (prepared._priorEntityVersions, _priorEntityVersions);
            var oldRecycle = _recycleStack; _recycleStack = prepared._recycleStack; prepared._recycleStack = oldRecycle;
            (_recycleCount, prepared._recycleCount) = (prepared._recycleCount, _recycleCount);
            (_recycleCapacity, prepared._recycleCapacity) = (prepared._recycleCapacity, _recycleCapacity);
            (_relationIndex, prepared._relationIndex) = (prepared._relationIndex, _relationIndex);
            (_relationListStore, prepared._relationListStore) = (prepared._relationListStore, _relationListStore);
            (_managedLookup, prepared._managedLookup) = (prepared._managedLookup, _managedLookup);
            (_managedSharedValues, prepared._managedSharedValues) = (prepared._managedSharedValues, _managedSharedValues);
            (_managedSharedValueCount, prepared._managedSharedValueCount) = (prepared._managedSharedValueCount, _managedSharedValueCount);
            (_lastChunkPerSharedValue, prepared._lastChunkPerSharedValue) = (prepared._lastChunkPerSharedValue, _lastChunkPerSharedValue);
            (_strings, prepared._strings) = (prepared._strings, _strings);
            for (int i = 0; i < archetypeCount; i++) allArchetypes[i].Owner = this;
            for (int i = 0; i < prepared.archetypeCount; i++) prepared.allArchetypes[i].Owner = prepared;
        }

        // 旧存储的实体已随互换搬到 prepared，逐个释放；单个失败不阻断其余。
        private static void DisposeReplacedStorage(EntityManager prepared)
        {
            for (int i = 0; i < prepared.archetypeCount; i++)
            {
                try { prepared.allArchetypes[i].Dispose(); }
                catch (Exception error) { try { Console.Error.WriteLine($"Snapshot replaced storage disposal failed: {error.Message}"); } catch { } }
            }
        }
    }
}
