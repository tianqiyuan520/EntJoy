using System;
using System.Threading;
using EntJoy.JobSystem.Managed;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// 统一作业调度器：自动选择 Native（C++ Chase-Lev）或 Managed（纯 C# Chase-Lev）执行。
    /// 所有作业调度都通过本类，无需关心后端实现。
    /// </summary>
    public static class JobScheduler
    {
        // 后端选择
        internal static bool UseNative { get; private set; }
        private static bool s_initialized;
        private static bool s_shutDown;
        private static readonly object s_initLock = new();
        // 托管后端的实际工作线程数：Initialize 指定后以此为准，WorkerCount 不再固定报 ProcessorCount-1。
        private static int s_workerCount = Math.Max(1, Environment.ProcessorCount - 1);

        /// <summary>调度器是否已启动（首次提交会自动启动）。</summary>
        public static bool IsInitialized => Volatile.Read(ref s_initialized);

        /// <summary>
        /// 初始化调度器：优先 NativeDll（C++ Chase-Lev），失败则回退 ManagedJobScheduler（纯 C#）。
        /// 初始化序列只有一份（<see cref="NativeJobScheduler.Initialize"/>），本入口显式选 <see cref="SchedulerInitPolicy.AllowFallback"/>：
        /// 回退是这里的既定语义，而原生入口默认要求"库在就必须装载成功"。
        /// </summary>
        public static void Initialize(int numThreads = 0)
        {
            if (Volatile.Read(ref s_initialized)) return;
            lock (s_initLock)
            {
                if (Volatile.Read(ref s_initialized)) return;
                NativeJobScheduler.Initialize(numThreads, SchedulerInitPolicy.AllowFallback);
                UseNative = !NativeJobScheduler.UseFallback;
                s_workerCount = numThreads > 0 ? numThreads : Math.Max(1, Environment.ProcessorCount - 1);
                s_shutDown = false;
                // 最后发布：读到 true 的线程必然看到已确定的后端，否则会派发到错误实现。
                Volatile.Write(ref s_initialized, true);
            }
        }

        /// <summary>首次提交前确保调度器已启动；否则异步作业会静默不执行。</summary>
        public static void EnsureInitialized()
        {
            if (Volatile.Read(ref s_initialized)) return;
            if (Volatile.Read(ref s_shutDown))
                throw new InvalidOperationException(
                    "JobScheduler has been shut down; call Initialize before submitting more jobs.");
            Initialize();
        }

        public static void Shutdown()
        {
            lock (s_initLock)
            {
                Volatile.Write(ref s_initialized, false);
                Volatile.Write(ref s_shutDown, true);
                if (UseNative) NativeJobScheduler.Shutdown();
                else ManagedJobScheduler.Shutdown();
            }
        }

        // IJob
        public static JobHandle Schedule<T>(ref T job, JobHandle dependsOn = default) where T : struct, IJob
        {
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                if (dependsOn._managedHandle.Completion != null)
                    throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
                return new JobHandle(NativeJobScheduler.Schedule(ref job, dependsOn._nativeHandle));
            }
            if (dependsOn._nativeHandle.IsValid)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
            if (dependsOn._managedHandle.Completion != null) return new JobHandle(ManagedJobScheduler.Schedule(ref job, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref job));
        }

        // IJobParallelFor
        public static JobHandle ScheduleParallelFor<T>(ref T job, int length, int innerBatchCount,
            JobHandle dependsOn = default, ClaimPolicy claim = ClaimPolicy.Auto) where T : struct, IJobParallelFor
        {
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                if (dependsOn._managedHandle.Completion != null)
                    throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
                return new JobHandle(NativeJobScheduler.ScheduleParallelFor(ref job, length, innerBatchCount, dependsOn._nativeHandle, claim));
            }
            // 托管回退：无 tile 认领（无共享游标争用问题）⇒ claim 无意义，忽略。
            if (dependsOn._nativeHandle.IsValid)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
            if (dependsOn._managedHandle.Completion != null) return new JobHandle(ManagedJobScheduler.Schedule(ref job, length, innerBatchCount, dependsOn._managedHandle));
            return new JobHandle(ManagedJobScheduler.Schedule(ref job, length, innerBatchCount));
        }

        // IJobFor
        /// <summary>调度 IJobFor（串行 for 循环）。</summary>
        public static JobHandle ScheduleFor<T>(ref T job, int length,
            JobHandle dependsOn = default) where T : struct, IJobFor
        {
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                if (dependsOn._managedHandle.Completion != null)
                    throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
                return new JobHandle(NativeJobScheduler.ScheduleFor(ref job, length, dependsOn._nativeHandle));
            }
            if (dependsOn._nativeHandle.IsValid)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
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
            JobScheduler.EnsureInitialized();
            if (UseNative)
            {
                if (dependsOn._managedHandle.Completion != null)
                    throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
                return new JobHandle(NativeJobScheduler.ScheduleParallelForBatch(ref job, arrayLength, batchSize, dependsOn._nativeHandle, claim));
            }
            if (dependsOn._nativeHandle.IsValid)
                throw new InvalidOperationException("Native and Managed job handles cannot be mixed.");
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

        /// <summary>启动原生调试 GUI（仅 Native 后端可用，Managed 后端 no-op）。</summary>
        public static void LaunchDebuggerGUI() { if (UseNative) NativeJobScheduler.LaunchDebuggerGUI(); }
    }
}
