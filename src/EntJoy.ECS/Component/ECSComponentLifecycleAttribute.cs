using System;

namespace EntJoy.ECS
{
    /// <summary>
    /// 为 partial ECS 组件生成 Copy / Dispose / Snapshot 钩子。
    /// 资源型字段须实现 IDisposable、ICopyable&lt;T&gt; 与 IComponentSnapshot&lt;T&gt;；其余字段按无管理值读写。
    /// </summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
    public sealed class ECSComponentLifecycleAttribute : Attribute
    { }
}
