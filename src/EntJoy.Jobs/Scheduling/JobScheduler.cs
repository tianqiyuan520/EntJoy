using System;
using System.Threading;
using EntJoy.JobSystem.Managed;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 统一作业调度器：自动选择 Native 或 Managed 后端执行。
    /// 所有作业调度都通过本类，无需关心后端实现。
    /// </summary>
    public static class JobScheduler
    {
        // 后端选择
        internal static bool UseNative { get; private set; }
        private enum Lifecycle { Uninitialized, Running, Stopping, Stopped }
        private static volatile Lifecycle s_lifecycle;
        private static readonly object s_initLock = new();
        // 托管后端的实际工作线程数：Initialize 指定后以此为准，WorkerCount 不再固定报 ProcessorCount-1。
        private static int s_workerCount = Math.Max(1, Environment.ProcessorCount - 1);

        /// <summary>调度器是否已启动（首次提交会自动启动）。</summary>
        public static bool IsInitialized => s_lifecycle == Lifecycle.Running;

        /// <summary>
        /// 初始化调度器：优先 NativeDll（C++ Chase-Lev），失败则回退 ManagedJobScheduler（纯 C#）。
        /// 初始化序列只有一份（<see cref="NativeJobScheduler.Initialize"/>），本入口显式选 <see cref="SchedulerInitPolicy.AllowFallback"/>：
        /// 回退是这里的既定语义，而原生入口默认要求"库在就必须装载成功"。
        /// </summary>
        public static void Initialize(int numThreads = 0)
        {
            if (IsInitialized) return;
            lock (s_initLock)
            {
                if (s_lifecycle == Lifecycle.Stopping)
                    throw new InvalidOperationException("JobScheduler is shutting down.");
                if (!IsInitialized) InitializeCore(numThreads);
            }
        }

        private static void InitializeCore(int numThreads, int fallbackWorkers = 0, bool presetsApplied = false)
        {
            if (!presetsApplied) ApplyDefaultPresets();
            NativeJobScheduler.Initialize(numThreads, SchedulerInitPolicy.AllowFallback, fallbackWorkers);
            UseNative = !NativeJobScheduler.UseFallback;
            s_workerCount = UseNative
                ? NativeJobScheduler.JobWorkerCount
                : fallbackWorkers > 0 ? fallbackWorkers
                : numThreads > 0 ? numThreads : Math.Max(1, Environment.ProcessorCount - 1);
            s_lifecycle = Lifecycle.Running;
        }

        /// <summary>
        /// 按配置初始化：JobConfig 字段是预设基线，NativeSettings 按键覆盖；两者都在原生冻结前写入。
        /// 后端选择与 <see cref="Initialize(int)"/> 一致（Native 优先，失败回退 Managed）。
        /// </summary>
        public static void Initialize(JobConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            lock (s_initLock)
            {
                if (IsInitialized) return;
                if (s_lifecycle == Lifecycle.Stopping)
                    throw new InvalidOperationException("JobScheduler is shutting down.");
                // JobConfig 的字段是预设基线；NativeSettings 在其上按键覆盖，二者都在原生冻结前写入。
                ApplyJobConfigPresets(config);
                ApplyNativeSettings(config);
                InitializeCore(0, config.Workers, presetsApplied: true);
                if (UseNative) ApplyRuntimeConfig(config);
            }
        }

        private static void ConfigureBoolPreset(string name, bool value)
            => NativeJobScheduler.ConfigureNativeSetting(name, value ? "1" : "0");

        private static void ApplyDefaultPresets()
        {
            ConfigureBoolPreset("ENTJOY_JOB_COST_CACHE", NativeJobScheduler.JobCostCacheEnabled);
            ConfigureBoolPreset("ENTJOY_MAIN_ASSIST", false);
        }

        private static void ApplyJobConfigPresets(JobConfig config)
        {
            NativeJobScheduler.ConfigureNativeSetting("ENTJOY_JOB_WORKERS", config.Workers.ToString());
            ConfigureBoolPreset("ENTJOY_MAIN_ASSIST", config.MainThreadAssist);
            ConfigureBoolPreset("ENTJOY_WORKER_AFFINITY", config.WorkerAffinity);
            ConfigureBoolPreset("ENTJOY_DIAG_TIMING", config.TimingDiagnostics);
            ConfigureBoolPreset("ENTJOY_JOB_COST_CACHE", NativeJobScheduler.JobCostCacheEnabled);
            if (config.ClaimSpan.HasValue)
                NativeJobScheduler.ConfigureNativeSetting("ENTJOY_CLAIM_SPAN", config.ClaimSpan.Value.ToString());
            if (config.ClaimBatch.HasValue)
                NativeJobScheduler.ConfigureNativeSetting("ENTJOY_CLAIM_BATCH", config.ClaimBatch.Value.ToString());
            if (config.ClaimAdapt.HasValue)
                ConfigureBoolPreset("ENTJOY_CLAIM_ADAPT", config.ClaimAdapt.Value);
        }

        private static void ApplyNativeSettings(JobConfig config)
        {
            if (config.NativeSettings == null) return;
            foreach (var setting in config.NativeSettings)
                NativeJobScheduler.ConfigureNativeSetting(setting.Key, setting.Value);
        }

        private static void ApplyRuntimeConfig(JobConfig config)
        {
            NativeJobScheduler.SetGuidedEnabled(config.Guided);
            if (config.Guided)
                NativeJobScheduler.SetGuidedTuning(config.GuidedK, config.GuidedFloor);
        }

        /// <summary>首次提交前确保调度器已启动；否则异步作业会静默不执行。</summary>
        public static void EnsureInitialized()
        {
            if (IsInitialized) return;
            lock (s_initLock)
            {
                if (s_lifecycle == Lifecycle.Uninitialized) InitializeCore(0);
                else if (!IsInitialized)
                    throw new InvalidOperationException(
                        "JobScheduler has been shut down or is shutting down; call Initialize once shutdown completes.");
            }
        }

        public static void Shutdown()
        {
            lock (s_initLock)
            {
                if (s_lifecycle == Lifecycle.Stopping || s_lifecycle == Lifecycle.Stopped) return;
                if (UseNative ? !NativeJobCore.CanShutdown() : !ManagedJobScheduler.CanShutdown()) return;
                s_lifecycle = Lifecycle.Stopping;
            }
            bool stopped = false;
            try
            {
                stopped = UseNative ? NativeJobCore.SafeShutdown() : ManagedJobScheduler.TryShutdown();
            }
            finally
            {
                s_lifecycle = stopped ? Lifecycle.Stopped : Lifecycle.Running;
            }
        }

        // IJob
        public static JobHandle Schedule<T>(ref T job, JobHandle dependsOn = default) where T : struct, IJob
        {
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                dependsOn.ValidateScheduleDependency(nativeBackend: true);
                return new JobHandle(NativeJobScheduler.Schedule(ref job, dependsOn._nativeHandle));
            }
            dependsOn.ValidateScheduleDependency(nativeBackend: false);
            if (dependsOn._managedHandle.Completion != null) return new JobHandle(ManagedJobScheduler.Schedule(ref job, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref job));
        }

        // IJobParallelFor
        public static JobHandle ScheduleParallelFor<T>(ref T job, int length, int innerBatchCount,
            JobHandle dependsOn = default, ClaimPolicy claim = ClaimPolicy.Auto) where T : struct, IJobParallelFor
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (innerBatchCount == int.MinValue) throw new ArgumentOutOfRangeException(nameof(innerBatchCount));
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                dependsOn.ValidateScheduleDependency(nativeBackend: true);
                return new JobHandle(NativeJobScheduler.ScheduleParallelFor(ref job, length, innerBatchCount, dependsOn._nativeHandle, claim));
            }
            dependsOn.ValidateScheduleDependency(nativeBackend: false);
            if (dependsOn._managedHandle.Completion != null) return new JobHandle(ManagedJobScheduler.Schedule(ref job, length, innerBatchCount, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref job, length, innerBatchCount));
        }

        // IJobFor
        /// <summary>调度 IJobFor（串行 for 循环）。</summary>
        public static JobHandle ScheduleFor<T>(ref T job, int length,
            JobHandle dependsOn = default) where T : struct, IJobFor
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                dependsOn.ValidateScheduleDependency(nativeBackend: true);
                return new JobHandle(NativeJobScheduler.ScheduleFor(ref job, length, dependsOn._nativeHandle));
            }
            dependsOn.ValidateScheduleDependency(nativeBackend: false);
            // 托管路径：顺序包装器，避免 ManagedJobScheduler 的 IJobParallelFor 约束冲突
            var wrapper = new SequentialForJob<T> { Job = job, Length = length };
            if (dependsOn._managedHandle.Completion != null)
                return new JobHandle(ManagedJobScheduler.Schedule(ref wrapper, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref wrapper));
        }

        // IJobParallelForBatch
        public static JobHandle ScheduleBatch<T>(ref T job, int arrayLength, int batchSize,
            JobHandle dependsOn = default, ClaimPolicy claim = ClaimPolicy.Auto) where T : struct, IJobParallelForBatch
        {
            if (arrayLength < 0) throw new ArgumentOutOfRangeException(nameof(arrayLength));
            if (batchSize == int.MinValue) throw new ArgumentOutOfRangeException(nameof(batchSize));
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                dependsOn.ValidateScheduleDependency(nativeBackend: true);
                return new JobHandle(NativeJobScheduler.ScheduleParallelForBatch(ref job, arrayLength, batchSize, dependsOn._nativeHandle, claim));
            }
            dependsOn.ValidateScheduleDependency(nativeBackend: false);
            var wrapper = new SequentialBatchJob<T> { Job = job, Length = arrayLength, BatchSize = batchSize };
            if (dependsOn._managedHandle.Completion != null)
                return new JobHandle(ManagedJobScheduler.Schedule(ref wrapper, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref wrapper));
        }

        // 托管回退：顺序包装器（IJob 包装，避免 ManagedJobScheduler 泛型约束冲突）
        private struct SequentialForJob<T> : IJob where T : struct, IJobFor
        {
            public T Job; public int Length;
            public void Execute() { for (int i = 0; i < Length; i++) Job.Execute(i); }
        }
        private struct SequentialBatchJob<T> : IJob where T : struct, IJobParallelForBatch
        {
            public T Job; public int Length, BatchSize;
            public void Execute()
            {
                int step = NormalizeBatchSize(BatchSize);
                for (int b = 0; b < Length;)
                {
                    int count = Math.Min(step, Length - b);
                    Job.Execute(b, count);
                    b += count;
                }
            }
        }

        private static int NormalizeBatchSize(int batchSize)
        {
            if (batchSize == int.MinValue) return 1;
            return Math.Max(1, Math.Abs(batchSize));
        }

        // 状态查询
        public static int WorkerCount => UseNative
            ? NativeJobScheduler.JobWorkerCount
            : s_workerCount;
        public static void PrewakeWorkersOnce() { if (UseNative) NativeJobScheduler.PrewakeWorkersOnce(); }

        /// <summary>当前是否为 Native 后端（C++ Chase-Lev）。</summary>
        public static bool IsNative => UseNative;

        /// <summary>
        /// 当前统一调度器的结构化运行状态：实际后端、线程数、原生库/转译模块加载情况、
        /// 最近一次原生失败原因与存活原生句柄数。未初始化时后端为 Uninitialized。
        /// </summary>
        public static JobRuntimeStatus GetStatus()
        {
            if (s_lifecycle != Lifecycle.Running)
                return NativeJobCore.BuildRuntimeStatus(JobRuntimeBackend.Uninitialized, 0);
            return NativeJobCore.BuildRuntimeStatus(
                UseNative ? JobRuntimeBackend.Native : JobRuntimeBackend.Managed, WorkerCount);
        }

        /// <summary>启动原生调试 GUI（仅 Native 后端可用，Managed 后端 no-op）。</summary>
        public static void LaunchDebuggerGUI() { if (UseNative) NativeJobScheduler.LaunchDebuggerGUI(); }
    }
}
