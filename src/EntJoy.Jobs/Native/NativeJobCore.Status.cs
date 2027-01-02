using System;
using System.Threading;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        private static string? s_lastNativeFailure;
        private static string? s_lastTranspiledFailure;

        internal static string? LastNativeFailure => Volatile.Read(ref s_lastNativeFailure);
        internal static string? LastTranspiledFailure => Volatile.Read(ref s_lastTranspiledFailure);

        internal static void RecordNativeFailure(string message) => Volatile.Write(ref s_lastNativeFailure, message);
        internal static void ClearNativeFailure() => Volatile.Write(ref s_lastNativeFailure, null);
        internal static void RecordTranspiledFailure(string message) => Volatile.Write(ref s_lastTranspiledFailure, message);
        internal static void ClearTranspiledFailure() => Volatile.Write(ref s_lastTranspiledFailure, null);

        internal static JobRuntimeStatus BuildRuntimeStatus(JobRuntimeBackend backend, int workerCount)
        {
            var module = Volatile.Read(ref _module);
            bool nativeLoaded = Volatile.Read(ref _nativeDll) != IntPtr.Zero;
            bool moduleLoaded = module.Handle != IntPtr.Zero;
            long? liveHandles = TryGetLiveHandleStateCount(out long count) ? (long?)count : null;
            return new JobRuntimeStatus
            {
                Backend = backend,
                WorkerCount = workerCount,
                NativeDllFileFound = NativeDllFileFound,
                NativeDllLoaded = nativeLoaded,
                NativeDllPath = nativeLoaded ? Volatile.Read(ref s_loadedNativePath) : null,
                ExpectedNativeDllAbi = ExpectedJobSystemAbiVersion,
                NativeTranspiledLoaded = moduleLoaded,
                NativeTranspiledPath = moduleLoaded ? module.Path : null,
                NativeTranspiledHash = moduleLoaded ? module.Hash : null,
                ExpectedNativeTranspiledAbi = ExpectedNativeTranspiledAbiVersion,
                HasIspcKernels = moduleLoaded && module.HasIspc,
                CanUseTranspiledJobs = backend == JobRuntimeBackend.Native && moduleLoaded,
                CanUseIspcJobs = backend == JobRuntimeBackend.Native && moduleLoaded && module.HasIspc,
                LastNativeFailure = LastNativeFailure,
                LastTranspiledFailure = LastTranspiledFailure,
                LiveNativeHandles = liveHandles,
            };
        }
    }
}
