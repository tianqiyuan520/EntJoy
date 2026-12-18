using System;
using System.Runtime.InteropServices;
using EntJoy.JobSystem;

namespace NativeTranspilerFixture
{
    /// <summary>按生成物实际导出名取范围 job 的批量入口。</summary>
    internal static class GeneratedExports
    {
        internal static IntPtr RangeKernel(nint library, string jobName)
        {
            return NativeLibrary.GetExport(library, JobEntry(jobName));
        }

        internal static IntPtr RangeKernel<T>(nint library) where T : struct
            => RangeKernel(library, typeof(T).Name);

        internal static IntPtr ChunkRangeAdapter<T>() where T : struct
            => NativeJobScheduler.GetNativeExportPtr(JobEntry(typeof(T).Name));

        private static string JobEntry(string jobName) => $"SharpNative_Job_NativeTranspilerFixture_{jobName}_Execute";
    }
}
