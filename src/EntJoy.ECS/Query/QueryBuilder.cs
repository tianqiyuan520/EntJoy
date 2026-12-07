using System;
using System.Collections.Generic;

namespace EntJoy.ECS
{
    /// <summary>
    /// 查询构建器
    /// </summary>
    public partial struct QueryBuilder
    {
        public ComponentType[] All;
        public ComponentType[] Any;
        public ComponentType[] None;
        public ComponentType[] AllEnabled;   // 必须存在且启用的组件

        // 变更追踪过滤

        /// <summary>chunk 内任一实体本帧被写过就匹配；变更位按实体记，不区分是哪个组件写的。</summary>
        public bool RequiresChanged;
        /// <summary>按列过滤：列出的组件中任一列本帧被写过就匹配（与 <see cref="RequiresChanged"/> 取或）。</summary>
        public ComponentType[] ChangedColumns;

        // Shared Component 过滤
        public ComponentType SharedFilterType;     // 要过滤的 shared 组件类型（default = 无过滤）
        public object SharedFilterValue;           // 目标 shared 值（boxed）
        public bool HasSharedFilter;

        // Relation 过滤（WithRelationship<T>(target)）
        public ComponentType RelationshipFilterType;   // 关系组件类型（default = 无过滤）
        public RelationSlot RelationshipFilterTarget;  // 目标 RelationSlot（含 target.Id + target.Version）
        public bool HasRelationshipFilter;

        public QueryBuilder()
        {
            AllEnabled = [];
            RequiresChanged = false;
            ChangedColumns = null;
            HasSharedFilter = false;
            HasRelationshipFilter = false;
        }


        public QueryBuilder WithEnabled<T>() where T : struct, IEnableableComponent
        {
            // AllEnabled 默认初始化为 []（空数组）；单组件首次调用直接引用静态 Share（零分配）。
            // 约定：All/AllEnabled 数组对外只读（调度/匹配仅读取，不得原地修改元素）。
            if (AllEnabled == null || AllEnabled.Length == 0)
            {
                AllEnabled = ComponentTypes<T>.Share;
                return this;
            }
            AllEnabled = Merge(AllEnabled, ComponentTypes<T>.Share);
            return this;
        }

        public QueryBuilder WithAll<T>()
            where T : struct
        {
            Append(ref All, ComponentTypes<T>.Share);
            return this;
        }

        public QueryBuilder WithAll<T, T2>()
            where T : struct
            where T2 : struct
        {
            Append(ref All, ComponentTypes<T, T2>.Share);
            return this;
        }

        public QueryBuilder WithAny<T>()
            where T : struct
        {
            Append(ref Any, ComponentTypes<T>.Share);
            return this;
        }

        public QueryBuilder WithNone<T>() where T : struct
        {
            Append(ref None, ComponentTypes<T>.Share);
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
                if (!present) Append(ref result.All, new[] { type });
            }
            return result;
        }

        /// <summary>只返回 T 这一列本帧被写过的 chunk；叠加多个时任一列命中即匹配。</summary>
        public QueryBuilder WithChanged<T>() where T : struct
        {
            Append(ref ChangedColumns, new[] { ComponentTypeManager.GetComponentType(typeof(T)) });
            return this;
        }

        /// <summary>当前追踪使用帧级实体变更位，版本阈值过滤不受支持。</summary>
        public QueryBuilder ChangedSince(int version)
        {
            throw new NotSupportedException("ChangedSince requires version-based change tracking; current tracking uses per-frame entity change bits.");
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

        /// <summary>追加过滤类型：首次直接引用静态数组，之后合并出新数组。</summary>
        private static void Append(ref ComponentType[] target, ComponentType[] types)
            => target = target == null || target.Length == 0 ? types : Merge(target, types);

        /// <summary>合并两个类型数组（单次分配）。</summary>
        private static ComponentType[] Merge(ComponentType[] a, ComponentType[] b)
        {
            var merged = new ComponentType[a.Length + b.Length];
            Array.Copy(a, 0, merged, 0, a.Length);
            Array.Copy(b, 0, merged, a.Length, b.Length);
            return merged;
        }
    }
}
