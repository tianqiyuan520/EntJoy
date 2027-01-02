using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using EntJoy.JobSystem;
using EntJoy.JobSystem.Managed;
using Xunit;

namespace EntJoy.ECS.Tests
{
    // Jobs/NativeDll 修复回归：需要进程级串行（调度器/句柄存储共享静态状态）。
    [Collection(nameof(SchedulerLifecycleCollection))]
    public class AuditFixJobsTests
    {
        private struct NoopJob : IJob { public void Execute() { } }

        private struct CountingJob : IJob
        {
            public static readonly int[] Counts = new int[2];
            public int Kind;
            public void Execute() => Interlocked.Increment(ref Counts[Kind]);
        }

        private struct NegativeBatchJob : IJobParallelFor
        {
            public static readonly int[] Hits = new int[64];
            public void Execute(int index) => Interlocked.Increment(ref Hits[index]);
        }

        private struct BlockingFailJob : IJob
        {
            public ManualResetEventSlim Gate;
            public int Index;
            public void Execute()
            {
                Gate.Wait();
                throw new InvalidOperationException(Index.ToString());
            }
        }

        private static void WithManaged(Action action)
        {
            var field = typeof(ManagedJobScheduler).GetField("_isInitialized", BindingFlags.Static | BindingFlags.NonPublic);
            bool owned = !(bool)field.GetValue(null);
            if (owned) ManagedJobScheduler.Initialize(2);
            try { action(); }
            finally { if (owned) ManagedJobScheduler.Shutdown(); }
        }

        [Fact]
        public void NegativeInnerBatchCount_ExecutesEveryIndex()
        {
            TestBackend.EnsureInitialized();
            Array.Clear(NegativeBatchJob.Hits);
            var job = new NegativeBatchJob();
            var handle = JobScheduler.ScheduleParallelFor(ref job, 64, -7);
            handle.Complete();
            Assert.All(NegativeBatchJob.Hits, hit => Assert.Equal(1, hit));
        }

        [Fact]
        public unsafe void OpaqueNativeCombinedHandle_CompleteCollectsChildExceptions()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            using var gate = new ManualResetEventSlim(false);
            var first = new BlockingFailJob { Gate = gate, Index = 11 };
            var second = new BlockingFailJob { Gate = gate, Index = 22 };
            var a = JobScheduler.Schedule(ref first);
            var b = JobScheduler.Schedule(ref second);
            IntPtr rawA = a._nativeHandle.Handle;
            IntPtr rawB = b._nativeHandle.Handle;
            Assert.NotEqual(IntPtr.Zero, rawA);
            Assert.NotEqual(IntPtr.Zero, rawB);

            IntPtr combinedRaw;
            IntPtr* ptrs = stackalloc IntPtr[2];
            ptrs[0] = rawA;
            ptrs[1] = rawB;
            combinedRaw = NativeJobCore.JobSystem_CombineDependencies(ptrs, 2);
            Assert.NotEqual(IntPtr.Zero, combinedRaw);

            // 公开构造：C# 侧没有 DependencyBlock（模拟外部原生组合句柄被包装）。
            var root = new JobHandle(new NativeJobHandle(combinedRaw));
            gate.Set();
            try
            {
                var error = Assert.Throws<AggregateException>(() => root.Complete());
                Assert.Equal(new[] { "11", "22" },
                    error.InnerExceptions.Select(e => e.Message).OrderBy(m => m, StringComparer.Ordinal));
            }
            finally
            {
                gate.Set();
                try { a.Complete(); } catch { }
                try { b.Complete(); } catch { }
                try { root.Complete(); } catch { }
            }
        }

        [Fact]
        public unsafe void OpaqueNativeCombinedHandle_WithoutCollectExportUsesCompatibilityFallback()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var exportField = typeof(NativeJobCore).GetField("_jobSystem_CollectDependencyHandles",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(exportField);
            object saved = exportField!.GetValue(null);
            using var gate = new ManualResetEventSlim(false);
            var first = new BlockingFailJob { Gate = gate, Index = 33 };
            var second = new BlockingFailJob { Gate = gate, Index = 44 };
            var a = JobScheduler.Schedule(ref first);
            var b = JobScheduler.Schedule(ref second);
            try
            {
                exportField.SetValue(null, null);
                IntPtr* ptrs = stackalloc IntPtr[2];
                ptrs[0] = a._nativeHandle.Handle;
                ptrs[1] = b._nativeHandle.Handle;
                IntPtr combinedRaw = NativeJobCore.JobSystem_CombineDependencies(ptrs, 2);
                Assert.NotEqual(IntPtr.Zero, combinedRaw);
                var root = new JobHandle(new NativeJobHandle(combinedRaw));
                gate.Set();

                // Old DLL has no collection export: child exceptions are not observable through the
                // opaque wrapper; Complete must not synthesize a fake AggregateException.
                Assert.Null(Record.Exception(() => root.Complete()));
            }
            finally
            {
                exportField.SetValue(null, saved);
                gate.Set();
                try { a.Complete(); } catch { }
                try { b.Complete(); } catch { }
            }
        }

