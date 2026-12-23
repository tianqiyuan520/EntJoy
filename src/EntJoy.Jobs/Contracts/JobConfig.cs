using System.Collections.Generic;
namespace EntJoy.JobSystem
{
    /// <summary>
    /// 调度器初始化配置。字段是预设基线；NativeSettings 可按设置键覆盖预设值。
    /// </summary>
    public sealed class JobConfig
    {
        /// <summary>工作线程数；0 = 逻辑核数 − 1。</summary>
        public int Workers { get; set; }

        /// <summary>guided tile 调度（chunk → 剩余）；默认关，uniform 更通用。</summary>
        public bool Guided { get; set; }

        /// <summary>guided 每次分配的 tile 数下限。</summary>
        public int GuidedK { get; set; } = 4;

        /// <summary>guided 剩余量低于该值时不再切分。</summary>
        public int GuidedFloor { get; set; } = 16;

        /// <summary>主线程作为第 N+1 个执行者参与计算；默认关。</summary>
        public bool MainThreadAssist { get; set; }

        /// <summary>worker 绑定 CPU 亲和性；默认关，交给 OS 调度。</summary>
        public bool WorkerAffinity { get; set; }

        /// <summary>采集计时诊断样本；默认关。</summary>
        public bool TimingDiagnostics { get; set; }

        /// <summary>按元素跨度认领的上限；null = 用内置默认（1024），0 = 关闭按跨度认领。</summary>
        public int? ClaimSpan { get; set; }

        /// <summary>每次认领的 tile 上限；null = 用内置默认，0 = 逐 tile 认领。</summary>
        public int? ClaimBatch { get; set; }

        /// <summary>逐 job 学习认领几何；null = 用内置默认（开）。</summary>
        public bool? ClaimAdapt { get; set; }

        /// <summary>
        /// 原生调度器设置覆盖：键为文档里的设置名（沿用 <c>ENTJOY_*</c> 命名，如 <c>ENTJOY_SPIN_BUSY</c>），
        /// 值为字符串形式的设定值；null 值表示清除覆盖、回到内置默认。
        /// 在 <see cref="JobScheduler.Initialize(JobConfig)"/> 里于原生启动之前写入。
        /// </summary>
        public IReadOnlyDictionary<string, string> NativeSettings { get; set; }
    }
}
