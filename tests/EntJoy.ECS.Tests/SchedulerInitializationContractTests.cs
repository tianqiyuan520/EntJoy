using System;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    // \u63d0\u4ea4\u5165\u53e3\u5728\u9996\u6b21\u4f7f\u7528\u524d\u542f\u52a8\u8c03\u5ea6\u5668\uff1b\u8fd9\u91cc\u9489\u4f4f\u542f\u52a8\u540e\u7684\u72b6\u6001\u4e0e\u5e42\u7b49\u6027\u3002
    // \u771f\u5b9e\u7684\u300c\u672a\u521d\u59cb\u5316\u300d\u573a\u666f\u9700\u8981\u72ec\u7acb\u8fdb\u7a0b\uff0c\u5355\u6d4b\u91cc\u4e0d\u62c6\u5168\u5c40\u8c03\u5ea6\u5668\u3002
    public class SchedulerInitializationContractTests
    {
        [Fact]
        public void Initialize_IsIdempotent_AndReportsState()
        {
            TestBackend.EnsureInitialized();
            Assert.True(JobScheduler.IsInitialized);

            JobScheduler.Initialize(2);
            JobScheduler.EnsureInitialized();

            Assert.True(JobScheduler.IsInitialized);
        }
    }
}
