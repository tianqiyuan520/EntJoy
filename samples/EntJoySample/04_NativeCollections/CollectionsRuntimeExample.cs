using EntJoy.Collections;

namespace EntJoySample.Collections;

internal static class CollectionsRuntimeExample
{
    // 启用这个入口可以查看 NativeList 的非拥有视图如何随扩容失效。
    // public static void Main() => Run();

    private static void Run()
    {
        using var values = new NativeList<int>(1);
        values.Add(11);
        using var view = values.AsArray();
        // 初始容量为 1，添加第二项后应重新获取视图。
        values.Add(22);
        if (view.IsCreated) throw new InvalidOperationException("The list moved, so the old view should be invalid.");

        using var current = values.AsArray();
        ReadOnlySpan<int> span = current.AsReadOnlySpan();
        if (span[0] != 11 || span[1] != 22) throw new InvalidOperationException("Unexpected list contents.");

        // 临时容器用 using 限定在当前方法内。
        using var scratch = new NativeArray<int>(1, Allocator.Temp);
        scratch.AsSpan()[0] = span[1];
        Console.WriteLine($"Collections: refreshed list view; scoped Temp value={scratch[0]}");
    }
}
