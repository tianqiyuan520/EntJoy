namespace EntJoy.JobSystem
{
    /// <summary>
    /// 调度器初始化失败时的策略。两个入口共用同一段初始化序列，差别只在这里：
    /// <list type="bullet">
    /// <item><see cref="AllowFallback"/>：失败即回退 <c>ManagedJobScheduler</c>。测试脚手架与"没构建原生库"的宿主用这条。</item>
    /// <item><see cref="RequireNativeIfPresent"/>：原生库文件存在就必须装载成功，否则显式抛错。
    /// 存在却不加载会让整轮运行悄悄换成另一个后端（语义、性能、通过率全变），这种情形必须暴露。</item>
    /// </list>
    /// </summary>
    public enum SchedulerInitPolicy
    {
        AllowFallback,
        RequireNativeIfPresent,
    }
}
