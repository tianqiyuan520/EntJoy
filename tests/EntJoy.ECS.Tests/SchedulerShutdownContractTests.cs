using System;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [CollectionDefinition(nameof(SchedulerLifecycleCollection), DisableParallelization = true)]
    public class SchedulerLifecycleCollection
    {
    }

    [Collection(nameof(SchedulerLifecycleCollection))]
    public class SchedulerShutdownContractTests
    {
        // \u663e\u5f0f Shutdown \u540e\u4e0d\u5f97\u9759\u9ed8\u91cd\u5efa\u8c03\u5ea6\u5668\uff1a\u63d0\u4ea4\u5fc5\u987b\u5931\u8d25\uff0c\u76f4\u5230\u91cd\u65b0 Initialize\u3002
        [Fact]
        public void EnsureInitialized_AfterShutdown_Throws()
        {
            TestBackend.EnsureInitialized();
            JobScheduler.Shutdown();
            try
            {
                Assert.Throws<InvalidOperationException>(() => JobScheduler.EnsureInitialized());
            }
            finally
            {
                JobScheduler.Initialize(2);
            }
            Assert.True(JobScheduler.IsInitialized);
        }
    }
}
