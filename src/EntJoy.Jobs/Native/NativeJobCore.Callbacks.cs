using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;

namespace EntJoy.JobSystem
{
    internal static unsafe partial class NativeJobCore
    {

        // 回调工厂
        internal unsafe static JobFunc CreateJobCallback<T>() where T : struct, IJob
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long start = 0;
                    if (JobProfiler.Enabled) start = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute();
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long end = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, start, end, threadId, 0); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static IndexJobFunc CreateForCallback<T>() where T : struct, IJobFor
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int i) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long start = 0;
                    if (JobProfiler.Enabled) start = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute(i);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long end = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, start, end, threadId, 1); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static BatchJobFunc CreateParallelForIndexCallback<T>() where T : struct, IJobParallelFor
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int start, int count) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long startTicks = 0;
                    if (JobProfiler.Enabled) startTicks = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    int end = start + count;
                    for (int i = start; i < end; i++) job.Execute(i);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long endTicks = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, startTicks, endTicks, threadId, 2); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }

        internal unsafe static BatchJobFunc CreateParallelForBatchCallback<T>() where T : struct, IJobParallelForBatch
        {
            string name = typeof(T).Name;
            ulong hash = StableHash.Compute(name);
            JobProfiler.RegisterJobName(hash, name);
            bool managedContext = JobHasManagedReferences<T>();
            return (IntPtr ctx, int start, int count) =>
            {
                EnterJobExecution();
                RegisterCurrentBatchJobName(name);
                nint prevCtx = JobIdentity.CurrentContext;
                JobIdentity.SetCurrentContext(ctx);
                try
                {
                    long startTicks = 0;
                    if (JobProfiler.Enabled) startTicks = Stopwatch.GetTimestamp();
                    ref var job = ref GetJob<T>(ctx, managedContext);
                    job.Execute(start, count);
                    if (JobProfiler.Enabled) { int threadId = Environment.CurrentManagedThreadId; long endTicks = Stopwatch.GetTimestamp(); ProfilerRecorder.Record(hash, startTicks, endTicks, threadId, 3); }
                }
                catch (Exception exception)
                {
                    RecordJobException(CurrentBatchId, exception);
                }
                finally
                {
                    ExitJobExecution();
                    JobIdentity.SetCurrentContext(prevCtx);
                }
            };
        }
    }
}
