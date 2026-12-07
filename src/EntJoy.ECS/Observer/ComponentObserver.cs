using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// Observer 批量回调：一次回调拿整批实体 + 组件值（零拷贝 span），事件位由注册桶决定。
    /// 用自定义委托而非 <see cref="Action{T1,T2}"/>：ReadOnlySpan 是 ref struct，不能作泛型类型参数。
    /// </summary>
    public delegate void ObserverCallback<TComponent>(ReadOnlySpan<Entity> entities, ReadOnlySpan<TComponent> values) where TComponent : unmanaged;

    public delegate void ManagedSharedObserverCallback<TComponent>(
        ReadOnlySpan<Entity> entities, ReadOnlySpan<TComponent> values)
        where TComponent : ISharedComponentData;

    /// <summary>
    /// 非泛型派发接口：挂钩点（AddComponentRaw 等）只认识它，不感知具体组件类型。
    /// 批量语义：一次派发携带实体数组 + 组件值指针 + count，泛型实现内部零拷贝转 span 调回调。
    /// </summary>
    internal unsafe interface IComponentObserver
    {
        ObserverHandle Handle { get; }
        /// <summary>Added / Set 事件：entities 指向 count 个连续 Entity，valuesPtr 指向 count 个连续 T（新值）。</summary>
        void DispatchAdded(Entity* entities, void* valuesPtr, int count);
        /// <summary>Removed 事件：entities + oldValuesPtr（旧值快照）。</summary>
        void DispatchRemoved(Entity* entities, void* oldValuesPtr, int count);
    }

    /// <summary>
    /// 泛型实现：注册时由 AddObserver&lt;T&gt; 实例化。
    /// </summary>
    internal sealed unsafe class ComponentObserver<T> : IComponentObserver where T : unmanaged
    {
        private readonly ObserverCallback<T> _callback;
        public ObserverHandle Handle { get; }
        public readonly ObserverEvents Events;

        public ComponentObserver(ObserverHandle handle, ObserverEvents events, ObserverCallback<T> callback)
        {
            Handle = handle;
            Events = events;
            _callback = callback;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DispatchAdded(Entity* entities, void* valuesPtr, int count)
        {
            // Added 桶与 Set 桶共用此方法（新值语义）；注册时按事件位入桶
            if ((Events & (ObserverEvents.Added | ObserverEvents.Set)) == 0 || count <= 0) return;
            _callback(new ReadOnlySpan<Entity>(entities, count), new ReadOnlySpan<T>(valuesPtr, count));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DispatchRemoved(Entity* entities, void* oldValuesPtr, int count)
        {
            if ((Events & ObserverEvents.Removed) == 0 && (Events & ObserverEvents.Destroyed) == 0) return;
            if (count <= 0) return;
            _callback(new ReadOnlySpan<Entity>(entities, count), new ReadOnlySpan<T>(oldValuesPtr, count));
        }
    }

    internal unsafe interface IManagedSharedObserver
    {
        ObserverHandle Handle { get; }
        void Dispatch(Entity* entities, object[] values, int count);
    }

    internal sealed unsafe class ManagedSharedComponentObserver<T> : IManagedSharedObserver
        where T : ISharedComponentData
    {
        private readonly ManagedSharedObserverCallback<T> _callback;
        public ObserverHandle Handle { get; }

        public ManagedSharedComponentObserver(ObserverHandle handle, ManagedSharedObserverCallback<T> callback)
        {
            Handle = handle;
            _callback = callback;
        }

        public void Dispatch(Entity* entities, object[] values, int count)
        {
            if (count <= 0) return;
            var typed = ArrayPool<T>.Shared.Rent(count);
            try
            {
                for (int i = 0; i < count; i++)
                    typed[i] = values[i] is T value ? value : default!;
                _callback(new ReadOnlySpan<Entity>(entities, count), new ReadOnlySpan<T>(typed, 0, count));
            }
            finally
            {
                Array.Clear(typed, 0, count);
                ArrayPool<T>.Shared.Return(typed);
            }
        }
    }

    /// <summary>
    /// 每个组件类型的注册表：按事件位分桶。同一组件类型的多个注册共享同一 T。
    /// </summary>
    internal sealed class ObserverRegistry
    {
        public List<IComponentObserver> Added = new();
        public List<IComponentObserver> Removed = new();
        public List<IComponentObserver> Set = new();      // Set 桶复用 DispatchAdded（新值语义）
        public List<IComponentObserver> Destroyed = new();
        public List<IManagedSharedObserver> ManagedAdded = new();
        public List<IManagedSharedObserver> ManagedSet = new();
        public List<IManagedSharedObserver> ManagedRemoved = new();
        public List<IManagedSharedObserver> ManagedDestroyed = new();
    }
}
