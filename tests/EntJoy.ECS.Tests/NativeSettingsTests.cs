using System;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// 原生调度器设置：代码侧按名覆盖，环境变量只在未覆盖时兜底。
    /// 名字与环境变量一致，见 docs/public/Gates-and-Flags.md。
    /// </summary>
    public class NativeSettingsTests
    {
        private const string Setting = "ENTJOY_JOB_BATCH_TABLE_DUMP";

        [Fact]
        public void UnknownName_IsRejected()
        {
            TestBackend.EnsureInitialized();
            Assert.False(NativeJobScheduler.ConfigureNativeSetting("ENTJOY_NOT_A_SETTING", "1"));
            Assert.Null(NativeJobScheduler.GetNativeSetting("ENTJOY_NOT_A_SETTING"));
        }

        [Fact]
        public void KnownName_RoundTripsAndClears()
        {
            TestBackend.EnsureInitialized();
            if (NativeJobScheduler.UseFallback) return;

            try
            {
                Assert.True(NativeJobScheduler.ConfigureNativeSetting(Setting, "1"));
                Assert.Equal("1", NativeJobScheduler.GetNativeSetting(Setting));

                Assert.True(NativeJobScheduler.ConfigureNativeSetting(Setting, null));
                Assert.NotEqual("1", NativeJobScheduler.GetNativeSetting(Setting));
            }
            finally
            {
                NativeJobScheduler.ConfigureNativeSetting(Setting, null);
            }
        }
    }
}
