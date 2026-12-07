using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        private const string SnapshotMagic = "EJSNAP06";
        private const string LegacySnapshotMagic = "EJSNAP05";

        private readonly record struct SnapshotColumn(ComponentType Type, bool UsesHook);

        private static void ValidateSnapshotComponent(SnapshotColumn column)
        {
            var type = column.Type;
            if (type.Size <= 0 || type.Size != ComponentTypeManager.GetComponentType(type.Type).Size)
                throw new InvalidDataException($"Snapshot layout is incompatible with {type.Type}.");
            // Blittable shared values are inline per-chunk bytes and round-trip with the row; managed ones live in a value table.
            if (type.IsManagedShared)
                throw new NotSupportedException($"Snapshots cannot serialize managed shared component state for {type.Type}.");
            // Owned resources need a per-type snapshot hook: raw bytes hold host pointers that are invalid after a move.
            if (type.IsDisposable || type.IsCopyable)
            {
                if (type.IsShared)
                    throw new NotSupportedException($"Snapshots cannot serialize shared ownership for {type.Type}.");
                if (!column.UsesHook)
                    throw new NotSupportedException($"Snapshots cannot serialize owned-resource state for {type.Type} without RegisterSnapshot<T>().");
            }
            if (column.UsesHook && !ComponentTypeManager.HasSnapshotHook(type.Id))
                throw new InvalidDataException($"Snapshot hook is not registered for {type.Type}.");
        }

        private static SnapshotColumn[][] ReadSnapshotSignatures(BinaryReader reader)
        {
            string magic = new string(reader.ReadChars(SnapshotMagic.Length));
            bool legacy = magic == LegacySnapshotMagic;
            if (!legacy && magic != SnapshotMagic)
                throw new InvalidDataException("Snapshot format is incompatible.");
            if (reader.ReadInt32() != IntPtr.Size)
                throw new InvalidDataException("Snapshot pointer width is incompatible.");
            int count = reader.ReadInt32();
            if (count < 0 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / sizeof(int))
                throw new InvalidDataException("Invalid snapshot archetype count.");
            var signatures = new SnapshotColumn[count][];
            for (int i = 0; i < count; i++)
            {
                int components = reader.ReadInt32();
                if (components < 0 || components > (reader.BaseStream.Length - reader.BaseStream.Position) / (2 * sizeof(int)))
                    throw new InvalidDataException("Invalid snapshot component count.");
                var columns = new SnapshotColumn[components];
                var seen = new HashSet<int>();
                for (int c = 0; c < components; c++)
                {
                    int id = reader.ReadInt32(), size = reader.ReadInt32();
                    if (!seen.Add(id) || !ComponentTypeManager.TryGetTypeById(id, out var runtimeType))
                        throw new InvalidDataException("Unknown or duplicate snapshot component.");
                    var type = ComponentTypeManager.GetComponentType(runtimeType);
                    if (size != type.Size || ReadSnapshotTypeName(reader, runtimeType) != runtimeType.AssemblyQualifiedName)
                        throw new InvalidDataException($"Snapshot layout is incompatible with {runtimeType}.");
                    byte[] module = reader.ReadBytes(16);
                    if (module.Length != 16 || new Guid(module) != runtimeType.Module.ModuleVersionId)
                        throw new InvalidDataException($"Snapshot assembly is incompatible with {runtimeType}.");
                    byte encoding = legacy ? (byte)(!type.IsShared && ComponentTypeManager.HasSnapshotHook(id) ? 1 : 0) : reader.ReadByte();
                    if (encoding > 1) throw new InvalidDataException("Unknown snapshot component encoding.");
                    var column = new SnapshotColumn(type, encoding == 1);
                    ValidateSnapshotComponent(column);
                    columns[c] = column;
                }
                signatures[i] = columns;
            }
            return signatures;
        }

        private static string ReadSnapshotTypeName(BinaryReader reader, Type runtimeType)
        {
            string expected = runtimeType.AssemblyQualifiedName
                ?? throw new InvalidDataException("Snapshot component type has no assembly-qualified name.");
            int maxBytes = Encoding.UTF8.GetByteCount(expected);
            int byteCount = Read7BitEncodedInt(reader);
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (byteCount < 0 || byteCount > maxBytes || byteCount > remaining)
                throw new InvalidDataException("Snapshot component type name is too large.");
            byte[] bytes = reader.ReadBytes(byteCount);
            if (bytes.Length != byteCount)
                throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }

        private static int Read7BitEncodedInt(BinaryReader reader)
        {
            int value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                int next = reader.ReadByte();
                if (shift == 28 && next > 7)
                    throw new InvalidDataException("Snapshot length prefix is invalid.");
                value |= (next & 0x7F) << shift;
                if ((next & 0x80) == 0) return value;
            }
            throw new InvalidDataException("Snapshot length prefix is too long.");
        }

        private ref struct SnapshotRowReader
        {
            private readonly ReadOnlySpan<byte> _data;
            public int Position { get; private set; }
            public int Remaining => _data.Length - Position;

            public SnapshotRowReader(ReadOnlySpan<byte> data, int position)
            {
                _data = data;
                Position = position;
            }

            public int ReadInt32()
            {
                int offset = Consume(sizeof(int));
                return BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(offset, sizeof(int)));
            }

            public (int Offset, int Length) ReadComponent(SnapshotColumn column)
            {
                int length = column.UsesHook ? ReadInt32() : column.Type.Size;
                return (Consume(length), length);
            }

            private int Consume(int length)
            {
                if ((uint)length > (uint)Remaining) throw new InvalidDataException("Invalid snapshot row data length.");
                int offset = Position;
                Position += length;
                return offset;
            }
        }

        private static int[] ValidateSnapshotPayload(ref SnapshotRowReader reader, SnapshotColumn[][] signatures,
            out int entityIdLimit, out EntityIdGap[] gaps)
        {
            entityIdLimit = 0;
            int count = reader.ReadInt32();
            if (count < 0 || count > reader.Remaining / (3 * sizeof(int)))
                throw new InvalidDataException("Invalid snapshot entity count.");
            var seen = new HashSet<int>();
            var rowsByArchetype = new int[signatures.Length];
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadInt32();
                reader.ReadInt32(); // Entity versions use the full int range.
                int archetype = reader.ReadInt32();
                if ((uint)id >= int.MaxValue || !seen.Add(id)
                    || (uint)archetype >= (uint)signatures.Length)
                    throw new InvalidDataException("Invalid snapshot entity identity.");
                entityIdLimit = Math.Max(entityIdLimit, id + 1);
                rowsByArchetype[archetype]++;
                foreach (var column in signatures[archetype])
                    reader.ReadComponent(column);
            }
            gaps = GetSnapshotIdGaps(seen, entityIdLimit);
            return rowsByArchetype;
        }

        private readonly record struct SnapshotEnableableState(int Column, byte[] Bits);

        // 可启用状态段：原型下标 + 列 + 位图；实体顺序与数据段一致。
        private static SnapshotEnableableState[][] ReadSnapshotEnableable(BinaryReader reader,
            SnapshotColumn[][] signatures, int[] rowsByArchetype)
        {
            int sectionCount = reader.ReadInt32();
            if (sectionCount < 0 || sectionCount > signatures.Length)
                throw new InvalidDataException("Invalid snapshot enableable section count.");
            var states = new SnapshotEnableableState[signatures.Length][];
            for (int i = 0; i < sectionCount; i++)
            {
                int archetype = reader.ReadInt32();
                if ((uint)archetype >= (uint)signatures.Length || states[archetype] != null || rowsByArchetype[archetype] == 0)
                    throw new InvalidDataException("Invalid snapshot enableable archetype.");
                int columnCount = reader.ReadInt32();
                var signature = signatures[archetype];
                if (columnCount <= 0 || columnCount > signature.Length)
                    throw new InvalidDataException("Invalid snapshot enableable column count.");
                var columns = states[archetype] = new SnapshotEnableableState[columnCount];
                var seen = new HashSet<int>();
                int expectedLength = SnapshotBitByteCount(rowsByArchetype[archetype]);
                for (int c = 0; c < columnCount; c++)
                {
                    int column = reader.ReadInt32();
                    if ((uint)column >= (uint)signature.Length || !signature[column].Type.IsEnableable || !seen.Add(column))
                        throw new InvalidDataException("Invalid snapshot enableable column.");
                    int length = reader.ReadInt32();
                    if (length != expectedLength || length > reader.BaseStream.Length - reader.BaseStream.Position)
                        throw new InvalidDataException("Invalid snapshot enableable state size.");
                    columns[c] = new SnapshotEnableableState(column, reader.ReadBytes(length));
                }
            }
            for (int i = 0; i < signatures.Length; i++)
            {
                if (rowsByArchetype[i] == 0) continue;
                int expectedColumns = 0;
                foreach (var column in signatures[i])
                    if (column.Type.IsEnableable) expectedColumns++;
                if ((states[i]?.Length ?? 0) != expectedColumns)
                    throw new InvalidDataException("Missing snapshot enableable state.");
            }
            return states;
        }

        private static int SnapshotBitByteCount(int rowCount) => (int)((rowCount + 7L) / 8);
    }
}
