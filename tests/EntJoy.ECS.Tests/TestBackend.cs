using System;
using System.Reflection;
using EntJoy.JobSystem;
using EntJoy.JobSystem.Managed;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 使用 ENTJOY_TEST_BACKEND 选择并校验本次测试的调度后端。
    /// native 要求成功加载原生库，managed 强制托管回退。
    /// 未设置时由统一调度器选择后端。
    /// </summary>
    internal static class TestBackend
    {
        private static readonly object Gate = new();
        private static bool _initialized;
        private static bool _forcedManaged;

        public static string Requested { get; } =
            (Environment.GetEnvironmentVariable("ENTJOY_TEST_BACKEND") ?? string.Empty).Trim().ToLowerInvariant();

        private static readonly bool NativeMainThreadAssist =
            (Environment.GetEnvironmentVariable("ENTJOY_TEST_MAIN_ASSIST") ?? "1").Trim() != "0";

        /// <summary>本次运行是否被显式要求走 Managed 回退。</summary>
        public static bool IsForcedManaged => _forcedManaged;

        /// <summary>本次运行实际使用的后端是否为 Native。</summary>
        public static bool IsNative => JobScheduler.IsNative;

        /// <summary>一次性初始化调度器；多次调用幂等（不同测试类共享同一后端）。</summary>
        /// <param name="workers">
        /// worker 数量；&lt;=0 时取 <c>max(2, ProcessorCount-1)</c>：并发类用例（如「兄弟 tile 仍在飞」）
        /// 需要至少 2 个执行槽，否则在 2 核 CI 上会退化成串行而看不到竞争（历史上就因此掩盖过缺陷）。
        /// </param>
        public static void EnsureInitialized(int workers = 0)
        {
            int count = workers > 0 ? workers : Math.Max(2, Environment.ProcessorCount - 1);
            lock (Gate)
            {
                if (_initialized) return;

                switch (Requested)
                {
                    case "":
                        InitializeNative(count);
                        break;

                    case "native":
                        InitializeNative(count);
                        if (!JobScheduler.IsNative)
                            throw new InvalidOperationException(
                                "ENTJOY_TEST_BACKEND=native 已设置，但 NativeDll.dll 未被加载（后端回退到了 Managed）。" +
                                "请先把 NativeDll.dll 放到测试输出目录再运行；这条断言存在的意义就是防止『本以为是 Native 覆盖、实际是 Managed』。");
                        break;
                    case "managed":
                        ForceManaged(count);
                        break;

                    default:
                        throw new InvalidOperationException(
                            $"未知的 ENTJOY_TEST_BACKEND='{Requested}'（可选值：native / managed，或留空）。");
                }

                _initialized = true;
            }
        }

        private static void InitializeNative(int workers)
            => JobScheduler.Initialize(new JobConfig
            {
                Workers = workers,
                MainThreadAssist = NativeMainThreadAssist,
            });

        private static void ForceManaged(int workers)
        {
            if (!NativeJobScheduler.IsNativeAvailable)
            {
                JobScheduler.Initialize(workers);
                _forcedManaged = true;
                return;
            }

            // 强制后端时同步统一入口的生命周期和线程数，保持首次提交的后端选择。
            var prop = typeof(JobScheduler).GetProperty("UseNative", BindingFlags.Static | BindingFlags.NonPublic);
            if (prop == null)
                throw new InvalidOperationException(
                    "无法通过反射设置 JobScheduler.UseNative —— 测试后端强制手段已失效，请更新 TestBackend。");
            prop.SetValue(null, false);

            // ⚠ 还必须切到「回退后端」：ECS 的 chunk 调度是按 `NativeJobScheduler.UseFallback` 选择
            // 纯 C# 采集路径的（ScheduleChunkCore）。只翻 UseNative 会停在混合态 ——
            // 走 native 调度入口但 NativeDll 未初始化，chunk job 静默不执行（实测 Visited=0）。
            var fallbackProp = typeof(NativeJobScheduler).GetProperty(
                "UseFallback", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fallbackProp == null)
                throw new InvalidOperationException(
                    "无法通过反射设置 NativeJobScheduler.UseFallback —— 测试后端强制手段已失效，请更新 TestBackend。");
            fallbackProp.SetValue(null, true);

            int count = workers > 0 ? workers : Math.Max(2, Environment.ProcessorCount - 1);
            var lifecycle = typeof(JobScheduler).GetField("s_lifecycle", BindingFlags.Static | BindingFlags.NonPublic);
            var workerCount = typeof(JobScheduler).GetField("s_workerCount", BindingFlags.Static | BindingFlags.NonPublic);
            if (lifecycle == null || workerCount == null)
                throw new InvalidOperationException("无法同步 JobScheduler 生命周期或线程数，请更新 TestBackend。");
            ManagedJobScheduler.Initialize(count);
            workerCount.SetValue(null, count);
            lifecycle.SetValue(null, Enum.Parse(lifecycle.FieldType, "Running"));
            _forcedManaged = true;

            JobScheduler.EnsureInitialized();
            if (!JobScheduler.IsInitialized || JobScheduler.IsNative || !NativeJobScheduler.UseFallback
                || JobScheduler.WorkerCount != count)
                throw new InvalidOperationException("强制 Managed 失败：调度器状态与请求的后端或线程数不一致。");
        }
    }
}
