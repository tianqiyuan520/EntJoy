using System;

namespace EntJoy.ECS
{
    /// <summary>
    /// 查询规则的唯一快照模型。QueryBuilder 以它作为存储，QueryKey 存归一化副本；
    /// 归一化只在这里发生：关闭的过滤不保留类型、值、目标和版本。
    /// </summary>
    internal struct QueryRuleSet : IEquatable<QueryRuleSet>
    {
        internal ComponentType[] All;
        internal ComponentType[] Any;
        internal ComponentType[] None;
        internal ComponentType[] AllEnabled;
        internal ComponentType[] Added;
        internal ComponentType[] Removed;
        internal ComponentType[] Disabled;
        internal bool RequiresChanged;
        internal ComponentType[] ChangedColumns;
        internal bool HasChangedSince;
        internal ulong ChangedSinceVersion;
        internal bool HasSharedFilter;
        internal ComponentType SharedFilterType;
        internal bool HasSharedFilterValue;
        internal object SharedFilterValue;
        internal bool HasRelationshipFilter;
        internal ComponentType RelationshipFilterType;
        internal RelationSlot RelationshipFilterTarget;

        internal static QueryRuleSet Capture(QueryBuilder builder, bool snapshot)
        {
            bool hasSharedFilter = builder.HasSharedFilter;
            bool hasSharedFilterValue = hasSharedFilter && builder.HasSharedFilterValue;
            bool hasRelationshipFilter = builder.HasRelationshipFilter;
            return new QueryRuleSet
            {
                All = NormalizeArray(builder.All, snapshot),
                Any = NormalizeArray(builder.Any, snapshot),
                None = NormalizeArray(builder.None, snapshot),
                AllEnabled = NormalizeArray(builder.AllEnabled, snapshot),
                Added = NormalizeArray(builder.Added, snapshot),
                Removed = NormalizeArray(builder.Removed, snapshot),
                Disabled = NormalizeArray(builder.Disabled, snapshot),
                RequiresChanged = builder.RequiresChanged,
                ChangedColumns = NormalizeArray(builder.ChangedColumns, snapshot),
                HasChangedSince = builder.HasChangedSince,
                ChangedSinceVersion = builder.HasChangedSince ? builder.ChangedSinceVersion : 0,
                HasSharedFilter = hasSharedFilter,
                SharedFilterType = hasSharedFilter ? builder.SharedFilterType : default,
                HasSharedFilterValue = hasSharedFilterValue,
                SharedFilterValue = hasSharedFilterValue ? builder.SharedFilterValue : null,
                HasRelationshipFilter = hasRelationshipFilter,
                RelationshipFilterType = hasRelationshipFilter ? builder.RelationshipFilterType : default,
                RelationshipFilterTarget = hasRelationshipFilter ? builder.RelationshipFilterTarget : default,
            };
        }

        internal QueryBuilder ToBuilder(bool snapshot = false)
            => new QueryBuilder(snapshot ? Clone() : this);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static bool MatchesChanged(Chunk chunk, bool hasChangedSince, ulong changedSinceVersion,
            ComponentType[] columns, bool requiresChanged)
        {
            if (hasChangedSince && (chunk.ChangeVersion == 0UL || chunk.ChangeVersion < changedSinceVersion))
                return false;
            bool hasColumns = columns is { Length: > 0 };
            if (hasColumns)
            {
                for (int i = 0; i < columns!.Length; i++)
                    if (chunk.Archetype.TryGetComponentTypeIndex(columns[i], out int column)
                        && chunk.HasColumnChanged(column))
                        return true;
            }
            return requiresChanged ? chunk.HasAnyEntityChanged() : !hasColumns;
        }

        private QueryRuleSet Clone()
        {
            var clone = this;
            clone.All = NormalizeArray(All, true);
            clone.Any = NormalizeArray(Any, true);
            clone.None = NormalizeArray(None, true);
            clone.AllEnabled = NormalizeArray(AllEnabled, true);
            clone.Added = NormalizeArray(Added, true);
            clone.Removed = NormalizeArray(Removed, true);
            clone.Disabled = NormalizeArray(Disabled, true);
            clone.ChangedColumns = NormalizeArray(ChangedColumns, true);
            return clone;
        }

