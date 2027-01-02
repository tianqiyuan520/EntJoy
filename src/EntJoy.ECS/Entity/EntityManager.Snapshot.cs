using System;
using System.Collections.Generic;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // World 组件值快照

        /// <summary>等待已登记作业，按组件内存布局保存支持的值状态。</summary>
        public unsafe WorldSnapshot TakeSnapshot()
        {
            CheckDisposed();
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using (EnterStructural())
            {
                using var ms = new System.IO.MemoryStream();
                using var w = new System.IO.BinaryWriter(ms);
                w.Write(SnapshotMagic.ToCharArray());
                w.Write(IntPtr.Size);

                var archetypes = CollectSnapshotArchetypes();
                ValidateSnapshotRelationships();
                var signatures = WriteSnapshotSignatures(w, archetypes);
                WriteSnapshotRows(w, archetypes, signatures);
                WriteSnapshotEnableable(w, archetypes);
                WriteManagedRelations(w);
                w.Flush();
                var snapshot = new WorldSnapshot(ms.ToArray(), _strings.CaptureEntries());
                if (snapshot.SizeBytes > WorldSnapshotLimits.MaxBytes)
                    throw new InvalidOperationException(
                        $"Snapshot size {snapshot.SizeBytes} bytes exceeds WorldSnapshotLimits.MaxBytes ({WorldSnapshotLimits.MaxBytes}).");
                return snapshot;
            }
        }

        private List<Archetype> CollectSnapshotArchetypes()
        {
            var archetypes = new List<Archetype>();
            for (int i = 0; i < archetypeCount; i++)
                if (allArchetypes[i] != null && allArchetypes[i].EntityCount > 0)
                    archetypes.Add(allArchetypes[i]);
            return archetypes;
        }

        // 签名段：每个原型的组件类型 id、大小、类型名与模块版本，供恢复时校验兼容性。
        private static SnapshotColumn[][] WriteSnapshotSignatures(System.IO.BinaryWriter w, List<Archetype> archetypes)
        {
            w.Write(archetypes.Count);
            var signatures = new SnapshotColumn[archetypes.Count][];
            for (int a = 0; a < archetypes.Count; a++)
            {
                var arch = archetypes[a];
                var signature = signatures[a] = new SnapshotColumn[arch.ComponentCount];
                w.Write(arch.ComponentCount);
                for (int c = 0; c < signature.Length; c++)
                {
                    var t = arch.Types[c];
                    var column = new SnapshotColumn(t, ComponentTypeManager.HasSnapshotHook(t.Id));
                    ValidateSnapshotComponent(column);
                    signature[c] = column;
                    w.Write(t.Id);
                    w.Write(t.Size);
                    w.Write(t.Type.AssemblyQualifiedName);
                    w.Write(t.Type.Module.ModuleVersionId.ToByteArray());
                    w.Write((byte)(column.UsesHook ? 1 : 0));
                }
            }
            return signatures;
        }

        // 数据段：总实体数，随后逐实体写 id/版本/原型下标与全部组件字节。
        // 拥有原生资源的组件（带快照钩子）只写逻辑状态，字节长度随数据走；其余写裸布局字节。
        private static unsafe void WriteSnapshotRows(System.IO.BinaryWriter w, List<Archetype> archetypes, SnapshotColumn[][] signatures)
        {
            int totalEntities = 0;
            foreach (var arch in archetypes) totalEntities += arch.EntityCount;
            w.Write(totalEntities);

            using var payloadStream = new System.IO.MemoryStream();
            using var payloadWriter = new System.IO.BinaryWriter(payloadStream);
            for (int archIdx = 0; archIdx < archetypes.Count; archIdx++)
            {
                var arch = archetypes[archIdx];
                foreach (var chunk in arch.ChunkListInternal)
                {
                    for (int slot = 0; slot < chunk.EntityCount; slot++)
                    {
                        Entity e = chunk.GetEntity(slot);
                        w.Write(e.Id);
                        w.Write(e.Version);
                        w.Write(archIdx);
                        for (int c = 0; c < arch.ComponentCount; c++)
                        {
                            var column = signatures[archIdx][c];
                            var t = column.Type;
                            byte* compPtr = t.IsShared ? (byte*)chunk.GetSharedValuePointer(c)
                                : (byte*)chunk.GetComponentArrayPointer(c) + slot * t.Size;
                            if (!column.UsesHook)
                            {
                                w.Write(new ReadOnlySpan<byte>(compPtr, t.Size));
                                continue;
                            }
                            payloadStream.SetLength(0);
                            ComponentTypeManager.WriteComponentSnapshot(t, compPtr, payloadWriter);
                            payloadWriter.Flush();
                            w.Write((int)payloadStream.Length);
                            w.Write(payloadStream.GetBuffer(), 0, (int)payloadStream.Length);
                        }
                    }
                }
            }
        }

        // 可启用状态段：每个原型的每个 enableable 列写一份按实体顺序打包的位图。
        private static void WriteSnapshotEnableable(System.IO.BinaryWriter w, List<Archetype> archetypes)
        {
            var sections = new List<(int Archetype, List<(int Column, byte[] Bits)> Columns)>();
            for (int archIdx = 0; archIdx < archetypes.Count; archIdx++)
            {
                var arch = archetypes[archIdx];
                var columns = new List<(int Column, byte[] Bits)>();
                for (int c = 0; c < arch.ComponentCount; c++)
                {
                    if (!arch.Types[c].IsEnableable) continue;
                    int entityCount = arch.EntityCount;
                    var bits = new byte[SnapshotBitByteCount(entityCount)];
                    int bit = 0;
                    foreach (var chunk in arch.ChunkListInternal)
                    {
                        for (int slot = 0; slot < chunk.EntityCount; slot++, bit++)
                        {
                            if (chunk.GetComponentEnabled(c, slot)) bits[bit >> 3] |= (byte)(1 << (bit & 7));
                        }
                    }
                    columns.Add((c, bits));
                }
                if (columns.Count > 0) sections.Add((archIdx, columns));
            }

            w.Write(sections.Count);
            foreach (var (archetype, columns) in sections)
            {
                w.Write(archetype);
                w.Write(columns.Count);
                foreach (var (column, bits) in columns)
                {
                    w.Write(column);
                    w.Write(bits.Length);
                    w.Write(bits);
                }
            }
        }

        /// <summary>完整校验后恢复组件值，拒绝不兼容快照时保留当前 World。</summary>
        public void Restore(WorldSnapshot snapshot) => RestorePreparedSnapshot(snapshot);
    }
}
