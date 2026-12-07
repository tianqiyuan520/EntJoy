using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;

namespace NativeTranspilerFixture;

public static unsafe class NativeHandleContractProbe
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Run()
    {
        using var proof = new NativeArray<int>(1024, Allocator.Persistent);
        nint module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeDll.dll"));
        var live = (delegate* unmanaged[Cdecl]<long>)NativeLibrary.GetExport(module, "JobSystem_GetLiveHandleCount");
        var drain = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(module, "JobSystem_DrainAll");

        foreach (int bytes in new[] { 1, 8, 16, 96, 4096 })
        {
            nint context = NativeJobScheduler.RentJobContext(bytes);
            try
            {
                if ((nuint)context % (nuint)(2 * IntPtr.Size) != 0)
                    throw new Exception("Pooled job context lost its native alignment.");
            }
            finally { ((delegate* unmanaged[Cdecl]<nint, void>)NativeJobScheduler.PooledJobContextCleanupPtr)(context); }
        }

        var old = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
        var stale = old;
        old.Complete();
        for (int i = 0; i < 4096; i++)
        {
            var current = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
            stale.Complete();
            if (!current._nativeHandle.IsValid || !stale.IsNull) throw new Exception("Stale handle reached a reused slot.");
            current.Complete();
        }

        var handles = new JobHandle[1024];
        WarmWorkerThreads();
        Check("serial", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () => new DispatchSerialJob { Proof = proof }.Schedule().Complete(), 1);
        Check("parallel_direct", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () => new DispatchParallelJob { Proof = proof }.Schedule(1, 1).Complete(), 1);
        Check("parallel_adapter", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () =>
        {
            var job = new DispatchParallelJob { Proof = proof };
            var handle = NativeJobScheduler.ScheduleParallelFor(ref job, 1, 1);
            NativeJobScheduler.Complete(ref handle);
        }, 1);
        Check("one_in_1024", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () =>
        {
            handles[0] = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
            JobHandle.CombineDependencies(handles).Complete();
        }, 1);
        Check("two_handles", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () =>
        {
            var a = new DispatchParallelJob { Proof = proof, JobIndex = 0 }.Schedule(1, 1);
            var b = new DispatchParallelJob { Proof = proof, JobIndex = 1 }.Schedule(1, 1);
            JobHandle.CombineDependencies(a, b).Complete();
        }, 2);
        Check("1000_jobs", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () =>
        {
            for (int j = 0; j < 1000; j++) handles[j] = new DispatchParallelJob { Proof = proof, JobIndex = j }.Schedule(1, 1);
            JobHandle.CombineDependencies(handles).Complete();
        }, 1000);
        Check("1000_jobs_multibatch", [MethodImpl(MethodImplOptions.AggressiveOptimization)] () =>
        {
            for (int j = 0; j < 1000; j++) handles[j] = new DispatchParallelJob { Proof = proof, JobIndex = j }.Schedule(1024, 64);
            JobHandle.CombineDependencies(handles).Complete();
        }, 1000);

        using (var visits = new NativeArray<int>(1031, Allocator.Persistent))
        using (var output = new NativeArray<int>(1031, Allocator.Persistent))
        {
            foreach (var claim in new[] { ClaimPolicy.Auto, ClaimPolicy.Spread, ClaimPolicy.Adjacent })
                foreach (int batch in new[] { 1, 3, 64, 1024, 2048 })
                {
                    for (int i = 0; i < visits.Length; i++) ((int*)visits.GetUnsafePtr())[i] = 0;
                    new DispatchVisitJob { Visits = visits }.Schedule(visits.Length, batch, default, claim).Complete();
                    for (int i = 0; i < visits.Length; i++)
                        if (visits[i] != 1) throw new Exception("Indexed range missed or repeated an index.");

                    for (int i = 0; i < visits.Length; i++) ((int*)visits.GetUnsafePtr())[i] = 0;
                    new BatchFillJob { Out = output, Visits = visits }.Schedule(visits.Length, batch, default, claim).Complete();
                    for (int i = 0; i < visits.Length; i++)
                        if (visits[i] != 1 || output[i] != Math.Min(batch, visits.Length - i / batch * batch))
                            throw new Exception("Explicit batch boundaries changed.");
                }
        }

        for (int i = 0; i < 128; i++)
        {
            var current = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
            var copy = current;
            Parallel.Invoke(() => { var h = copy; h.Complete(); }, () => { var h = copy; h.Complete(); });
            if (!current.IsNull) throw new Exception("Concurrent completion retained ownership.");
        }

        var chain = default(JobHandle);
        var chainHandles = new JobHandle[4096];
        for (int i = 0; i < 4096; i++)
        {
            chain = new DispatchParallelJob { Proof = proof }.Schedule(1, 1, chain);
            chainHandles[i] = chain;
        }
        chain.Complete();
        // 依赖调度不消费调用方句柄；调用方显式归还每一环（最终句柄已由 Complete 消费）。
        for (int i = 0; i < chainHandles.Length; i++)
            NativeJobScheduler.Release(chainHandles[i]._nativeHandle);
        CheckReclaimed("dependency chain");

        CheckBorrowedLifetime();

        // A shared ancestor can be retired through either completed branch; the
        // other branch retains its own native dependency references.
        for (int i = 0; i < 128; i++)
        {
            var parent = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
            var left = new DispatchParallelJob { Proof = proof, JobIndex = 1 }.Schedule(1, 1, parent);
            var right = new DispatchParallelJob { Proof = proof, JobIndex = 2 }.Schedule(1, 1, parent);
            var first = JobHandle.CombineDependencies(parent, left);
            var second = JobHandle.CombineDependencies(parent, right);
            first.Complete();
            second.Complete();
        }
        CheckReclaimed("shared dependency graph");

        CheckAssistedShutdown();

        var beforeShutdown = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
        NativeJobScheduler.Shutdown();
        NativeJobScheduler.Initialize();
        var afterRestart = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
        beforeShutdown.Complete();
        if (!afterRestart._nativeHandle.IsValid) throw new Exception("Shutdown token reached a restarted scheduler.");
        afterRestart.Complete();

        // The public facade must reopen handle admission on every restart too.
        for (int restart = 0; restart < 3; restart++)
        {
            JobScheduler.Shutdown();
            JobScheduler.Initialize(2);
            if (!JobScheduler.IsNative) throw new Exception("Restart silently fell back to Managed.");
            long before = Sum();
            var restarted = new DispatchSerialJob { Proof = proof }.Schedule();
            if (restarted.IsNull) throw new Exception("Public scheduler restart left handle admission closed.");
            restarted.Complete();
            if (Sum() != before + 1) throw new Exception("Restarted job was not completed exactly once.");
        }

        void CheckBorrowedLifetime()
        {
            var context = (GateContext*)NativeMemory.AllocZeroed((nuint)sizeof(GateContext));
            var handle = NativeJobScheduler.ScheduleRaw(
                (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&WaitForGate, (nint)context,
                (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&GateCleanup);
            Task waiter = null!;
            try
            {
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref context->Started) != 0, 5000))
                    throw new Exception("Scheduled work did not start asynchronously.");
                var copy = handle;
                waiter = Task.Run(() => NativeJobScheduler.Complete(ref copy));
                NativeJobScheduler.Release(handle);
                for (int i = 0; i < 4096; i++) new DispatchParallelJob { Proof = proof }.Schedule(1, 1).Complete();
            }
            finally
            {
                Volatile.Write(ref context->Allow, 1);
                if (waiter != null) waiter.GetAwaiter().GetResult();
                NativeJobScheduler.Complete(ref handle);
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref context->Cleaned) == 1, 5000))
                    throw new Exception("Released in-flight work lost its cleanup.");
                NativeMemory.Free(context);
            }
            if (!SpinWait.SpinUntil(() => live() == 0, 5000)) throw new Exception("Borrowed native state was not reclaimed.");
        }

        void CheckAssistedShutdown()
        {
            // One occupied worker is sufficient to force the waiting caller to
            // execute the probe; scheduling does not promise eager pool saturation.
            NativeJobScheduler.Shutdown();
            NativeJobScheduler.Initialize(1);
            NativeJobScheduler.SetMainThreadAssistEnabled(true);
            int workers = NativeJobScheduler.JobWorkerCount;
            var contexts = (GateContext*)NativeMemory.AllocZeroed((nuint)((workers + 1) * sizeof(GateContext)));
            var blockers = new NativeJobHandle[workers];
            try
            {
                for (int i = 0; i < workers; i++)
                    blockers[i] = NativeJobScheduler.ScheduleRaw(
                        (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&WaitForGate, (nint)(contexts + i),
                        (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&GateCleanup);
                if (!SpinWait.SpinUntil(() =>
                    {
                        for (int i = 0; i < workers; i++) if (Volatile.Read(ref contexts[i].Started) == 0) return false;
                        return true;
                    }, 5000)) throw new Exception("Workers did not enter their gated jobs.");
                var attempt = NativeJobScheduler.ScheduleRaw(
                    (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&AttemptShutdown, (nint)(contexts + workers),
                    (nint)(delegate* unmanaged[Cdecl]<GateContext*, void>)&GateCleanup);
                NativeJobScheduler.Complete(ref attempt);
                if (contexts[workers].Started != 1) throw new Exception("Assisted shutdown probe did not execute.");
            }
            finally
            {
                for (int i = 0; i < workers; i++) Volatile.Write(ref contexts[i].Allow, 1);
                for (int i = 0; i < workers; i++) NativeJobScheduler.Complete(ref blockers[i]);
                NativeMemory.Free(contexts);
            }
            var subsequent = new DispatchParallelJob { Proof = proof }.Schedule(1, 1);
            if (!subsequent._nativeHandle.IsValid) throw new Exception("Rejected shutdown closed scheduling admission.");
            subsequent.Complete();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Check(string name, Action body, int jobs)
        {
            // Warm the compiled dispatch, worker attachment and pool high-water
            // marks before measuring steady-state allocations.
            for (int i = 0; i < 5000; i++) body();
            long beforeProof = Sum();
            long beforeLocal = GC.GetAllocatedBytesForCurrentThread();
            long beforeAll = GC.GetTotalAllocatedBytes(true);
            long t0 = Stopwatch.GetTimestamp();
            const int repetitions = 1000;
            for (int i = 0; i < repetitions; i++) body();
            long t1 = Stopwatch.GetTimestamp();
            long allBytes = GC.GetTotalAllocatedBytes(true) - beforeAll;
            long localBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLocal;
            if (Sum() - beforeProof != repetitions * jobs) throw new Exception("Execution proof failed: " + name);
            CheckReclaimed(name);
            Console.WriteLine($"[ALLOC] {name} local={localBytes} all={allBytes} us/call={Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds / repetitions:F3}");
            if (localBytes != 0 || allBytes != 0) throw new Exception("Managed allocations in " + name);
        }

        void CheckReclaimed(string name)
        {
            // Combined completion precedes backend retirement and the worker's final reference release.
            if (!SpinWait.SpinUntil(() => { drain(); return live() == 0; }, 5000))
                throw new Exception($"Unreclaimed handles after draining {name}: {live()}");
        }

        // worker 线程首次执行 job 回调时初始化线程本地状态（一次性分配）。测量前让每个 worker 线程各执行
        // 一次回调：之后任何 job 都不再触碰尚未初始化的线程本地状态，稳态每次调用的分配恒为 0。
        // gate 里的 tile 自旋不返回，占住一个 worker ⇒ workers 个 tile 必须由 workers 个不同线程认领。
        void WarmWorkerThreads()
        {
            int workers = NativeJobScheduler.JobWorkerCount;
            if (workers <= 0) return;
            var seen = new HashSet<int>();
            int* gate = (int*)NativeMemory.AllocZeroed(2 * sizeof(int));
            int* ids = (int*)NativeMemory.AllocZeroed((nuint)workers * sizeof(int));
            try
            {
                // assist 会让主线程顶掉一个 worker 的 tile，留下未预热的 worker：预热期间关掉，结束后复原。
                bool assist = MainThreadAssistConfigured();
                NativeJobScheduler.SetMainThreadAssistEnabled(false);
                try
                {
                    // 每轮让 workers 个 tile 各占一个线程；轮数上界就是 worker 数，
                    // 出现「本轮没有新线程」即说明线程池已被全部覆盖，提前结束。
                    // 不要求一轮凑满 workers：实际线程数可能少于请求值，凑满会永久等下去。
                    for (int round = 0; round < workers; round++)
                    {
                        Volatile.Write(ref *gate, 0);
                        Volatile.Write(ref *(gate + 1), 0);
                        for (int i = 0; i < workers; i++) ids[i] = 0;
                        var warmJob = new WorkerWarmGate { Started = gate, Allow = gate + 1, Threads = ids };
                        var warmHandle = NativeJobScheduler.ScheduleParallelFor(ref warmJob, workers, 1);
                        SpinWait.SpinUntil(() => Volatile.Read(ref *gate) >= workers, 2000);
                        int entered = Volatile.Read(ref *gate);
                        Volatile.Write(ref *(gate + 1), 1);
                        NativeJobScheduler.Complete(ref warmHandle);
                        int before = seen.Count;
                        for (int i = 0; i < entered && i < workers; i++)
                            if (ids[i] != 0) seen.Add(ids[i]);
                        if (entered == 0 || seen.Count == before) break;
                    }

                    // 小作业有物理核上限（smalljobPhysCap）：只有部分 worker 会被派到，
                    // 剩下的线程要等到大作业才第一次执行 job。这里跑一个大跨度并行作业把
                    // 它们也带上来，使「线程首次执行」全部发生在测量之前。
                    var wideJob = new WideWarmJob();
                    var wideHandle = NativeJobScheduler.ScheduleParallelFor(ref wideJob, workers * 4096, 8);
                    NativeJobScheduler.Complete(ref wideHandle);
                }
                finally { NativeJobScheduler.SetMainThreadAssistEnabled(assist); }
            }
            finally { NativeMemory.Free(gate); NativeMemory.Free(ids); }
        }

        long Sum() { long total = 0; for (int i = 0; i < proof.Length; i++) total += proof[i]; return total; }
        Console.WriteLine("PASS: native ownership, stale copies, concurrency, dependency cleanup and zero allocations.");
    }

    private struct GateContext { public int Started, Allow, Cleaned; }

    // 预热闸门：Execute 只登记并自旋，直到主线程放行。
    private struct WorkerWarmGate : IJobParallelFor
    {
        public int* Started;
        public int* Allow;
        public int* Threads;   // 按 tile 序号记录执行线程，用于判断「这一轮是否带来新线程」

        public void Execute(int index)
        {
            if (Threads != null) Threads[index] = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref *Started);
            while (Volatile.Read(ref *Allow) == 0) Thread.SpinWait(64);
        }
    }

    // 大跨度预热作业：只做累加，用来让被小作业物理核上限挡住的线程也执行一次 job。
    private struct WideWarmJob : IJobParallelFor
    {
        public long Touched;

        public void Execute(int index) { Touched += index & 1; }
    }

    private static bool MainThreadAssistConfigured()
    {
        string value = NativeJobScheduler.GetNativeSetting("ENTJOY_MAIN_ASSIST");
        return string.IsNullOrEmpty(value) || value[0] != '0';
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void WaitForGate(GateContext* context)
    {
        Volatile.Write(ref context->Started, 1);
        while (Volatile.Read(ref context->Allow) == 0) Thread.SpinWait(32);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void GateCleanup(GateContext* context) => Interlocked.Increment(ref context->Cleaned);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void AttemptShutdown(GateContext* context)
    {
        NativeJobScheduler.Shutdown();
        Volatile.Write(ref context->Started, 1);
    }
}
