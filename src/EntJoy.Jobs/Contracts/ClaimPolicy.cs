namespace EntJoy.JobSystem
{
    /// <summary>
    /// 扁平 `IJobParallelFor` 的认领几何（claim geometry）：worker 以什么顺序、什么粒度去"认领"工作单元。
    /// 落地为调用点参数：几何依赖内核的访问模式，不是 job 名字，因此由调度方在每个调用点声明；框架不按 job 名特判，
    /// 也没有全局开关。数值与 native `kClaimGeom{Auto,Spread,Adjacent}` 一一对应（跨 ABI 传 int）。
    /// </summary>
    public enum ClaimPolicy
    {
        /// <summary>
        /// 缺省：不声明几何。框架按批表第四字段（诊断覆盖）→ 逐 job 学习 → 全局 env → <see cref="Adjacent"/> 解析。
        /// </summary>
        Auto = 0,

        /// <summary>
        /// 每个 worker 独占一段连续工作单元，只在自己那段推进；空了才去别的段尾部窃取。
        /// 等于 Unity 扁平 `IJobParallelFor` 的"静态大块 + 尾部窃取"模型。
        /// 适合：元素级代价低、且集中竞争同一批原子计数器（count/place）的内核 —— 消除共享游标的 cacheline 争用。
        /// </summary>
        Spread = 1,

        /// <summary>
        /// 共享游标按顺序发相邻窗口：同一时刻的 N 个 worker 落在 N 个相邻窗口上，
        /// 于是它们共享的邻居表/cell 计数器 cacheline 是热的。适合：空间局部性敏感（邻居扫描、gather）的内核。
        /// <see cref="Auto"/> 解析链的末端就是它。
        /// </summary>
        Adjacent = 2,
    }
}
