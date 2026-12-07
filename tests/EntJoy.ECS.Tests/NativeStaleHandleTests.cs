using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 句柄误用不得破坏进程或后续调度：重复 Complete 同一个句柄是允许的空操作
    /// （C# 槽位代次把它挡在原生调用之外）。
    /// </summary>
    public class NativeStaleHandleTests
    {
        private struct NoOpJob : IJob { public void Execute() { } }

        [Fact]
        public void CompletingTheSameHandleTwice_DoesNotCorruptScheduling()
        {
            TestBackend.EnsureInitialized();
            var job = new NoOpJob();
            JobHandle handle = JobScheduler.Schedule(ref job);
            handle.Complete();
            handle.Complete();      // 第二次：槽位代次已变，必须是空操作

            var again = new NoOpJob();
            JobScheduler.Schedule(ref again).Complete();
        }

        [Fact]
        public void UsingAReleasedHandle_DoesNotCorruptScheduling()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            Assert.True(NativeJobCore.TryGetLiveHandleStateCount(out long baseline),
                "native backend did not expose the live handle count");

            var job = new NoOpJob();
            JobHandle handle = JobScheduler.Schedule(ref job);
            handle.Complete();

            // 释放后再查完成状态：只返回结果，不得触碰已回收的 state。
            Assert.True(NativeJobCore.JobSystem_IsCompleted(IntPtr.Zero) != 0,
                "an empty handle should read as completed");

            var again = new NoOpJob();
            JobScheduler.Schedule(ref again).Complete();

            Assert.True(NativeJobCore.TryGetLiveHandleStateCount(out long after), "live count unavailable after misuse");
            Assert.Equal(baseline, after);
        }
    }
}
