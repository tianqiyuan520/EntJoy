using System;
using System.Reflection;
using EntJoy.Collections;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class TempStaleDisposeTests
    {
        private static readonly FieldInfo? SafetyField =
            typeof(NativeArray<int>).GetField("_safety", BindingFlags.NonPublic | BindingFlags.Instance);

        private static int SafetyIndexOf(NativeArray<int> arr)
        {
            if (SafetyField == null) Assert.Fail("反射取不到 NativeArray<int>._safety（测试基建失效）");
            return ((AtomicSafetyHandle)SafetyField!.GetValue(arr)!).Index;
        }

        [Fact]
        public void StaleTempContainer_DisposeAfterReset_MustNotDisturbReusedIndex()
        {
            TestBackend.EnsureInitialized();
            TempAllocator.Reset();

            var a = new NativeArray<int>(16, Allocator.Temp);
            int idxA = SafetyIndexOf(a);
            TempAllocator.Reset();
            var b = new NativeArray<int>(16, Allocator.Temp);
            Assert.Equal(idxA, SafetyIndexOf(b));

            a.Dispose();
            using var c = new NativeArray<int>(16, Allocator.Temp);
            Assert.NotEqual(idxA, SafetyIndexOf(c));
            b[0] = 7;
            Assert.Equal(7, b[0]);

            b.Dispose();
        }

        [Fact]
        public void StaleTempContainer_DisposeAfterReset_MustBeIdempotent()
        {
            TestBackend.EnsureInitialized();

            var a = new NativeArray<int>(64, Allocator.Temp);
            a[0] = 1;
            TempAllocator.Reset();      // 帧末统一回收
            a.Dispose();                // 不得抛、不得再次按地址 Free
            a.Dispose();                // 再重复一次也必须幂等

            // 后续 Temp 分配照常可用
            var b = new NativeArray<int>(64, Allocator.Temp);
            b[0] = 9;
            Assert.Equal(9, b[0]);
        }

        [Fact]
        public void LiveTempContainer_Dispose_MustStillWork()
        {
            TestBackend.EnsureInitialized();

            // 反向守卫：修复不能把"活着的" Temp 容器的正常 Dispose 也变成空操作
            var a = new NativeArray<int>(16, Allocator.Temp);
            a[0] = 5;
            a.Dispose();
            Assert.Throws<InvalidOperationException>(() => a[0] = 1);
        }
    }
}
