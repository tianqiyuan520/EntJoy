using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using EntJoy.Collections;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager : IDisposable
    {
        /// <summary>按实体 Id 取实体信息引用；越界直接抛 <see cref="IndexOutOfRangeException"/>。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref EntityIndexInWorld GetEntityInfoRef(int index) => ref _entityLocations.GetInfo(index);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateEntityLocation(int entityId, Archetype archetype, int chunkIndex, int slotInChunk, int? version = null)
        {
            ref var info = ref _entityLocations.GetEntry(entityId, out var location);
            info.SetLocation(archetype, chunkIndex, slotInChunk);
            if (version.HasValue) info.Version = version.Value;
            ref readonly Chunk chunk = ref CollectionsMarshal.AsSpan(archetype.ChunkListInternal)[chunkIndex];
            *location = new EntityLocateB
            {
                ChunkMemory = (void*)chunk.MemoryBlock,
                ChunkOffsets = archetype.GetChunkOffsetsNative(),
                SlotInChunk = slotInChunk,
                Version = info.Version
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearLocateB(int entityId)
            => _entityLocations.SetLocation(entityId, new EntityLocateB
            {
                SlotInChunk = -1,
                Version = GetEntityInfoRef(entityId).Version
            });

        /// <summary>定位表的实体 Id 上界，包含尚未占用的 Id。</summary>
        public int LocateCapacity => _entityLocations.Length;

        internal int LocatePageCount => _entityLocations.PageCount;

        /// <summary>
        /// 构造 job-safe 的组件随机访问句柄（值语义，可作为 job 字段传给并行 job / 原生内核）。
        /// </summary>
        /// <param name="archetype">目标组件所在的 Archetype（用于预解析组件列下标）。</param>
        public unsafe NativeComponentLookup<T> CreateNativeLookup<T>(Archetype archetype) where T : unmanaged
        {
            return new NativeComponentLookup<T>
            {
                Locate = _entityLocations.Locations,
                ComponentIndex = archetype.GetComponentTypeIndex<T>(),
                Length = LocateCapacity,
                ColumnCount = archetype.ComponentCount,
                ExpectedOffsets = archetype.GetChunkOffsetsNative(),
            };
        }

        /// <summary>构造 job-safe 的位置查询句柄（实体 → chunk 基址 / slot / version）。</summary>
        public unsafe NativeEntityLookup CreateNativeEntityLookup()
            => new NativeEntityLookup { Locate = _entityLocations.Locations, Length = LocateCapacity };

        /// <summary>
        /// 探针：逐实体比对 blittable 定位表 vs 托管 <see cref="EntityIndexInWorld"/>，
        /// 返回不一致项数（0 = 一致）。遍历全部 Archetype/Chunk/Slot，覆盖
        /// "结构变更（NewEntity/DestroyEntity/Add/Remove/空 chunk 压缩）之后"的一致性判据。
        /// </summary>
        public unsafe long VerifyLocateTable(out int checkedEntities)
        {
            long mismatch = 0;
            int seen = 0;
            for (int a = 0; a < archetypeCount; a++)
            {
                var arch = allArchetypes[a];
                if (arch == null) continue;
                int* offsets = arch.GetChunkOffsetsNative();
                for (int c = 0; c < arch.ChunkListInternal.Count; c++)
                {
                    var chunk = arch.ChunkListInternal[c];
                    for (int slot = 0; slot < chunk.EntityCount; slot++)
                    {
                        int id = chunk.GetEntity(slot).Id;
                        if (!_entityLocations.Contains(id)) { mismatch++; continue; }
                        var loc = _entityLocations.GetLocation(id);
                        var info = GetEntityInfoRef(id);
                        seen++;
                        if (loc.ChunkMemory != (void*)chunk.MemoryBlock) mismatch++;
                        else if (loc.ChunkOffsets != offsets) mismatch++;
                        else if (loc.SlotInChunk != slot) mismatch++;
                        else if (info.Archetype != arch || info.ChunkIndex != c || info.SlotInChunk != slot) mismatch++;
                        else if (loc.Version != info.Version) mismatch++;
                    }
                }
            }
            checkedEntities = seen;
            return mismatch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ValidateEntity(Entity entity)
        {
            CheckDisposed();
            if (!_entityLocations.Contains(entity.Id))
                throw new InvalidOperationException($"Entity {entity} has an invalid ID.");
            // 存活与版本判定集中在 GetAliveInfoRef，错误文案只有一处。
            GetAliveInfoRef(entity);
        }

        private void RefreshChunkEntityIndices(Archetype archetype, int chunkIndex)
        {
            var chunk = archetype.ChunkListInternal[chunkIndex];
            for (int slot = 0; slot < chunk.EntityCount; slot++)
            {
                UpdateEntityLocation(chunk.GetEntity(slot).Id, archetype, chunkIndex, slot);
            }
        }

    }
}
