using System;

namespace EntJoy.ECS
{
    /// <summary>声明 IJobEntity 的必需组件；与 Execute 组件参数和其他过滤属性按 AND 组合。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryAllAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryAllAttribute(params Type[] types) => Types = types;
    }

    /// <summary>声明 IJobEntity 的 Any 组；全部 QueryAny 属性的类型合并为一个 OR 组。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryAnyAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryAnyAttribute(params Type[] types) => Types = types;
    }

    /// <summary>声明 IJobEntity 必须不包含的组件。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryNoneAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryNoneAttribute(params Type[] types) => Types = types;
    }

    /// <summary>无参数要求任意变更；带类型时要求对应列发生变更。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryChangedAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryChangedAttribute(params Type[] types) => Types = types;
    }

    /// <summary>要求普通组件自上次 ClearAllChangedBitMasks 以来添加过。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryAddedAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryAddedAttribute(params Type[] types) => Types = types;
    }

    /// <summary>要求实体当前不含普通组件且自上次 ClearAllChangedBitMasks 以来移除过。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryRemovedAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryRemovedAttribute(params Type[] types) => Types = types;
    }

    /// <summary>要求 IEnableableComponent 存在且启用。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryEnabledAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryEnabledAttribute(params Type[] types) => Types = types;
    }

    /// <summary>要求 IEnableableComponent 存在且禁用。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class QueryDisabledAttribute : Attribute
    {
        public Type[] Types { get; }
        public QueryDisabledAttribute(params Type[] types) => Types = types;
    }
}
