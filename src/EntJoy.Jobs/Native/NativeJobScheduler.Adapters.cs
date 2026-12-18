using System;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    public static unsafe partial class NativeJobScheduler
    {
    /// <summary>保护绑定解析和调用，或解析和提交作业，所使用的模块。</summary>
    public static NativeExportScope EnterNativeExports(bool registration = false)
    {
        NativeJobCore.EnterNativeExports(registration);
        return new NativeExportScope(true);
    }

    public static void ValidateNativeExport(string name) => NativeJobCore.ValidateNativeExport(name);
    public static void ValidateNativeBindings(ulong fingerprint) => NativeJobCore.ValidateNativeBindings(fingerprint);

    /// <summary>供原生绑定校验 CLR 值布局。</summary>
    public static int GetManagedValueAlignment<T>() where T : unmanaged => ValueAlignment<T>.Bytes;

    public static void RunNativeBatch(IntPtr function, void* context, int count, int start = 0)
        => NativeJobCore.RunNativeBatch(function, context, start, count);

    public static void RunNativeSingleChecked(IntPtr function, void* context)
        => NativeJobCore.RunNativeSingleChecked(function, context);

    public static void ThrowNativeExecutionError(byte* error)
    {
        if (error != null) throw NativeJobCore.ReadExecutionError(error);
    }

    public static void RecordNativeCallbackFailure(Exception error)
        => NativeJobCore.RecordJobException(NativeJobCore.CurrentBatchId, error);

    public ref struct NativeExportScope
    {
        private bool _active;
        internal NativeExportScope(bool active) => _active = active;
        public void Dispose()
        {
            if (!_active) return;
            _active = false;
            NativeJobCore.ExitNativeExports();
        }
    }

    public struct NativeExportSlot
    {
        private NativeJobCore.ExportBinding? _binding;
        public IntPtr Get(string name) => NativeJobCore.GetNativeExportPtr(name);
        public IntPtr GetScoped(string name) => GetScoped(name, checkedEntry: false);
        public IntPtr GetScoped(string name, bool checkedEntry) => NativeJobCore.ResolveNativeExport(name, ref _binding, checkedEntry);
    }

    // Job 字段写入器注册表（为非 blittable 结构）
    public unsafe delegate void JobFieldWriter<T>(byte* dst, ref T job) where T : struct;

    /// <summary>注册 Job 字段显式写入器（由 NativeTranspiler 生成代码在 NativeExports 静态构造时调用）</summary>
    public static void RegisterJobFieldWriter(Type type, Delegate writer) => RegisterJobFieldWriter(type, writer, 0);

    public static void RegisterJobFieldWriter(Type type, Delegate writer, int size) => NativeJobCore.RegisterJobFieldWriter(type, writer, size);

    /// <summary>逐 job 的接线明细默认静默；显式设为 true 后逐条输出。</summary>
    public static bool VerboseNativeBinding { get; set; }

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
        if (NativeJobCore.StageBatchName(type, funcPtr)) return;
        int matched = NativeJobCore.JobSystem_BindBatchName(type.Name, funcPtr);
        if (!s_batchNameBannerDone)
        {
            s_batchNameBannerDone = true;
        if (VerboseNativeBinding)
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
