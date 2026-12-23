using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace EntJoy.JobSystem
{
    /// <summary>
    /// C# 侧调度分段诊断（调用 Enable 显式开启）：攒满一个窗口后只打印一次。诊断打印落在
    /// schedule+complete 的计时区之内，控制台/重定向输出的单次成本远高于一次调度 ⇒ 逐次打印会把 chunk 派发的读数
    /// 放大一个量级。按 series 独立计窗：满窗时打印一次汇总（n / mean / p50 / min / max）并永久关闭该 series，
    /// 被污染的至多是"满窗那一次"调度；默认关闭时各入口在 JIT 后只有一次静态 bool 读 + 早退。
    /// </summary>
    public static class CSharpPhaseDiag
    {
        /// <summary>每个 series 的采样窗口：攒满即打印一次汇总并开启下一窗。
        /// 窗口越大，被打印污染的那一次调度占比越小（1024 ⇒ 0.1%）。</summary>
        public static int WindowSize { get; private set; } = 1024;

        /// <summary>最多打印多少个窗口（防长跑刷屏）。</summary>
        public const int MaxWindows = 8;

        private static volatile bool s_enabled;

        /// <summary>是否已通过 <see cref="Enable"/> 显式开启。</summary>
        public static bool Enabled => s_enabled;

        private static bool s_exitHooked;

        /// <summary>显式开启调度分段诊断。</summary>
        public static void Enable(int windowSize = 1024)
        {
            if (windowSize <= 0) throw new ArgumentOutOfRangeException(nameof(windowSize));
            WindowSize = windowSize;
            if (!s_exitHooked)
            {
                s_exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += static (_, __) => Flush();
            }
            s_enabled = true;
        }

        /// <summary>显式关闭调度分段诊断。</summary>
        public static void Disable() => s_enabled = false;

        private sealed class Series
        {
            public readonly List<double> Samples = new();
            public int Windows;
        }

        private static readonly Dictionary<string, Series> s_series = new();
        private static readonly long s_freq = Stopwatch.Frequency;

        /// <summary>单调时间戳（未启用时调用方不应调用；启用后用于分段计时）。</summary>
        public static long Now() => Stopwatch.GetTimestamp();

        /// <summary>把两个时间戳换算成微秒。</summary>
        public static double Us(long fromTicks, long toTicks) => (toTicks - fromTicks) * 1_000_000.0 / s_freq;

        /// <summary>该 series 是否仍在采样（窗口数未用尽）。</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static bool Sampling(string series) => Enabled && SamplingEnabled(series);

        private static bool SamplingEnabled(string series)
        {
            lock (s_series)
                return !s_series.TryGetValue(series, out var s) || s.Windows < MaxWindows;
        }

        /// <summary>追加一个样本；满窗时打印一次汇总并开启下一窗。</summary>
        public static void Add(string series, double us)
        {
            if (!Enabled) return;
            string? line = null;
            lock (s_series)
            {
                if (!s_series.TryGetValue(series, out var s))
                {
                    s = new Series();
                    s_series[series] = s;
                }
                if (s.Windows >= MaxWindows) return;
                s.Samples.Add(us);
                if (s.Samples.Count >= WindowSize)
                {
                    s.Windows++;
                    line = Format(series, s.Samples, s.Windows);
                    s.Samples.Clear();
                }
            }
            // 打印放在锁外：既不拖长临界区，也不让其它 series 的采样被本 series 的 I/O 挡住。
            if (line != null) Console.WriteLine(line);
        }

        /// <summary>冲刷所有 series 的当前未满窗（进程退出前 / 手动诊断用）。</summary>
        public static void Flush()
        {
            if (!Enabled) return;
            List<string> lines = new();
            lock (s_series)
            {
                foreach (var kv in s_series)
                {
                    if (kv.Value.Samples.Count == 0 || kv.Value.Windows >= MaxWindows) continue;
                    kv.Value.Windows++;
                    lines.Add(Format(kv.Key, kv.Value.Samples, kv.Value.Windows));
                    kv.Value.Samples.Clear();
                }
            }
            foreach (var l in lines) Console.WriteLine(l);
        }

        /// <summary>清空全部 series（测试用）。</summary>
        public static void Reset()
        {
            lock (s_series) s_series.Clear();
        }

        private static string Format(string series, List<double> xs, int window)
        {
            var sorted = new List<double>(xs);
            sorted.Sort();
            double total = 0;
            foreach (var v in sorted) total += v;
            double mean = total / sorted.Count;
            double p50 = sorted[sorted.Count / 2];
            return $"[CPHS] {series} win{window}: n={sorted.Count} mean={mean:F2}us p50={p50:F2}us min={sorted[0]:F2} max={sorted[sorted.Count - 1]:F2} total={total:F1}us";
        }
    }
}
