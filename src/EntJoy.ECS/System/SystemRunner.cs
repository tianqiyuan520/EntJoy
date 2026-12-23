using System;
using System.Collections.Generic;
using System.Reflection;
using EntJoy.Collections;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    public class SystemRunner
    {
        private readonly World _world;
        private readonly ScheduleGraph _graph = new();
        private readonly Dictionary<Type, ISystem> _systemInstances = new();
        private readonly EventCounter _eventCounter = new();
        private readonly HashSet<JobHandle> _incomingDependencies = new();
        private long _currentFrame;


        // 系统间"读→写"依赖。默认开启：读系统结束后把 outgoing 写进读依赖表，
        //   写系统入站时合并读表 ， [Read(X)] 的 Job 仍在飞时，后续 [Write(X)] 的 Job 必须等它
        //   （消掉唯一的静默竞态：撕裂/陈旧读）。读系统不合并读表 ， 读读仍并行。
        //   显式设置 ReadWriteOrderingEnabled=false 可回退旧行为（读依赖表整体不参与）。
        private bool _readWriteOrdering = true;

        /// <summary>读→写依赖开关（默认安全；测试与嵌入方可显式切换）。</summary>
        public bool ReadWriteOrderingEnabled
        {
            get => _readWriteOrdering;
            set => _readWriteOrdering = value;
        }

        public long CurrentFrame => _currentFrame;
        public EventCounter EventCounter => _eventCounter;

        public SystemRunner(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        public void RegisterSystem<T>() where T : struct, ISystem
        {
            _graph.RegisterSystem<T>();
            _systemInstances[typeof(T)] = default(T);
        }

        public void PrintSchedule() => _graph.PrintSchedule();

        internal System.Collections.Generic.List<System.Collections.Generic.List<SystemSlot>> InspectorLayers()
            => _graph.GetLayers();

        public void Update()
        {
            TempAllocator.EnterFrame();
            try
            {
                _currentFrame++;
                _world.CurrentFrame = _currentFrame;
                var layers = _graph.GetLayers();
                foreach (var layer in layers)
                {
                    foreach (var slot in layer)
                        ExecuteSystem(slot);
                }

                // 等作业写完事件后再交换双缓冲。
                _world.CompletePendingNativeEvents();
                _world.NextFrameEvents();
                _eventCounter.Reset();
                _world.RefreshEventCounter(_eventCounter);
            }
            catch (Exception frameFailure)
            {
                try { TempAllocator.ExitFrame(); }
                catch (Exception resetFailure)
                {
                    throw new AggregateException("Frame update and Temp reset failed.", frameFailure, resetFailure);
                }
                throw;
            }
            TempAllocator.ExitFrame();
        }

        private void ExecuteSystem(SystemSlot slot)
        {
            var runWhenAttr = slot.SystemType.GetCustomAttribute<RunWhenAttribute>();
            if (runWhenAttr != null && _eventCounter.GetCount(runWhenAttr.EventType) == 0)
                return;

            // ISystem 以装箱引用存储：struct 系统的字段修改在 OnUpdate 内写入 box，天然跨帧持久。
            var system = _systemInstances[slot.SystemType];

            var incoming = ComputeIncomingDependency(slot);
            try
            {
                var outgoing = InvokeOnUpdate(system, incoming);
                if (outgoing.Equals(incoming)) return;
                _world.EntityManager.TrackSystemDependency(outgoing, isCombination: false);
                PublishDependencies(slot, outgoing);
            }
            finally
            {
                if (incoming._nativeHandle.IsValid)
                    NativeJobScheduler.Release(incoming._nativeHandle);
            }
        }

        private JobHandle InvokeOnUpdate(ISystem system, JobHandle incoming)
        {
            var previousWorld = World.DefaultWorld;
            var previousContext = SystemExecutionContext.Current;
            var context = new SystemRunContext { EntityManager = _world.EntityManager, Dependency = incoming };
            World.DefaultWorld = _world;
            SystemExecutionContext.Current = context;
            SystemState state = new() { Context = context };
            try
            {
                if (system is ISystemWithState withState)
                {
                    withState.OnUpdate(ref state);
                    return context.Dependency;
                }
                system.OnUpdate();
                return context.Dependency;
            }
            catch (Exception callbackFailure)
            {
                try { SystemDependencyScope.WaitForPending(context.Dependency); }
                catch (Exception completionFailure)
                {
                    throw new AggregateException("System update and scheduled job failed.",
                        callbackFailure, completionFailure);
                }
                throw;
            }
            finally
            {
                SystemExecutionContext.Current = previousContext;
                World.DefaultWorld = previousWorld;
            }
        }

        private void PublishDependencies(SystemSlot slot, JobHandle outgoing)
        {
            var entities = _world.EntityManager;
            foreach (var type in slot.WriteComponents)
            {
                var component = ComponentTypeManager.GetComponentType(type);
                entities.SetLastWriter(component, outgoing);
                if (_readWriteOrdering) entities.ClearLastReader(component);
            }

            if (!_readWriteOrdering) return;
            foreach (var type in slot.ReadComponents)
                if (!slot.WriteComponents.Contains(type))
                    entities.SetLastReader(ComponentTypeManager.GetComponentType(type), outgoing);
        }

        private JobHandle ComputeIncomingDependency(SystemSlot slot)
        {
            var dependencies = _incomingDependencies;
            try
            {
                CollectLastWriters(slot.ReadComponents, dependencies);
                CollectLastWriters(slot.WriteComponents, dependencies);
                if (_readWriteOrdering)
                {
                    foreach (var type in slot.WriteComponents)
                        _world.EntityManager.CollectLastReaders(ComponentTypeManager.GetComponentType(type), dependencies);
                }

                if (dependencies.Count < 2)
                {
                    foreach (var dependency in dependencies) return dependency.RetainForTracking();
                    return default;
                }

                var handles = new JobHandle[dependencies.Count];
                dependencies.CopyTo(handles);
                var combined = JobHandle.CombineDependencies(handles);
                return combined._nativeHandle.IsValid ? combined : TrackCombination(combined);
            }
            finally
            {
                dependencies.Clear();
            }
        }

        private JobHandle TrackCombination(JobHandle handle)
        {
            _world.EntityManager.TrackSystemDependency(handle, isCombination: true);
            return handle;
        }

        private void CollectLastWriters(HashSet<Type> componentTypes, HashSet<JobHandle> dependencies)
        {
            foreach (var type in componentTypes)
            {
                var handle = _world.EntityManager.GetLastWriter(ComponentTypeManager.GetComponentType(type));
                if (!handle.IsNull) dependencies.Add(handle);
            }
        }
    }
}
