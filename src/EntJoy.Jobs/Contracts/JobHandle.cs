using System;
using System.Runtime.CompilerServices;
using EntJoy.JobSystem.Managed;

namespace EntJoy.JobSystem
{
/// <summary>
/// 作业句柄，支持 C++ 原生（NativeJobScheduler）和纯 C#（ManagedJobScheduler）双后端。
/// 当 NativeDll 不可用时自动回退 ManagedJobScheduler，句柄统一。
/// </summary>
public struct JobHandle : IEquatable<JobHandle>
{
    // 由 NativeTranspiler 生成的绑定代码直接读取；IVT 覆盖不到未知消费方程序集，不得收紧为 internal。
    public NativeJobHandle _nativeHandle;
    internal ManagedJobHandle _managedHandle;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public JobHandle(NativeJobHandle nativeHandle) => _nativeHandle = nativeHandle;

    internal JobHandle(ManagedJobHandle managedHandle) => _managedHandle = managedHandle;

    public readonly bool Equals(JobHandle other)
        => _nativeHandle.Equals(other._nativeHandle)
            && ReferenceEquals(_managedHandle.Completion, other._managedHandle.Completion)
            && _managedHandle.Gen == other._managedHandle.Gen
            && _managedHandle.Epoch == other._managedHandle.Epoch;

    public override readonly bool Equals(object obj) => obj is JobHandle other && Equals(other);

    public override readonly int GetHashCode()
        => HashCode.Combine(_nativeHandle,
            _managedHandle.Completion == null ? 0 : RuntimeHelpers.GetHashCode(_managedHandle.Completion),
            _managedHandle.Gen, _managedHandle.Epoch);

    public bool IsCompleted
    {
        get
        {
            if (_managedHandle.Completion != null) return _managedHandle.IsCompleted;
            if (!_nativeHandle.IsValid) return true;
            return NativeJobScheduler.IsCompleted(_nativeHandle);
        }
    }

    /// <summary>是否为空句柄（default(JobHandle)，两个后端均无有效依赖）。</summary>
    public bool IsNull => !_nativeHandle.IsValid && _managedHandle.Completion == null;

    internal readonly bool HasNativeHandle => _nativeHandle.Slot != IntPtr.Zero;

    internal readonly bool HasManagedHandle => _managedHandle.Completion != null;

    /// <summary>调度前校验依赖句柄属于当前后端且仍然有效，失效句柄不得降级为无依赖。</summary>
    // 生成绑定绕过 JobScheduler 的统一入口时也必须调用（原生节点只携带 _nativeHandle，
    // 不能把托管句柄静默当作无依赖）；公开供生成代码调用。
    public readonly void ValidateScheduleDependency(bool nativeBackend)
    {
        if (HasNativeHandle && HasManagedHandle)
            throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
        if (nativeBackend)
        {
            if (HasManagedHandle)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
            if (HasNativeHandle && !_nativeHandle.IsValid)
                throw new InvalidOperationException("The dependsOn handle is no longer valid; it was already completed or released.");
            return;
        }
        if (HasNativeHandle)
            throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
    }

    internal JobHandle RetainForTracking()
    {
        if (_managedHandle.Completion != null) return this;
        if (!_nativeHandle.IsValid) return default;
        return new JobHandle(NativeHandleStorage.Duplicate(_nativeHandle));
    }

    public void Complete()
    {
        if (_managedHandle.Completion != null) { _managedHandle.Complete(); return; }
        if (!_nativeHandle.IsValid) return;
        NativeJobScheduler.Complete(ref _nativeHandle);
    }

    public static JobHandle CombineDependencies(params JobHandle[] handles)
        => CombineDependencies((ReadOnlySpan<JobHandle>)handles);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static JobHandle CombineDependencies(ReadOnlySpan<JobHandle> handles)
    {
        if (handles.IsEmpty) return default;
        int nativeCount = 0;
        bool hasManaged = false;
        for (int i = 0; i < handles.Length; i++)
        {
            // Slot != 0 means the caller supplied a native dependency. Keep
            // stale generations in the input so Combine can reject them
            // instead of silently turning the dependency list into empty.
            if (handles[i]._nativeHandle.Slot != IntPtr.Zero) nativeCount++;
            if (handles[i]._managedHandle.Completion != null) hasManaged = true;
        }
        if (nativeCount != 0 && hasManaged)
            throw new InvalidOperationException("Native and Managed job handles cannot be combined.");
        if (nativeCount == 0 && !hasManaged) return default;
        if (!hasManaged) return new JobHandle(NativeHandleStorage.Combine(handles, default, nativeCount));
        // 混合/托管后端：合并所有 Completed 的 handle
        ManagedJobHandle? first = null;
        var managed = new ManagedJobHandle[handles.Length];
        for (int i = 0; i < handles.Length; i++)
        {
            if (handles[i]._managedHandle.Completion != null) { managed[i] = handles[i]._managedHandle; first ??= managed[i]; }
        }
        if (first.HasValue) return new JobHandle(ManagedJobHandle.CombineDependencies(managed));
        return default;
    }

    public static JobHandle CombineDependencies(JobHandle handle)
    {
        if (handle._managedHandle.Completion != null) return CombineDependencies(new[] { handle });
        return new JobHandle(NativeJobScheduler.CombineDependencies(handle._nativeHandle));
    }

    public static JobHandle CombineDependencies(JobHandle first, JobHandle second)
    {
        if (first._managedHandle.Completion != null || second._managedHandle.Completion != null)
            return CombineDependencies(new[] { first, second });
        Span<NativeJobHandle> handles = stackalloc NativeJobHandle[2] { first._nativeHandle, second._nativeHandle };
        return new JobHandle(NativeJobScheduler.CombineDependencies(handles));
    }

    public static JobHandle CombineDependencies(JobHandle first, JobHandle second, JobHandle third)
    {
        if (first._managedHandle.Completion != null || second._managedHandle.Completion != null || third._managedHandle.Completion != null)
            return CombineDependencies(new[] { first, second, third });
        Span<NativeJobHandle> handles = stackalloc NativeJobHandle[3] { first._nativeHandle, second._nativeHandle, third._nativeHandle };
        return new JobHandle(NativeJobScheduler.CombineDependencies(handles));
    }
}
}
