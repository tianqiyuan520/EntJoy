using System;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    public unsafe partial class EntityManager
    {
        internal void SetRelationshipTargetRaw(Entity source, Entity target, ComponentType type)
        {
            CheckDisposed();
            if (!type.IsRelation || type.IsMultiRelation) throw new ArgumentException("A target-set command requires a single-target relationship.");
            // 精确收尾：只等写本实体该关系列的 job，不必等全世界的 job（关系写是热路径）。
            using var mutation = BeginStructuralMutation();
            CompleteRelationWriteJobs(source, type);
            using var changes = BeginRelationChanges();
            using (EnterStructural())
            {
                ValidateRelationshipEntity(source, type, "source");
                ValidateRelationshipEntity(target, type, "target");
                AddMissingRequiredComponents(source, type);
                byte* previous = GetEntityInfoRef(source.Id).Archetype.Has(type.Type) ? GetRelationValue(source, type) : null;
                if (previous != null && Unsafe.ReadUnaligned<RelationSlot>(previous).Matches(target))
                {
                    // 列已经是这个目标：幂等返回，但要顺手修复索引——上一次写入若在"写列之后、
                    // 更索引之前"失败，索引里就缺这条边，重复同一调用是唯一的修复入口。
                    _relationIndex.Add(type.Id, source, target);
                    return;
                }
                byte* small = stackalloc byte[type.Size <= 1024 ? type.Size : 0];
                byte[] large = type.Size > 1024 ? new byte[type.Size] : null;
                fixed (byte* largePtr = large)
                {
                    byte* value = largePtr != null ? largePtr : small;
                    if (previous == null) new Span<byte>(value, type.Size).Clear();
                    else Buffer.MemoryCopy(previous, value, type.Size, type.Size);
                    Unsafe.WriteUnaligned(value, RelationSlot.From(target));
                    SetSingleRelationCore(source, type, value, type.Size);
                }
            }
        }

        internal void RemoveRelationshipRaw(Entity source, ComponentType type)
        {
            CheckDisposed();
            if (!type.IsRelation || type.IsMultiRelation) throw new ArgumentException("An unlink command requires a single-target relationship.");
            // 全局收尾（CompleteActiveJobs）：移除关系是多步结构性改动，这里不按单实体写范围收窄。
            using var mutation = BeginStructuralMutation();
            CompleteActiveJobs();
            using var changes = BeginRelationChanges();
            using (EnterStructural()) RemoveRelationCore(source, type);
        }
    }
}