        private static ComponentType[] NormalizeArray(ComponentType[] types, bool snapshot)
        {
            if (types == null || types.Length == 0) return Array.Empty<ComponentType>();
            bool hasDuplicates = false;
            for (int i = 1; i < types.Length && !hasDuplicates; i++)
                for (int j = 0; j < i; j++)
                    if (types[j].Id == types[i].Id) { hasDuplicates = true; break; }
            if (!hasDuplicates && !snapshot) return types;

            var unique = new ComponentType[types.Length];
            int count = 0;
            for (int i = 0; i < types.Length; i++)
            {
                bool exists = false;
                for (int j = 0; j < count; j++)
                    if (unique[j].Id == types[i].Id) { exists = true; break; }
                if (!exists) unique[count++] = types[i];
            }
            if (count != unique.Length) Array.Resize(ref unique, count);
            return unique;
        }

        public bool Equals(QueryRuleSet other)
        {
            return RequiresChanged == other.RequiresChanged
                && HasChangedSince == other.HasChangedSince
                && ChangedSinceVersion == other.ChangedSinceVersion
                && HasSharedFilter == other.HasSharedFilter
                && SharedFilterType.Id == other.SharedFilterType.Id
                && HasSharedFilterValue == other.HasSharedFilterValue
                && Equals(SharedFilterValue, other.SharedFilterValue)
                && HasRelationshipFilter == other.HasRelationshipFilter
                && RelationshipFilterType.Id == other.RelationshipFilterType.Id
                && RelationshipFilterTarget.TargetId == other.RelationshipFilterTarget.TargetId
                && RelationshipFilterTarget.TargetVersion == other.RelationshipFilterTarget.TargetVersion
                && Utils.SetEquals(All, other.All)
                && Utils.SetEquals(Any, other.Any)
                && Utils.SetEquals(None, other.None)
                && Utils.SetEquals(AllEnabled, other.AllEnabled)
                && Utils.SetEquals(Added, other.Added)
                && Utils.SetEquals(Removed, other.Removed)
                && Utils.SetEquals(Disabled, other.Disabled)
                && Utils.SetEquals(ChangedColumns, other.ChangedColumns);
        }

        public override bool Equals(object obj) => obj is QueryRuleSet other && Equals(other);

        public override int GetHashCode() => CalculateHash();

        internal int CalculateHash()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + Utils.CalculateUnorderedHash(All);
                hash = hash * 31 + Utils.CalculateUnorderedHash(Any);
                hash = hash * 31 + Utils.CalculateUnorderedHash(None);
                hash = hash * 31 + Utils.CalculateUnorderedHash(AllEnabled);
                hash = hash * 31 + Utils.CalculateUnorderedHash(Added);
                hash = hash * 31 + Utils.CalculateUnorderedHash(Removed);
                hash = hash * 31 + Utils.CalculateUnorderedHash(Disabled);
                hash = hash * 31 + (RequiresChanged ? 1 : 0);
                hash = hash * 31 + Utils.CalculateUnorderedHash(ChangedColumns);
                hash = hash * 31 + (HasChangedSince ? 1 : 0);
                hash = hash * 31 + ChangedSinceVersion.GetHashCode();
                hash = hash * 31 + SharedFilterType.Id;
                hash = hash * 31 + (HasSharedFilter ? 1 : 0);
                hash = hash * 31 + (HasSharedFilterValue ? 1 : 0);
                hash = hash * 31 + (SharedFilterValue?.GetHashCode() ?? 0);
                hash = hash * 31 + RelationshipFilterType.Id;
                hash = hash * 31 + RelationshipFilterTarget.TargetId;
                hash = hash * 31 + RelationshipFilterTarget.TargetVersion;
                hash = hash * 31 + (HasRelationshipFilter ? 1 : 0);
                return hash;
            }
        }
    }
}
