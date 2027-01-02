using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace EntJoy.ECS
{
    /// <summary>
    /// Observer 注册表 + 主线程结构变更挂钩（single funnel）：<see cref="_observerCount"/> 为 0 时所有挂钩点零额外分支。
    /// 回调统一在主线程执行；回调内结构变更必须走 ECB（由 <see cref="s_observerDepth"/> 检测）。
    /// 同一结构变更 API 调用内对同一 observer 的连续触发合并成一次回调（ReadOnlySpan）。
    /// </summary>
    public unsafe partial class EntityManager
    {
        private Dictionary<int, ObserverRegistry> _observers;
        private int _observerCount;
        private int _nextObserverId;

        // 重入保护：派发回调期间结构变更 API 应提示走 ECB（对齐现有 Job 内禁令风格）
        [ThreadStatic] private static int s_observerDepth;

        // 注册 API

        /// <summary>
        /// 注册组件生命周期 observer。回调在主线程执行（立即或 ECB Playback 派发）。
        /// 批量签名：一次回调拿整批实体 + 组件值（零拷贝 span）。事件位由注册桶决定。
        /// </summary>
        public ObserverHandle AddObserver<TComponent>(ObserverEvents events, ObserverCallback<TComponent> callback)
            where TComponent : unmanaged
        {
            CheckDisposed();
            if (events == ObserverEvents.None)
                throw new ArgumentException("ObserverEvents must not be None.", nameof(events));
            _observers ??= new Dictionary<int, ObserverRegistry>();
            var compType = ComponentTypeManager.GetComponentType(typeof(TComponent));
            int typeId = compType.Id;

            int handleId = ++_nextObserverId;
            if (handleId <= 0) handleId = 1; // 防止 int 溢出回绕到 0（Invalid）
            var handle = new ObserverHandle(handleId);
            var entry = new ComponentObserver<TComponent>(handle, events, callback);

            if (!_observers.TryGetValue(typeId, out var reg))
            {
                reg = new ObserverRegistry();
                _observers[typeId] = reg;
            }
            if ((events & ObserverEvents.Added) != 0) reg.Added.Add(entry);
            if ((events & ObserverEvents.Removed) != 0) reg.Removed.Add(entry);
            if ((events & ObserverEvents.Set) != 0) reg.Set.Add(entry);
            if ((events & ObserverEvents.Destroyed) != 0) reg.Destroyed.Add(entry);

            _observerCount++;
            return handle;
        }

        /// <summary>注册 managed shared 组件生命周期 observer；按实体顺序物化实际存储值。</summary>
        public ObserverHandle AddManagedSharedObserver<TComponent>(ObserverEvents events,
            ManagedSharedObserverCallback<TComponent> callback)
            where TComponent : ISharedComponentData
        {
            CheckDisposed();
            if (events == ObserverEvents.None)
                throw new ArgumentException("ObserverEvents must not be None.", nameof(events));
            var compType = ComponentTypeManager.GetComponentType(typeof(TComponent));
            if (!compType.IsManagedShared)
                throw new InvalidOperationException("Managed shared observers require a managed shared component.");
            _observers ??= new Dictionary<int, ObserverRegistry>();

            int handleId = ++_nextObserverId;
            if (handleId <= 0) handleId = 1;
            var handle = new ObserverHandle(handleId);
            var entry = new ManagedSharedComponentObserver<TComponent>(handle, callback);
            if (!_observers.TryGetValue(compType.Id, out var reg))
            {
                reg = new ObserverRegistry();
                _observers[compType.Id] = reg;
            }
            if ((events & ObserverEvents.Added) != 0) reg.ManagedAdded.Add(entry);
            if ((events & ObserverEvents.Removed) != 0) reg.ManagedRemoved.Add(entry);
            if ((events & ObserverEvents.Set) != 0) reg.ManagedSet.Add(entry);
            if ((events & ObserverEvents.Destroyed) != 0) reg.ManagedDestroyed.Add(entry);
            _observerCount++;
            return handle;
        }

        /// <summary>移除指定句柄的 observer。</summary>
        public void RemoveObserver<TComponent>(ObserverHandle handle)
        {
            if (!handle.IsValid) return;
            if (_observers == null) return;
            CheckDisposed();
            var compType = ComponentTypeManager.GetComponentType(typeof(TComponent));
            if (!_observers.TryGetValue(compType.Id, out var reg)) return;

            bool removed = RemoveFromList(reg.Added, handle) | RemoveFromList(reg.Removed, handle) | RemoveFromList(reg.Set, handle) | RemoveFromList(reg.Destroyed, handle)
                | RemoveFromList(reg.ManagedAdded, handle) | RemoveFromList(reg.ManagedRemoved, handle) | RemoveFromList(reg.ManagedSet, handle) | RemoveFromList(reg.ManagedDestroyed, handle);
            if (removed) _observerCount--;
        }

        /// <summary>清空某组件类型的所有 observer。</summary>
        public void ClearObservers<TComponent>()
        {
            if (_observers == null) return;
            CheckDisposed();
            var compType = ComponentTypeManager.GetComponentType(typeof(TComponent));
            if (!_observers.TryGetValue(compType.Id, out var reg)) return;

            // 一个 observer 可订阅多个事件、占多个桶；须按唯一 handle 数扣减，避免 _observerCount 下溢。
            var unique = new HashSet<ObserverHandle>();
            foreach (var o in reg.Added) unique.Add(o.Handle);
            foreach (var o in reg.Removed) unique.Add(o.Handle);
            foreach (var o in reg.Set) unique.Add(o.Handle);
            foreach (var o in reg.Destroyed) unique.Add(o.Handle);
            foreach (var o in reg.ManagedAdded) unique.Add(o.Handle);
            foreach (var o in reg.ManagedRemoved) unique.Add(o.Handle);
            foreach (var o in reg.ManagedSet) unique.Add(o.Handle);
            foreach (var o in reg.ManagedDestroyed) unique.Add(o.Handle);
            _observerCount -= unique.Count;
            _observers.Remove(compType.Id);
        }

        private static bool RemoveFromList(List<IComponentObserver> list, ObserverHandle handle)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Handle.Equals(handle))
                {
                    list.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        private static bool RemoveFromList(List<IManagedSharedObserver> list, ObserverHandle handle)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Handle.Equals(handle))
                {
                    list.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        // 派发工具（批量，锁外调用）

        /// <summary>
        /// 批量派发 Added/Set（新值语义）：对注册表快照逐 observer 调用，值指针零拷贝转 span。
        /// 调用方保证在主线程、锁外（回调内结构变更需走 ECB）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void DispatchAdded(List<IComponentObserver> list, Entity* entities, void* valuesPtr, int count)
        {
            var snapshot = list.ToArray();
            s_observerDepth++;
            try
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    try { snapshot[i].DispatchAdded(entities, valuesPtr, count); }
                    catch (Exception ex) { RecordObserverException(ex); }
                }
            }
            finally
            {
                s_observerDepth--;
            }
        }

        /// <summary>低层单槽写入后的 Set 通知；使用已写入的槽位值，不持有额外快照。</summary>
        internal unsafe void DispatchSetObserver(Entity entity, ComponentType type, void* value)
        {
            if (_observerCount == 0 || _observers == null || value == null) return;
            if (_observers.TryGetValue(type.Id, out var registry) && registry.Set.Count != 0)
                DispatchAdded(registry.Set, &entity, value, 1);
        }

        /// <summary>
        /// 批量派发 Removed（旧值快照语义）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void DispatchRemoved(List<IComponentObserver> list, Entity* entities, void* oldValuesPtr, int count)
        {
            var snapshot = list.ToArray();
            s_observerDepth++;
            try
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    try { snapshot[i].DispatchRemoved(entities, oldValuesPtr, count); }
                    catch (Exception ex) { RecordObserverException(ex); }
                }
            }
            finally
            {
                s_observerDepth--;
            }
        }

        internal unsafe void DispatchManagedAdded(List<IManagedSharedObserver> list, Entity* entities,
            object[] values, int count)
            => DispatchManaged(list, entities, values, count);

        internal unsafe void DispatchManagedRemoved(List<IManagedSharedObserver> list, Entity* entities,
            object[] values, int count)
            => DispatchManaged(list, entities, values, count);

        private unsafe void DispatchManaged(List<IManagedSharedObserver> list, Entity* entities,
            object[] values, int count)
        {
            if (list.Count == 0 || count <= 0) return;
            var snapshot = list.ToArray();
            s_observerDepth++;
            try
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    try { snapshot[i].Dispatch(entities, values, count); }
                    catch (Exception ex) { RecordObserverException(ex); }
                }
            }
            finally
            {
                s_observerDepth--;
            }
        }

        private void RecordObserverException(Exception ex)
        {
            // 对齐 NativeJobCore.RecordJobException 风格：记录但不中断。
            System.Console.Error.WriteLine($"[Observer] callback threw: {ex}");
        }
    }
}
