using System;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    /// <summary>一次系统执行的共享依赖状态；SystemState 与线程静态上下文指向同一对象。</summary>
    internal sealed class SystemRunContext
    {
        internal EntityManager? EntityManager;
        internal JobHandle Dependency;

        internal void SetExplicitDependency(JobHandle value)
        {
            // 与旧语义一致：赋 default 不删除已隐式调度的作业（要等待并清空请用 CompleteDependency）。
            if (!value.HasNativeHandle && !value.HasManagedHandle) return;
            if (!Dependency.HasNativeHandle && !Dependency.HasManagedHandle) { Dependency = value; return; }
            if (Dependency.Equals(value)) return;
            var combined = JobHandle.CombineDependencies(Dependency, value);
            if (!combined.Equals(Dependency) && !combined.Equals(value) && EntityManager != null)
                EntityManager.TrackSystemDependency(combined, isCombination: true);
            Dependency = combined;
        }
    }

    /// <summary>
    /// 系统执行上下文（线程静态）：SystemRunner 执行系统时写入，系统内调度的 Job
    /// 自动继承并回写 Dependency。OnUpdate 同步执行，ThreadStatic 足够；不支持嵌套 Update。
    /// </summary>
    internal static class SystemExecutionContext
    {
        [ThreadStatic] private static SystemRunContext? _current;

        internal static SystemRunContext? Current
        {
            get => _current;
            set => _current = value;
        }

        internal static EntityManager? EntityManager
        {
            get => _current?.EntityManager;
            set
            {
                if (value == null)
                {
                    if (_current != null) _current.EntityManager = null;
                    return;
                }
                _current ??= new SystemRunContext();
                _current.EntityManager = value;
            }
        }

        internal static JobHandle Dependency
        {
            get => _current?.Dependency ?? default;
            set
            {
                if (_current != null) _current.Dependency = value;
            }
        }
    }
}
