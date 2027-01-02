using System;

namespace EntJoy.ECS
{
    /// <summary>
    /// Observer 订阅的事件位。
    /// </summary>
    [Flags]
    public enum ObserverEvents
    {
        None      = 0,
        /// <summary>实体获得某组件（含新实体带组件创建）。</summary>
        Added     = 1 << 0,
        /// <summary>实体通过显式 RemoveComponent/RemoveComponentRaw 失去某组件；DestroyEntity 走 Destroyed 桶，不触发 Removed。</summary>
        Removed   = 1 << 1,
        /// <summary>组件值被写入（仅主线程 Set/SetRaw 路径，见 Observer 设计文档）。</summary>
        Set       = 1 << 2,
        /// <summary>实体销毁（对已订阅组件触发；IDisposable 组件交付清零值，避免订阅者观察已释放资源句柄）。</summary>
        Destroyed = 1 << 3,
    }
}
