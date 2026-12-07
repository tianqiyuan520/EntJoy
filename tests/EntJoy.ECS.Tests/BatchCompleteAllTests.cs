using System;
using System.Threading;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 契约：`BatchScope.CompleteAll()` 必须**等待整批完成**
    /// （docs/public/Runtime-Contracts-and-Known-Limitations.md §Job 依赖和 Complete：
    /// 「Job 抛出的异常只在对应句柄 Complete 时传播；调用方必须完成需要观察异常的句柄」）。
    ///
    /// 缺陷形状：两个 CompleteAll 的实现都用 `if (h._nativeHandle.IsValid) h.Complete();` 守卫，
    /// 而 JobHandle.Complete() 本身是后端无关的 ⇒ 在 **Managed 回退后端**（NativeDll 缺失/ABI 不匹配时
    /// 官方支持的自动回退路径）句柄只带 `_managedHandle`，整个循环空转：既不等、也不抛。
    /// 后果是调用方以为已同步，随后 Dispose/读取 NativeArray → 与仍在运行的 worker 竞争（UAF/错值）。
    /// </summary>
    public class BatchCompleteAllTests
    {
        // 整批单句柄：等待该句柄即等于等待全部作业完成。
        [Fact]
        public void BatchScope_SubmitSingleHandle_WaitsForAllJobs()
        {
            TestBackend.EnsureInitialized();

            const int count = 64;
            var buffers = new NativeArray<int>[count];
            for (int i = 0; i < count; i++) buffers[i] = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                using var batch = new BatchScope();
                for (int i = 0; i < count; i++)
                {
                    var job = new WriteOneJob { Target = buffers[i] };
                    batch.Add(ref job);
                }
                batch.SubmitSingleHandle().Complete();

                for (int i = 0; i < count; i++) Assert.Equal(1, buffers[i][0]);
            }
            finally
            {
                for (int i = 0; i < count; i++) buffers[i].Dispose();
            }
        }

        // 单句柄对各类作业通用：IJobFor 与多 tile 的 ParallelFor 走回退路径，语义一致。
        [Fact]
        public void BatchScope_SubmitSingleHandle_CoversAllJobKinds()
        {
            TestBackend.EnsureInitialized();

            var forData = new NativeArray<int>(8, Allocator.Persistent);
            var parData = new NativeArray<int>(64, Allocator.Persistent);
            for (int i = 0; i < 8; i++) forData[i] = 0;
            for (int i = 0; i < 64; i++) parData[i] = 0;
            try
            {
                using (var batch = new BatchScope())
                {
                    var forJob = new IndexIncrementJob { Target = forData };
                    batch.AddFor(ref forJob, 8);
                    batch.SubmitSingleHandle().Complete();
                }
                for (int i = 0; i < 8; i++) Assert.Equal(1, forData[i]);

                using (var batch = new BatchScope())
                {
                    var parJob = new FillJob { Target = parData };
                    // batchSize 1 → 每元素一个 tile，多 tile 走回退路径
                    batch.AddParallelFor(ref parJob, 64, 1);
                    batch.SubmitSingleHandle().Complete();
                }
                for (int i = 0; i < 64; i++) Assert.Equal(1, parData[i]);
            }
            finally
            {
                forData.Dispose();
                parData.Dispose();
            }
        }

        private struct IndexIncrementJob : IJobFor
        {
            public NativeArray<int> Target;
            public void Execute(int index) => Target[index] += 1;
        }

        // 定句柄提交后，CompleteAll 仍必须等到整批。
        [Fact]
        public void BatchScope_SingleHandle_CompleteAllStillWaits()
        {
            TestBackend.EnsureInitialized();
            var data = new NativeArray<int>(16, Allocator.Persistent);
            for (int i = 0; i < 16; i++) data[i] = 0;
            try
            {
                using var batch = new BatchScope();
                var job = new FillJob { Target = data };
                batch.AddParallelFor(ref job, 16, 16);
                JobHandle handle = batch.SubmitSingleHandle();
                batch.CompleteAll();
                handle.Complete();
                for (int i = 0; i < 16; i++) Assert.Equal(1, data[i]);
            }
            finally { data.Dispose(); }
        }

        // 长度 <= 0 的并行作业不执行，也不进打包（打包只接受长度为正的描述符）。
        [Fact]
        public void BatchScope_ZeroLengthParallelJob_DoesNotRun()
        {
            TestBackend.EnsureInitialized();
            var data = new NativeArray<int>(4, Allocator.Persistent);
            for (int i = 0; i < 4; i++) data[i] = 0;
            try
            {
                using (var batch = new BatchScope())
                {
                    var job = new FillJob { Target = data };
                    batch.AddParallelFor(ref job, 0, 4);
                    batch.CompleteAll();
                }
                for (int i = 0; i < 4; i++) Assert.Equal(0, data[i]);
            }
            finally { data.Dispose(); }
        }

        // IJobFor 参与打包：多索引长度下每个索引都要执行，且整批一个句柄。
        [Fact]
        public void BatchScope_ManyJobForJobs_PackedAllIndicesRun()
        {
            TestBackend.EnsureInitialized();
            const int jobCount = 32;
            const int length = 16;
            var slices = new NativeArray<int>[jobCount];
            try
            {
                using (var batch = new BatchScope())
                {
                    for (int j = 0; j < jobCount; j++)
                    {
                        slices[j] = new NativeArray<int>(length, Allocator.Persistent);
                        for (int i = 0; i < length; i++) slices[j][i] = 0;
                        var job = new FillOnesJob { Target = slices[j] };
                        batch.AddFor(ref job, length);
                    }
                    batch.SubmitSingleHandle().Complete();
                }
                for (int j = 0; j < jobCount; j++)
                    for (int i = 0; i < length; i++)
                        Assert.Equal(1, slices[j][i]);
            }
            finally
            {
                for (int j = 0; j < jobCount; j++)
                    if (slices[j].IsCreated) slices[j].Dispose();
            }
        }

        private struct FillOnesJob : IJobFor
        {
            public NativeArray<int> Target;
            public void Execute(int index) => Target[index] = 1;
        }

        private struct FillJob : IJobParallelFor
        {
            public NativeArray<int> Target;
            public void Execute(int index) => Target[index] = 1;
        }

        private struct WriteOneJob : IJob
        {
            public NativeArray<int> Target;
            public void Execute() => Target[0] = 1;
        }

        // 未提交即销毁：上下文必须全部回收，后续再调度仍然正常。
        // 用只读作业：托管后端在 Add 时就已调度，同一容器的多个读者可以并发。
        [Fact]
        public void BatchScope_DisposeWithoutSubmit_ReleasesContexts()
        {
            TestBackend.EnsureInitialized();

            var job = new SlowReadJob { Target = new NativeArray<int>(1, Allocator.Persistent) };
            for (int round = 0; round < 3; round++)
            {
                var batch = new BatchScope();
                for (int i = 0; i < 200; i++) batch.Add(ref job);
                batch.Dispose();
            }

            // 回收若有残留或越界释放，这里会崩或读到脏值。
            var data = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                var batch = new BatchScope();
                var write = new SlowWriteJob { Target = data };
                batch.Add(ref write);
                batch.CompleteAll();
                Assert.Equal(1, data[0]);
            }
            finally
            {
                data.Dispose();
                job.Target.Dispose();
            }
        }

        // 销毁后仍在跑的读者：销毁必须等它们结束，容器才能立刻释放。
        // 闸门由计时线程放行（不是由测试线程），这样"销毁是否等待"不会把用例本身锁死。
        private struct GatedReadJob : IJob
        {
            public NativeArray<int> Target;
            public int GateIndex;
            public void Execute()
            {
                _ = Target[0];      // 先登记读声明，再阻塞：读者在闸门期间一直活跃
                var gate = Gates[GateIndex];
                gate.Wait();
                gate.Set();
            }
        }

        internal static readonly System.Threading.ManualResetEventSlim[] Gates =
        {
            new(false), new(false), new(false), new(false), new(false), new(false), new(false), new(false),
        };

        // 托管后端在 Add 时就已经调度：未 Submit 就销毁时，销毁必须先把这些作业收干净，
        // 否则调用方随后释放容器会与仍在运行的作业撞上（读到 readers > 0）。
        // 用只读作业：多个读者可以并发，碰撞不会掩盖"销毁后仍有作业在跑"这一点。
        [Fact]
        public void BatchScope_DisposeWithoutSubmit_LeavesNoJobRunning()
        {
            TestBackend.EnsureInitialized();

            foreach (var gate in Gates) gate.Reset();
            var arr = new NativeArray<int>(1, Allocator.Persistent);
            var releaser = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(200);
                foreach (var gate in Gates) gate.Set();
            });
            try
            {
                var job = new GatedReadJob { Target = arr };
                using (var batch = new BatchScope())
                {
                    for (int i = 0; i < Gates.Length; i++)
                    {
                        job.GateIndex = i;
                        batch.Add(ref job);
                    }

                    // 放行线程在销毁之前启动：销毁若不等，容器释放必然撞上仍在跑的读者。
                    releaser.Start();
                }

                // 这一句就是断言：不 Submit 就销毁后，容器可以在同一线程立刻释放。
                arr.Dispose();
            }
            finally
            {
                foreach (var gate in Gates) gate.Set();
                if (releaser.IsAlive) releaser.Join();
            }
        }

        // 托管后端的 Add 不走描述符表，_items 只有默认容量；销毁时按描述符数回收会越界。
        [Fact]
        public void BatchScope_MoreThanDefaultCapacity_SubmitsAndDisposesInManagedPath()
        {
            TestBackend.EnsureInitialized();
            var job = new SlowReadJob { Target = new NativeArray<int>(1, Allocator.Persistent) };
            try
            {
                using var batch = new BatchScope();
                for (int i = 0; i < 65; i++) batch.Add(ref job);
                var handles = batch.Submit();
                Assert.Equal(65, handles.Length);
                batch.CompleteAll();
            }
            finally { job.Target.Dispose(); }
        }

        private struct SlowReadJob : IJob
        {
            public NativeArray<int> Target;
            public void Execute()
            {
                Thread.Sleep(5);
                _ = Target[0]; // 走索引器 → 登记读声明；读者之间可以并发
            }
        }

        private struct ThrowingJob : IJob
        {
            public void Execute() => throw new InvalidOperationException("batch-job-boom");
        }

        private struct SlowWriteJob : IJob
        {
            public NativeArray<int> Target;
            public void Execute()
            {
                Thread.Sleep(120);
                Target[0] = 1; // 走索引器 → 登记写声明（这样未等待时主线程访问会被拦截，暴露问题）
            }
        }

        // ───────────────────────── BatchScope ─────────────────────────

        [Fact]
        public void BatchScope_CompleteAll_SurfacesJobExceptions()
        {
            TestBackend.EnsureInitialized();

            using var batch = new BatchScope();
            var job = new ThrowingJob();
            batch.Add(ref job);

            var ex = Record.Exception(() => batch.CompleteAll());

            Assert.NotNull(ex);
            Assert.Contains("batch-job-boom", ex!.ToString());
        }

        [Fact]
        public void BatchScope_CompleteAll_WaitsForJobs()
        {
            TestBackend.EnsureInitialized();

            var data = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                using var batch = new BatchScope();
                var job = new SlowWriteJob { Target = data };
                batch.Add(ref job);

                batch.CompleteAll();

                // 未等待时：要么这里抛「being written by an active job」，要么读到 0
                Assert.Equal(1, data[0]);
            }
            finally
            {
                data.Dispose();
            }
        }
    }
}