        [Fact]
        public void ShutdownSweep_PreservesHandlesRegisteredWhileAdmissionClosed()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            Array.Clear(CountingJob.Counts);
            var oldJob = new CountingJob { Kind = 0 };
            var oldHandle = JobScheduler.Schedule(ref oldJob);

            NativeHandleStorage.SetAccepting(false);
            try
            {
                var newJob = new CountingJob { Kind = 1 };
                var newHandle = JobScheduler.Schedule(ref newJob);

                // 模拟 SafeShutdown 的 ReleaseAll：只应清扫关停前登记的句柄。
                NativeHandleStorage.ReleaseAll();

                Assert.False(oldHandle._nativeHandle.IsValid);
                Assert.True(newHandle._nativeHandle.IsValid);

                newHandle.Complete();
                oldHandle.Complete();
                Assert.Equal(1, Volatile.Read(ref CountingJob.Counts[1]));
            }
            finally { NativeHandleStorage.SetAccepting(true); }
        }

        [Fact]
        public void ClosedAdmission_DuplicateAndCombine_DoNotThrow()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            NativeHandleStorage.SetAccepting(false);
            try
            {
                var first = new NoopJob();
                var second = new NoopJob();
                var a = JobScheduler.Schedule(ref first);
                var b = JobScheduler.Schedule(ref second);

                var duplicate = NativeHandleStorage.Duplicate(a._nativeHandle);
                Assert.True(duplicate.IsValid);
                var combined = JobHandle.CombineDependencies(a, b);
                combined.Complete();
                NativeJobScheduler.Release(duplicate);
                a.Complete();
                b.Complete();
            }
            finally { NativeHandleStorage.SetAccepting(true); }
        }

        [Fact]
        public void ManagedCompletionCallbackFailure_IsRecordedNotThrown()
        {
            WithManaged(() =>
            {
                var completion = ManagedJobScheduler.RentCompletion();
                int generation = completion.Generation;
                try
                {
                    completion.OnCompleted(() => throw new InvalidOperationException("callback-boom"), generation);
                    completion.Signal(); // 修复后不得从 Signal 逃出
                    Assert.Equal("callback-boom", completion.ReadException()?.Message);
                }
                finally
                {
                    ManagedJobScheduler.ReturnCompletion(completion, generation);
                }
            });
        }

        [Fact]
        public void ManagedCompletion_CompleteWaitsForBlockedSignalCallback()
        {
            WithManaged(() =>
            {
                var completion = ManagedJobScheduler.RentCompletion();
                int generation = completion.Generation;
                var handle = new ManagedJobHandle(completion);
                using var entered = new ManualResetEventSlim(false);
                using var release = new ManualResetEventSlim(false);
                using var completeReturned = new ManualResetEventSlim(false);
                completion.OnCompleted(() =>
                {
                    entered.Set();
                    release.Wait();
                    throw new InvalidOperationException("callback-boom");
                }, generation);

                var signalThread = new Thread(() => completion.Signal());
                signalThread.Start();
                Assert.True(entered.Wait(5000));
                Assert.False(completion.IsCompleted);

                Exception observed = null;
                var completeThread = new Thread(() =>
                {
                    try { handle.Complete(); }
                    catch (Exception error) { observed = error; }
                    finally { completeReturned.Set(); }
                });
                completeThread.Start();
                Assert.False(completeReturned.Wait(100), "Complete returned before the Signal callback finished.");

                release.Set();
                Assert.True(completeThread.Join(5000));
                Assert.True(signalThread.Join(5000));
                Assert.IsType<InvalidOperationException>(observed);
                Assert.Equal("callback-boom", observed.Message);
            });
        }

        [Fact]
        public void PublicValidator_RejectsManagedHandleOnNativePath()
        {
            WithManaged(() =>
            {
                var job = new NoopJob();
                var managed = ManagedJobScheduler.Schedule(ref job);
                var handle = new JobHandle(managed);
                try
                {
                    Assert.Throws<InvalidOperationException>(() => handle.ValidateScheduleDependency(nativeBackend: true));
                    handle.ValidateScheduleDependency(nativeBackend: false);
                }
                finally { handle.Complete(); }
            });
        }
    }
}
