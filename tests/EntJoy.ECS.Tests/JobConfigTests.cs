using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// JobConfig 是初始化的唯一配置入口。默认构造必须等价于此前的无参初始化，
    /// 否则引用方升级后会静默换一套调度行为。
    /// </summary>
    public class JobConfigTests
    {
        // 用例不改变全局调度参数：Initialize 全进程只有一次，改了会污染同进程内的其余用例。
        [Fact]
        public void DefaultsMatchBuiltInBehaviour()
        {
            var config = new JobConfig();

            Assert.Equal(0, config.Workers);
            Assert.False(config.Guided);
            Assert.Equal(4, config.GuidedK);
            Assert.Equal(16, config.GuidedFloor);
            Assert.False(config.MainThreadAssist);
            Assert.False(config.WorkerAffinity);
            Assert.False(config.TimingDiagnostics);
            Assert.Null(config.ClaimSpan);
            Assert.Null(config.ClaimBatch);
            Assert.Null(config.ClaimAdapt);
        }

        [Fact]
        public void InitializeWithDefaultsKeepsGuidedOff()
        {
            JobScheduler.Initialize(new JobConfig());

            Assert.True(JobScheduler.IsInitialized);
            Assert.False(NativeJobScheduler.GuidedEnabled);
        }
    }
}
