using System.Collections.Generic;
using EntJoy.JobSystem;

string mode = args.Length == 0 ? "preset" : args[0];
// 61 不在任何 CI/开发机的默认 worker 数附近，避免默认档与"采纳了环境变量"偶然同值。
Environment.SetEnvironmentVariable("ENTJOY_JOB_WORKERS", "61");
Environment.SetEnvironmentVariable("ENTJOY_MAIN_ASSIST", "1");
Environment.SetEnvironmentVariable("ENTJOY_JOB_COST_CACHE", "0");
Environment.SetEnvironmentVariable("ENTJOY_DIAG_TIMING", "1");

void Expect(string setting, string expected)
{
    string actual = NativeJobScheduler.GetNativeSetting(setting);
    if (actual != expected)
        throw new InvalidOperationException($"{setting}: expected '{expected}', got '{actual}'");
}

if (mode == "preset")
{
    JobScheduler.Initialize(new JobConfig
    {
        Workers = 2,
        MainThreadAssist = true,
        WorkerAffinity = true,
        TimingDiagnostics = true,
        ClaimSpan = 0,
        ClaimBatch = 0,
        ClaimAdapt = false,
    });
    if (JobScheduler.WorkerCount != 2)
        throw new InvalidOperationException($"preset workers: {JobScheduler.WorkerCount}");
    Expect("ENTJOY_JOB_WORKERS", "2");
    Expect("ENTJOY_MAIN_ASSIST", "1");
    Expect("ENTJOY_WORKER_AFFINITY", "1");
    Expect("ENTJOY_DIAG_TIMING", "1");
    Expect("ENTJOY_CLAIM_SPAN", "0");
    Expect("ENTJOY_CLAIM_BATCH", "0");
    Expect("ENTJOY_CLAIM_ADAPT", "0");
    Expect("ENTJOY_JOB_COST_CACHE", "1");
}
else if (mode == "override")
{
    JobScheduler.Initialize(new JobConfig
    {
        Workers = 2,
        MainThreadAssist = false,
        NativeSettings = new Dictionary<string, string>
        {
            ["ENTJOY_JOB_WORKERS"] = "1",
            ["ENTJOY_MAIN_ASSIST"] = "1",
            ["ENTJOY_JOB_COST_CACHE"] = "0",
            ["ENTJOY_CLAIM_SPAN"] = "64",
        },
    });
    if (JobScheduler.WorkerCount != 1)
        throw new InvalidOperationException($"override workers: {JobScheduler.WorkerCount}");
    Expect("ENTJOY_MAIN_ASSIST", "1");
    Expect("ENTJOY_JOB_COST_CACHE", "0");
    Expect("ENTJOY_CLAIM_SPAN", "64");
}
else
{
    JobScheduler.Initialize(new JobConfig());
    if (JobScheduler.WorkerCount == 61)
        throw new InvalidOperationException("environment worker count was adopted");
    Expect("ENTJOY_MAIN_ASSIST", "0");
    Expect("ENTJOY_JOB_COST_CACHE", "1");
    Expect("ENTJOY_DIAG_TIMING", "0");
}

JobScheduler.Shutdown();
Console.WriteLine($"PASS JobConfigPrecedence:{mode}");
