using System;
using System.Collections.Generic;

namespace EntJoy.ECS
{
    /// <summary>
    /// 查询构建器
    /// </summary>
    public partial struct QueryBuilder
    {
        private QueryRuleSet _rules;

        public ComponentType[] All { get => _rules.All; set => _rules.All = value; }
        public ComponentType[] Any { get => _rules.Any; set => _rules.Any = value; }
        public ComponentType[] None { get => _rules.None; set => _rules.None = value; }
        public ComponentType[] AllEnabled { get => _rules.AllEnabled; set => _rules.AllEnabled = value; }   // 必须存在且启用的组件
        public ComponentType[] Added { get => _rules.Added; set => _rules.Added = value; }
        public ComponentType[] Removed { get => _rules.Removed; set => _rules.Removed = value; }
        public ComponentType[] Disabled { get => _rules.Disabled; set => _rules.Disabled = value; }

        // 变更追踪过滤

        /// <summary>chunk 内任一实体本帧被写过就匹配；变更位按实体记，不区分是哪个组件写的。</summary>
        public bool RequiresChanged { get => _rules.RequiresChanged; set => _rules.RequiresChanged = value; }
        /// <summary>按列过滤：列出的组件中任一列本帧被写过就匹配（与 <see cref="RequiresChanged"/> 取或）。</summary>
        public ComponentType[] ChangedColumns { get => _rules.ChangedColumns; set => _rules.ChangedColumns = value; }

        /// <summary>按世代过滤：只返回在 <see cref="ChangedSinceVersion"/> 或之后有变更的 chunk。</summary>
        public bool HasChangedSince { get => _rules.HasChangedSince; set => _rules.HasChangedSince = value; }
        public ulong ChangedSinceVersion { get => _rules.ChangedSinceVersion; set => _rules.ChangedSinceVersion = value; }

        // Shared Component 过滤
        public ComponentType SharedFilterType { get => _rules.SharedFilterType; set => _rules.SharedFilterType = value; }     // 要过滤的 shared 组件类型（default = 无过滤）
        public object SharedFilterValue { get => _rules.SharedFilterValue; set => _rules.SharedFilterValue = value; }           // 目标 shared 值（boxed）
        public bool HasSharedFilter { get => _rules.HasSharedFilter; set => _rules.HasSharedFilter = value; }
        public bool HasSharedFilterValue { get => _rules.HasSharedFilterValue; set => _rules.HasSharedFilterValue = value; }

        // Relation 过滤（WithRelationship<T>(target)）
        public ComponentType RelationshipFilterType { get => _rules.RelationshipFilterType; set => _rules.RelationshipFilterType = value; }   // 关系组件类型（default = 无过滤）
        public RelationSlot RelationshipFilterTarget { get => _rules.RelationshipFilterTarget; set => _rules.RelationshipFilterTarget = value; }  // 目标 RelationSlot（含 target.Id + target.Version）
        public bool HasRelationshipFilter { get => _rules.HasRelationshipFilter; set => _rules.HasRelationshipFilter = value; }

        internal readonly bool HasChangeFilter
            => _rules.RequiresChanged || _rules.HasChangedSince || _rules.ChangedColumns is { Length: > 0 };
        internal readonly bool HasStructuralEventFilter
            => _rules.Added is { Length: > 0 } || _rules.Removed is { Length: > 0 } || _rules.Disabled is { Length: > 0 };

        public QueryBuilder()
        {
            _rules = default;
            _rules.AllEnabled = [];
        }

        internal QueryBuilder(QueryRuleSet rules) => _rules = rules;

        public QueryBuilder WithEnabled<T>() where T : struct, IEnableableComponent
        {
            AllEnabled = Append(AllEnabled, ComponentTypes<T>.Share);
            return this;
        }

        /// <summary>要求实体当前拥有 T 且自上次 ClearAllChangedBitMasks 以来添加过 T（仅普通组件，受管理查询使用）。</summary>
        public QueryBuilder WithAdded<T>() where T : struct
        {
            var type = RequireTrackedComponentType<T>(nameof(WithAdded));
            Added = Append(Added, new[] { type });
            All = Append(All, new[] { type });
            return this;
        }

        /// <summary>要求实体当前不含 T 且自上次 ClearAllChangedBitMasks 以来移除了 T（仅普通组件，受管理查询使用）。</summary>
        public QueryBuilder WithRemoved<T>() where T : struct
        {
            var type = RequireTrackedComponentType<T>(nameof(WithRemoved));
            Removed = Append(Removed, new[] { type });
            None = Append(None, new[] { type });
            return this;
        }

        /// <summary>要求实体拥有 T 且 T 的启用位为 false；全部列出类型都须为 disabled。</summary>
        public QueryBuilder WithDisabled<T>() where T : struct, IEnableableComponent
        {
            var type = ComponentTypes<T>.Share;
            Disabled = Append(Disabled, type);
            All = Append(All, type);
            return this;
        }

        private static ComponentType RequireTrackedComponentType<T>(string method) where T : struct
        {
            var type = ComponentTypeManager.GetComponentType(typeof(T));
            if (type.IsShared || type.IsRelation)
                throw new NotSupportedException($"{method}<T> supports ordinary components only; shared and relation components are not tracked.");
            return type;
        }

