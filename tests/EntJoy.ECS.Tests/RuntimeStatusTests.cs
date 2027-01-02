using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class RuntimeStatusTests
    {
        [Fact]
        public void GetStatus_ReportsInitializedBackendAndNativeIdentity()
        {
            TestBackend.EnsureInitialized();
            JobRuntimeStatus status = JobScheduler.GetStatus();

            Assert.NotEqual(JobRuntimeBackend.Uninitialized, status.Backend);
            Assert.Equal(JobScheduler.IsNative, status.Backend == JobRuntimeBackend.Native);
            Assert.Equal(JobScheduler.WorkerCount, status.WorkerCount);
            Assert.True(status.WorkerCount > 0);
            Assert.Equal(7u, status.ExpectedNativeDllAbi);
            Assert.Equal(10u, status.ExpectedNativeTranspiledAbi);

            if (status.NativeDllLoaded)
            {
                Assert.True(status.NativeDllFileFound);
                Assert.False(string.IsNullOrEmpty(status.NativeDllPath));
            }
            else
            {
                Assert.False(string.IsNullOrEmpty(status.LastNativeFailure));
            }
            if (status.Backend == JobRuntimeBackend.Native)
                Assert.Null(status.LastNativeFailure);

            if (status.NativeTranspiledLoaded)
            {
                Assert.False(string.IsNullOrEmpty(status.NativeTranspiledPath));
                Assert.Null(status.LastTranspiledFailure);
            }

            Assert.Equal(status.Backend == JobRuntimeBackend.Native && status.NativeTranspiledLoaded, status.CanUseTranspiledJobs);
            Assert.Equal(status.CanUseTranspiledJobs && status.HasIspcKernels, status.CanUseIspcJobs);
            if (status.LiveNativeHandles.HasValue)
                Assert.True(status.LiveNativeHandles.Value >= 0);
            Assert.False(string.IsNullOrEmpty(status.ToString()));
        }
    }
}
