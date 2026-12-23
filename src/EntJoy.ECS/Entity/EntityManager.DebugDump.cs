using System;
using System.IO;
using System.Linq;
using System.Text;
using EntJoy.Collections;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        // 数据导航（调试 dump）

        /// <summary>打印单个实体的所有组件字段值（用组件元数据，非反射）。</summary>
        public unsafe string DumpEntity(Entity entity)
        {
            CheckDisposed();
            ref var info = ref GetEntityInfoRef(entity.Id);
            if (info.Archetype == null)
                return "<destroyed entity>";
            if (info.Version != entity.Version)
                return "<stale entity>";
            return DumpEntityInChunk(info.Archetype, info.Archetype.ChunkListInternal[info.ChunkIndex], info.SlotInChunk, entity);
        }

        /// <summary>打印指定组件签名 Archetype 的所有实体。</summary>
        public string DumpArchetype(params ComponentType[] types)
        {
            CheckDisposed();
            Archetype? arch = null;
            for (int i = 0; i < archetypeCount; i++)
            {
                var a = allArchetypes[i];
                if (a != null && Utils.SetEquals(a.Types, types))
                {
                    arch = a;
                    break;
                }
            }
            if (arch == null)
                return $"<archetype not found: {string.Join(", ", types.Select(t => t.Type.Name))}>";

            var sb = new StringBuilder();
            sb.AppendLine($"Archetype [{string.Join(", ", arch.Types.ToArray().Select(t => t.Type.Name))}] chunk={arch.ChunkCount} 实体={arch.EntityCount}");
            foreach (var chunk in arch.ChunkListInternal)
            {
                for (int slot = 0; slot < chunk.EntityCount; slot++)
                    sb.Append(DumpEntityInChunk(arch, chunk, slot, chunk.GetEntity(slot)));
            }
            return sb.ToString();
        }

        /// <summary>打印所有 Archetype 的概览（组件签名 + 实体数 + chunk 数 + slab）。</summary>
        public string DumpWorld()
        {
            CheckDisposed();
            var sb = new StringBuilder();
            sb.AppendLine($"World: {LiveEntityCount} 实体, archetype 数={archetypeCount}");
            for (int i = 0; i < archetypeCount; i++)
            {
                var arch = allArchetypes[i];
                if (arch == null) continue;
                string sig = string.Join(", ", arch.Types.ToArray().Select(t => t.Type.Name));
                sb.AppendLine($"  [{sig}] 实体={arch.EntityCount}, chunk={arch.ChunkCount}, slab={arch.SlabBytes / 1024}KB");
            }
            return sb.ToString();
        }

        private unsafe string DumpEntityInChunk(Archetype arch, Chunk chunk, int slot, Entity entity)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"  Entity {entity.Id}:{entity.Version}");
            for (int i = 0; i < arch.ComponentCount; i++)
            {
                var type = arch.Types[i];
                var meta = ComponentMetaRegistry.Get(type.Id);
                byte* compPtr = (byte*)chunk.GetComponentArrayPointer(i) + slot * type.Size;

                if (meta.TypeName == null || meta.Fields == null || meta.Fields.Length == 0)
                {
                    sb.AppendLine($"    {type.Type.Name}: <无字段元数据>");
                    continue;
                }

                sb.Append($"    {meta.TypeName}: ");
                foreach (var f in meta.Fields)
                    sb.Append($"{f.Name}={ReadFieldValue(compPtr + f.Offset, f.Kind)} ");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private unsafe string ReadFieldValue(void* ptr, FieldKind kind)
        {
            return kind switch
            {
                FieldKind.Int8 => (*(sbyte*)ptr).ToString(),
                FieldKind.Int16 => (*(short*)ptr).ToString(),
                FieldKind.Int32 => (*(int*)ptr).ToString(),
                FieldKind.Int64 => (*(long*)ptr).ToString(),
                FieldKind.UInt8 => (*(byte*)ptr).ToString(),
                FieldKind.UInt16 => (*(ushort*)ptr).ToString(),
                FieldKind.UInt32 => (*(uint*)ptr).ToString(),
                FieldKind.UInt64 => (*(ulong*)ptr).ToString(),
                FieldKind.Float32 => (*(float*)ptr).ToString(),
                FieldKind.Float64 => (*(double*)ptr).ToString(),
                FieldKind.Bool => (*(bool*)ptr).ToString(),
                FieldKind.Char => (*(char*)ptr).ToString(),
                FieldKind.Decimal => (*(decimal*)ptr).ToString(),
                FieldKind.StringId => ReadDebugString(ptr),
                FieldKind.FixedString64 => (*(FixedString64*)ptr).ToString(),
                FieldKind.FixedString128 => (*(FixedString128*)ptr).ToString(),
                _ => "?",
            };
        }

        private unsafe string ReadDebugString(void* ptr)
        {
            if (!_strings.TryGet(new StringId(*(int*)ptr), out string text))
                throw new InvalidDataException("Debug dump encountered a StringId that is not present in this world's string table.");
            return text;
        }
    }
}
