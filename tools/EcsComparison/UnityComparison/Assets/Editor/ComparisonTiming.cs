using System;
using System.Diagnostics;

public static class ComparisonTiming
{
    public const int Warmup = 50;
    public const int Samples = 12;
    public const int Repetitions = 8192;
    // 分层编译的最终档由后台重编译产出，就绪时刻按墙钟计，与调用次数无关；
    // 只按次数预热时首个取样窗口会跨在换档中途，同一段代码在慢/快两档之间随机落。
    public const int SteadyStateMs = 500;

    // 预热次数由墙钟决定，调用方无法再按固定次数记账；这里把实际执行次数暴露出来，
    // 供测量后的结果校验使用（否则每次都会少算墙钟预热那一段）。
    public static int LastWallClockRuns { get; private set; }
    public static int LastTotalRuns { get; private set; }

    public static double[] Measure(Action run)
        => Measure(run, Warmup, Repetitions);

    public static double[] Measure(Action run, int warmup, int repetitions)
    {
        for (int i = 0; i < warmup; i++) run();
        var settle = Stopwatch.StartNew();
        int wallClock = 0;
        while (settle.ElapsedMilliseconds < SteadyStateMs) { run(); wallClock++; }
        settle.Stop();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
        var times = new double[Samples];
        for (int sample = 0; sample < times.Length; sample++)
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < repetitions; i++) run();
            timer.Stop();
            times[sample] = timer.Elapsed.TotalMilliseconds * 1000 / repetitions;
        }
        LastWallClockRuns = wallClock;
        LastTotalRuns = warmup + wallClock + Samples * repetitions;
        return times;
    }

    public static string Describe(double[] times)
        => Describe(times, Repetitions);

    public static string Describe(double[] times, int repetitions)
    {
        double sum = 0;
        foreach (double time in times) sum += time;
        Array.Sort(times);
        return $"mean_us={sum / times.Length:F3} median_us={(times[5] + times[6]) / 2:F3} min_us={times[0]:F3} max_us={times[11]:F3} samples={Samples} repetitions={repetitions} values_us={string.Join(",", Array.ConvertAll(times, t => t.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))}";
    }
}
