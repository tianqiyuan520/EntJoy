using System;
using System.Reflection;
using System.Threading;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>容器释放受活跃作业声明保护。Temp 回收同时归还内存和句柄槽位。</summary>
    public class ContainerDisposeGuardTests
    {
        private unsafe struct WriteAndHoldJob : IJobParallelFor
        {
            public NativeArray<float> Arr;
            public int* Flags; // [0]=已写入(持有写声明), [1]=放行

            public void Execute(int index)
            {
                if (index == 0)
                {
                    Arr[0] = 1f;      // 索引器写 → 登记写声明
                    Flags[0] = 1;
                }
                int spin = 0;
                while (Flags[1] == 0 && ++spin < 400_000_000) Thread.SpinWait(50);
            }
        }

        [Fact]
        public unsafe void DisposeWhileJobHoldsContainer_MustThrow()
        {
            TestBackend.EnsureInitialized();

            var arr = new NativeArray<float>(4, Allocator.Persistent);
            var flags = new NativeArray<int>(2, Allocator.Persistent);
            int* fp = (int*)flags.GetUnsafePtr();
            fp[0] = 0;
            fp[1] = 0;

            var job = new WriteAndHoldJob { Arr = arr, Flags = fp };
            var handle = JobScheduler.ScheduleParallelFor(ref job, 4, 1);

            int guard = 0;
            while (fp[0] == 0 && ++guard < 400_000_000) Thread.SpinWait(50);
            Assert.Equal(1, fp[0]);   // Job 已登记写声明

            var ex = Record.Exception(() => arr.Dispose());
            Assert.NotNull(ex);
            Assert.Contains("being written by an active job", ex!.Message);

            // 放行并完成后再释放必须成功
            fp[1] = 1;
            handle.Complete();
            arr.Dispose();
            flags.Dispose();
        }

        [Fact]
        public void TempContainerHandles_MustBeRecycledByFrameReset()
        {
            FieldInfo? nextIndex = typeof(SafetyHandleManager).GetField(
                "_nextIndex", BindingFlags.NonPublic | BindingFlags.Static);
            if (nextIndex == null)
                Assert.Fail("未能通过反射拿到 SafetyHandleManager._nextIndex（测试基建设施失效）");

            int before = (int)nextIndex!.GetValue(null)!;

            const int Frames = 2000;
            for (int f = 0; f < Frames; f++)
            {
                // 每帧一块 Temp（正确用法：不手动 Dispose，帧末统一回收）
                var a = new NativeArray<int>(16, Allocator.Temp);
                a[0] = f;
                TempAllocator.Reset();
            }

            int after = (int)nextIndex.GetValue(null)!;
            int growth = after - before;
            Assert.True(growth <= 8,
                $"Temp 句柄索引未随帧末回收：{Frames} 帧后 _nextIndex 增长 {growth}（应接近 0；否则约 100 万帧后所有容器创建都会抛 Out of safety handles）");
        }

        [Fact]
        public unsafe void StaleCopyOfDisposedContainer_AfterAddressReuse_MustNotFreeLiveBlock()
        {
            // 陈旧释放的危险形态：块回到 free list → 同一地址交给新容器 → 旧副本 Dispose 若照常 Free，
            // 释放的是别人的活块。判据用分配器计数：陈旧 Dispose 根本没走到 PersistentAllocator.Free。
            var first = new NativeArray<int>(16, Allocator.Persistent);
            IntPtr reusedAddress = (IntPtr)first.GetUnsafePtr();
            var stale = first;                    // 结构体副本：句柄指向同一个 index/version

            first.Dispose();

            var second = new NativeArray<int>(16, Allocator.Persistent);
            second[0] = 42;
            Assert.Equal(reusedAddress, (IntPtr)second.GetUnsafePtr());   // 地址确实被复用，否则本用例没有意义

            int freesBefore = PersistentAllocator.GetStats().Frees;
            stale.Dispose();                       // 陈旧副本：必须幂等空操作
            Assert.Equal(freesBefore, PersistentAllocator.GetStats().Frees);

            Assert.Equal(42, second[0]);           // 活块未被释放
            Assert.Equal(16, second.Length);
            second.Dispose();
        }
    }
}
