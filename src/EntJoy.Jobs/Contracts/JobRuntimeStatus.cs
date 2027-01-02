namespace EntJoy.JobSystem
{
    /// <summary>统一调度器当前实际使用的后端。</summary>
    public enum JobRuntimeBackend
    {
        Uninitialized = 0,
        Native = 1,
        Managed = 2,
    }

    /// <summary>
    /// 调度器运行状态快照，由 <see cref="JobScheduler.GetStatus"/> 返回。
    /// 各字段是调用时刻的观测值；路径与失败文本用于诊断，不参与调度语义。
    /// </summary>
    public sealed class JobRuntimeStatus
    {
        public JobRuntimeBackend Backend { get; internal set; }
        public int WorkerCount { get; internal set; }

        public bool NativeDllFileFound { get; internal set; }
        public bool NativeDllLoaded { get; internal set; }
        public string? NativeDllPath { get; internal set; }
        public uint ExpectedNativeDllAbi { get; internal set; }

        public bool NativeTranspiledLoaded { get; internal set; }
        public string? NativeTranspiledPath { get; internal set; }
        public string? NativeTranspiledHash { get; internal set; }
        public uint ExpectedNativeTranspiledAbi { get; internal set; }
        public bool HasIspcKernels { get; internal set; }

        public bool CanUseTranspiledJobs { get; internal set; }
        public bool CanUseIspcJobs { get; internal set; }
        public long? LiveNativeHandles { get; internal set; }

        public string? LastNativeFailure { get; internal set; }
        public string? LastTranspiledFailure { get; internal set; }

        public override string ToString()
            => $"Backend={Backend} Workers={WorkerCount} " +
               $"NativeDll={(NativeDllLoaded ? NativeDllPath : "not loaded")} " +
               $"NativeTranspiled={(NativeTranspiledLoaded ? NativeTranspiledPath : "not loaded")} " +
               $"LiveNativeHandles={LiveNativeHandles?.ToString() ?? "n/a"}";
    }
}