        public QueryBuilder WithAll<T>()
            where T : struct
        {
            All = Append(All, ComponentTypes<T>.Share);
            return this;
        }

        public QueryBuilder WithAll<T, T2>()
            where T : struct
            where T2 : struct
        {
            All = Append(All, ComponentTypes<T, T2>.Share);
            return this;
        }

        public QueryBuilder WithAny<T>()
            where T : struct
        {
            Any = Append(Any, ComponentTypes<T>.Share);
            return this;
        }

        public QueryBuilder WithNone<T>() where T : struct
        {
            None = Append(None, ComponentTypes<T>.Share);
            return this;
        }

        // 变更追踪过滤

        /// <summary>只返回本帧有实体被改过的 chunk。要按实体判断用 <c>EntityManager.HasChanged&lt;T&gt;(entity)</c>。</summary>
        public QueryBuilder WithChanged()
        {
            RequiresChanged = true;
            return this;
        }

        /// <summary>
        /// 把作业体要求的列并入 All：生成的适配器按类型 id 直接解引用这些列，
        /// 让 Archetype.IsMatch 先排除不含该列的原型，比在提交时逐个校验更早。
        /// </summary>
        internal QueryBuilder WithRequiredColumns(int[] requiredComponentTypeIds)
        {
            if (requiredComponentTypeIds == null || requiredComponentTypeIds.Length == 0) return this;
            var result = this;
            for (int i = 0; i < requiredComponentTypeIds.Length; i++)
            {
                var type = ComponentTypeManager.GetComponentType(requiredComponentTypeIds[i]);
                bool present = false;
                if (result.All != null)
                    for (int c = 0; c < result.All.Length; c++)
                        if (result.All[c].Id == type.Id) { present = true; break; }
                if (!present) result.All = Append(result.All, new[] { type });
            }
            return result;
        }

        /// <summary>只返回 T 这一列本帧被写过的 chunk；叠加多个时任一列命中即匹配。</summary>
        public QueryBuilder WithChanged<T>() where T : struct
        {
            ChangedColumns = Append(ChangedColumns, new[] { ComponentTypeManager.GetComponentType(typeof(T)) });
            return this;
        }

        /// <summary>只返回最后一次变更发生在本世代之后的 chunk（世代由 ClearAllChangedBitMasks 推进）。</summary>
        public QueryBuilder ChangedSince(int version)
        {
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version), "世代必须非负。");
            HasChangedSince = true;
            ChangedSinceVersion = (ulong)version;
            return this;
        }

        // Shared Component 过滤

        /// <summary>
        /// 只处理持有指定 SharedComponent 值的 Chunk（对齐 Unity WithSharedComponentFilter）。
        /// 过滤发生在 chunk 收集阶段（C# 侧），与 NativeTranspiler 无交互。
        /// </summary>
        public QueryBuilder WithShared<T>(T filterValue) where T : ISharedComponentData
        {
            SharedFilterType = ComponentTypeManager.GetComponentType(typeof(T));
            SharedFilterValue = filterValue;
            HasSharedFilter = true;
            HasSharedFilterValue = true;
            return this;
        }

        // Relation 过滤

        /// <summary>
        /// 只处理持有 <typeparamref name="T"/> 关系且 target == <paramref name="target"/> 的实体。
        /// 关系过滤：Archetype 匹配要求拥有 TRel 列（不拆 Archetype），
        /// chunk 收集期逐槽校验 RelationSlot.Matches（Id + Version 双匹配）。
        /// </summary>
        public QueryBuilder WithRelationship<T>(Entity target) where T : struct, IRelationComponent
        {
            RelationshipFilterType = ComponentTypeManager.GetComponentType(typeof(T));
            RelationshipFilterTarget = RelationSlot.From(target);
            HasRelationshipFilter = true;
            return this;
        }

        /// <summary>追加过滤类型：复制静态类型表并去重，避免调用方修改公开数组污染其他查询。</summary>
        private static ComponentType[] Append(ComponentType[] target, ComponentType[] types)
        {
            if (types == null || types.Length == 0) return target;
            int existing = target?.Length ?? 0;
            int unique = 0;
            for (int i = 0; i < types.Length; i++)
            {
                if (ContainsId(target, existing, types[i])) continue;
                bool seen = false;
                for (int j = 0; j < i; j++)
                    if (types[j].Id == types[i].Id) { seen = true; break; }
                if (!seen) unique++;
            }
            if (unique == 0) return target;

            var merged = new ComponentType[existing + unique];
            if (existing > 0) Array.Copy(target, merged, existing);
            int write = existing;
            for (int i = 0; i < types.Length; i++)
            {
                if (ContainsId(target, existing, types[i]) || ContainsId(merged, write, types[i])) continue;
                merged[write++] = types[i];
            }
            return merged;
        }

        private static bool ContainsId(ComponentType[] types, int count, ComponentType value)
        {
            for (int i = 0; i < count; i++)
                if (types[i].Id == value.Id) return true;
            return false;
        }
    }
}
