using System;
using System.Reflection;
using System.Threading;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// BatchScope 的所有权契约：一个批归创建它的线程独占，提交结果按 Add 次数一一对应。
    /// 后端在构造期冻结，批内不再切换——混用后端会让已提交的作业失去等待方。
    /// </summary>
    public class BatchScopeOwnershipTests
    {
        private struct WriteOneJob : IJob
        {
            public NativeArray<int> Target;
            public void Execute() => Target[0] = 1;
        }

        private struct NoopJob : IJob
        {
            public void Execute() { }
        }

        [Fact]
        public void Submit_ReturnsOneHandlePerAdd()
        {
            TestBackend.EnsureInitialized();
            const int count = 8;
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
                var handles = batch.Submit();
                Assert.Equal(count, handles.Length);
                batch.CompleteAll();
                for (int i = 0; i < count; i++) Assert.Equal(1, buffers[i][0]);
            }
            finally
            {
                for (int i = 0; i < count; i++) buffers[i].Dispose();
            }
        }

        [Fact]
        public void AddFromAnotherThread_Throws()
        {
            TestBackend.EnsureInitialized();
            var buffer = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                using var batch = new BatchScope();
                Exception? observed = null;
                var thread = new Thread(() =>
                {
                    try
                    {
                        var job = new WriteOneJob { Target = buffer };
                        batch.Add(ref job);
                    }
                    catch (Exception error) { observed = error; }
                });
                thread.Start();
                thread.Join();

                Assert.IsType<InvalidOperationException>(observed);
                Assert.Equal(0, batch.Count);
            }
            finally { buffer.Dispose(); }
        }

        [Fact]
        public void SubmitFromAnotherThread_AfterSeal_Throws()
        {
            TestBackend.EnsureInitialized();
            using var batch = new BatchScope();
            var job = new NoopJob();
            batch.Add(ref job);
            batch.Submit();

            Exception observed = null;
            var thread = new Thread(() =>
            {
                try { batch.Submit(); }
                catch (Exception error) { observed = error; }
            });
            thread.Start();
            thread.Join();

            Assert.IsType<InvalidOperationException>(observed);
            batch.CompleteAll();
        }

        [Fact]
        public void Submit_PartialNativeRejection_WaitsAcceptedAndAbandonsScope()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var target = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                var batch = new BatchScope();
                try
                {
                    var job = new WriteOneJob { Target = target };
                    batch.Add(ref job);
                    batch.Add(ref job);

                    var itemsField = typeof(BatchScope).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(itemsField);
                    var items = Assert.IsAssignableFrom<Array>(itemsField!.GetValue(batch));
                    var descType = items.GetType().GetElementType()!;
                    var funcField = descType.GetField("Func", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    Assert.NotNull(funcField);
                    object descriptor = items.GetValue(1)!;
                    funcField!.SetValue(descriptor, IntPtr.Zero);
                    items.SetValue(descriptor, 1);

                    var error = Assert.Throws<InvalidOperationException>(() => batch.Submit());
                    Assert.Contains("1/2", error.Message);
                    Assert.Equal(1, target[0]);
                    Assert.Equal(0, batch.Count);
                    Assert.Throws<InvalidOperationException>(() => batch.Submit());
                }
                finally
                {
                    // 失败批在 Dispose 时仍显式报错，调用方不能把部分提交当作正常批忽略。
                    Assert.Throws<InvalidOperationException>(() => batch.Dispose());
                }
            }
            finally { target.Dispose(); }
        }
    }
}
