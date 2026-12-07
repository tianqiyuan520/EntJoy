using System;
using System.Threading;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {
        internal static int DelegateCacheGeneration => CurrentModule.Generation;

        internal static void InvalidateDelegateCaches()
        {
            lock (ModuleGate)
            {
                if (_candidateModule != null) throw new InvalidOperationException("Cannot invalidate native bindings during registration.");
                Volatile.Write(ref _module, _module with { Generation = ++_nextModuleGeneration });
            }
        }

        internal sealed record ExportBinding(int Generation, string Name, bool CheckedEntry, IntPtr Pointer);

        internal static IntPtr ResolveNativeExport(string name, ref ExportBinding? cache, bool checkedEntry = false)
        {
            var module = _scopedModule ?? throw new InvalidOperationException("A native export scope is required.");
            var binding = Volatile.Read(ref cache);
            if (binding?.Generation == module.Generation && binding.Name == name && binding.CheckedEntry == checkedEntry)
                return binding.Pointer;
            var pointer = GetNativeExportPtr(module.Handle, name);
            if (checkedEntry) pointer = ((delegate* unmanaged[Cdecl]<IntPtr>)pointer)();
            if (_candidateModule == null) Volatile.Write(ref cache, new ExportBinding(module.Generation, name, checkedEntry, pointer));
            return pointer;
        }

        internal static class JobDelegateCacheFor<T> where T : struct, IJob
        {
            public static readonly DelegateCache Cache = new(CreateJobCallback<T>());
        }

        internal static class ForDelegateCacheFor<T> where T : struct, IJobFor
        {
            public static readonly DelegateCache Cache = new(CreateForCallback<T>());
        }

        internal static class ParallelForBatchDelegateCacheFor<T> where T : struct, IJobParallelForBatch
        {
            public static readonly DelegateCache Cache = new(CreateParallelForBatchCallback<T>());
        }

        private static class AutoParallelForCallback<T> where T : struct, IJobParallelFor
        {
            public static readonly DelegateCache Cache = new(CreateParallelForIndexCallback<T>());
        }

        internal static DelegateCache GetAutoParallelForCache<T>() where T : struct, IJobParallelFor
            => AutoParallelForCallback<T>.Cache;
    }
}
