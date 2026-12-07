using System;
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
    }
}
