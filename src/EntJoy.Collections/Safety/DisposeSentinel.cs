using System;
using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// 泄漏检测（Debug 构建专用）：容器构造时按 safety index 注册，Dispose 时注销；未注销的条目留在表内，
/// 由 <see cref="LeakedCount"/> 观察（不做自动扫描：扫描会引入额外引用与时机问题）。不能放成容器的
/// 托管引用字段（会让 struct 含托管引用）；index 在容器生命周期内唯一（Allocate 不复用直到 Dispose 归还）。
/// </summary>
public class DisposeSentinel
{
    private static readonly ConcurrentDictionary<int, DisposeSentinel> s_registry = new();

    /// <summary>当前未 Dispose 的 NativeContainer 数量（内存分析器用；仅 Debug 注册，Release 恒 0）。</summary>
    public static int LeakedCount => s_registry.Count;

    private readonly int _safetyIndex;


    public DisposeSentinel(int safetyIndex)
    {
        _safetyIndex = safetyIndex;
    }

    /// <summary>将 sentinel 注册到静态表（容器构造时调用，仅 Debug）。</summary>
    public static DisposeSentinel Register(int safetyIndex, string callSite)
    {
        _ = callSite;   // 调用点信息只用于调试断点，不再保存：没有读者，保存等于纯分配。
        var s = new DisposeSentinel(safetyIndex);
        s_registry[safetyIndex] = s;
        return s;
    }

    /// <summary>按 safety index 注销（容器 Dispose 时调用，仅 Debug）。</summary>
    public static void Unregister(int safetyIndex)
    {
        s_registry.TryRemove(safetyIndex, out _);
    }

}