using System;
using System.Diagnostics;
using EntJoy.ECS;

// 分块枚举的每调用建立成本：解析一次 vs 复用已解析查询，两条端到端读数。
internal static class EnumerateSetupBench
{
    private static int _sink;

    public static void Run(int entities, int iterations)
    {
        if (entities < 64) throw new ArgumentOutOfRangeException(nameof(entities));
        if (iterations < 1000) throw new ArgumentOutOfRangeException(nameof(iterations));

        var types = new[]
        {
            ComponentTypeManager.GetComponentType(typeof(A)),
            ComponentTypeManager.GetComponentType(typeof(B))
        };
        using var world = new World("enum-setup", threadSafe: false);
        var manager = world.EntityManager;
        for (int i = 0; i < entities; i++) manager.NewEntity(types);
        var resolved = manager.GetArchetypeQuery(new QueryBuilder().WithAll<A, B>());

        for (int i = 0; i < 64; i++) Resolve();
        for (int i = 0; i < 64; i++) EnumerateDefault();
        for (int i = 0; i < 64; i++) EnumerateResolved();

        double resolve = Time(Resolve);
        double byDefault = Time(EnumerateDefault);
        double byResolved = Time(EnumerateResolved);
        Console.WriteLine($"SETUP_RESULT entities={entities} iterations={iterations} resolve_ns={resolve:F1} " +
            $"enumerate_default_ns={byDefault:F1} enumerate_resolved_ns={byResolved:F1} saved_ns={byDefault - byResolved:F1} sink={_sink}");

        // 只做解析：相当于每帧重新把查询规则解析成缓存条目。
        void Resolve() => _sink += world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<A, B>()).MatchingArchetypes.Count;

        // 默认路径：Query<T0,T1>() 内部解析。
        void EnumerateDefault()
        {
            foreach (ref readonly var chunk in world.Query<A, B>()) _sink += chunk.Count;
        }

        // 复用已解析查询：跳过解析。
        void EnumerateResolved()
        {
            foreach (ref readonly var chunk in world.QueryChunks<A, B>(resolved)) _sink += chunk.Count;
        }

        double Time(Action body)
        {
            body();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++) body();
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds * 1_000_000 / iterations;
        }
    }
}
