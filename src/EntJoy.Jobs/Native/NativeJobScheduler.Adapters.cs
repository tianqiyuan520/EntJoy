using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace EntJoy.JobSystem
{
    public static unsafe partial class NativeJobScheduler
    {
    // Job 字段写入器注册表（为非 blittable 结构）
    public unsafe delegate void JobFieldWriter<T>(byte* dst, ref T job) where T : struct;
    // 生成类型的静态构造可能在并发线程首次触发：注册表必须自身线程安全。
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Delegate> s_jobFieldWriters = new();

    /// <summary>注册 Job 字段显式写入器（由 NativeTranspiler 生成代码在 NativeExports 静态构造时调用）</summary>
    public static void RegisterJobFieldWriter(Type type, Delegate writer) => s_jobFieldWriters[type] = writer;

    internal static bool TryGetJobFieldWriter(Type type, out Delegate writer) => s_jobFieldWriters.TryGetValue(type, out writer);

    /// <summary>逐 job 的接线明细默认静默（一个工程几十到上百行）；=1 时逐条输出。</summary>
    private static readonly bool s_verboseNativeBind =
        Environment.GetEnvironmentVariable("ENTJOY_DIAG_NATIVE_BIND") == "1";

    // 按 job 名的批表绑定
    /// <summary>
    /// 把 `ENTJOY_JOB_BATCH_BY_NAME` 里按 job 名登记的批表槽位绑定到该 job 实际派发用的函数指针。
    /// 由转译器生成的绑定在 `NativeExports` 静态构造里逐个 job 调用（`funcPtr` = 该 job 交给
    /// `ScheduleRaw` / `ScheduleParallelForBatchRaw` 的那个指针，单任务形与批形各取本形）。
    /// 名字取 <see cref="Type.Name"/>、指针取托管自己派发用的值 ⇒ 不依赖任何 C++ 符号命名规则/命名空间/模块，
    /// 因而不需要拼导出名或扫 PE 导出表。绑定在静态构造期完成 ⇒ 批表在任何派发之前就是终态，派发路径对表只读。
    /// </summary>
    public static void BindNativeJobBatchName(Type type, IntPtr funcPtr)
    {
        if (type == null || funcPtr == IntPtr.Zero) return;
        int matched = NativeJobCore.JobSystem_BindBatchName(type.Name, funcPtr);
        if (!s_batchNameBannerDone)
        {
            s_batchNameBannerDone = true;
            if (s_verboseNativeBind)
                Console.Error.WriteLine(
                    "[NATIVEJOB] batch-by-name binding: wired (name = managed Type.Name -> the exact dispatch function pointer)");
        }
        // 只有该名字确实出现在 `ENTJOY_JOB_BATCH_BY_NAME` 里时才打（默认档零噪声）；同时给出所绑指针，
        // 自证"绑的就是派发用的那个指针"而不是一个靠命名规则猜出来的符号。
        if (matched > 0)
            Console.Error.WriteLine(
                $"[NATIVEJOB] batch-by-name bound: {type.Name} -> 0x{funcPtr.ToInt64():X} (ENTJOY_JOB_BATCH_BY_NAME entry)");
    }

    private static bool s_batchNameBannerDone;
    }
}
