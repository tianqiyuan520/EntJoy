using System;
using System.Runtime.InteropServices;
using EntJoy.JobSystem;

namespace NativeTranspilerFixture
{
    /// <summary>
    /// 按生成物实际导出名取范围 job 入口：没有 bool 变体的 job 直连批量入口，有变体才走分发壳。
    /// </summary>
    internal static class GeneratedExports
    {
        internal static IntPtr RangeKernel(nint library, string jobName)
        {
            string entry = JobEntry(jobName);
            if (NativeLibrary.TryGetExport(library, entry + "_Adapter", out nint adapter))
                return adapter;
            return NativeLibrary.GetExport(library, entry + "_Batch");
        }

        internal static IntPtr RangeKernel<T>(nint library) where T : struct
            => RangeKernel(library, typeof(T).Name);

        internal static IntPtr ChunkAdapter<T>() where T : struct => ChunkExport<T>("_Adapter");
        internal static IntPtr ChunkRangeAdapter<T>() where T : struct => ChunkExport<T>("_RangeAdapter");
        internal static IntPtr EntityBatchAdapter<T>() where T : struct => ChunkExport<T>("_EntityBatchAdapter");

        private static IntPtr ChunkExport<T>(string suffix) where T : struct
            => NativeJobScheduler.GetNativeExportPtr(JobEntry(typeof(T).Name) + suffix);

        private static string JobEntry(string jobName) => $"SharpNative_Job_NativeTranspilerFixture_{jobName}_Execute";
    }
}
