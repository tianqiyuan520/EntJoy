using System;
using System.Diagnostics;
using EntJoy.ECS;
using EntWorld = EntJoy.ECS.World;

public struct FilterTag0 : IComponentData { public int Value; }
public struct FilterTag1 : IComponentData { public int Value; }
public struct FilterTag2 : IComponentData { public int Value; }
public struct FilterTag3 : IComponentData { public int Value; }

internal static class MultiArchetypeFilterBench
{
    private const int Samples = 7;
    private const int Repetitions = 256;

    public static void Run(int count, int relationshipPermille = 500)
    {
        if (count < 4) throw new ArgumentOutOfRangeException(nameof(count));
        if (relationshipPermille < 0 || relationshipPermille > 1000) throw new ArgumentOutOfRangeException(nameof(relationshipPermille));
        using var world = new EntWorld("multi-archetype-filter", threadSafe: false);
        var manager = world.EntityManager;
        var target = manager.NewEntity(typeof(A));
        var otherTarget = manager.NewEntity(typeof(A));
        var entities = new Entity[count];
        int sharedMatches = 0;
        int changedMatches = 0;
        int enabledMatches = 0;
        int relationshipMatches = 0;
        Type[][] archetypes =
        {
            new[] { typeof(A), typeof(B), typeof(Material), typeof(Enabled), typeof(RelMark), typeof(FilterTag0) },
            new[] { typeof(A), typeof(B), typeof(Material), typeof(Enabled), typeof(RelMark), typeof(FilterTag1) },
            new[] { typeof(A), typeof(B), typeof(Material), typeof(Enabled), typeof(RelMark), typeof(FilterTag2) },
            new[] { typeof(A), typeof(B), typeof(Material), typeof(Enabled), typeof(RelMark), typeof(FilterTag3) },
        };

        for (int i = 0; i < count; i++)
        {
            int archetype = i & 3;
            // 关系命中率按请求的千分比铺开，其余过滤保持 50% 命中，互不耦合。
            bool relationHit = (i % 1000) < relationshipPermille;
            var entity = manager.NewEntity(archetypes[archetype]);
            entities[i] = entity;
            manager.Set(entity, new B { Value = 1 });
            manager.SetSharedComponent(entity, new Material { Value = (i & 1) == 0 ? 1 : 2 });
            manager.AddRelationship<RelMark>(entity, relationHit ? target : otherTarget);
            manager.SetComponentEnabled<Enabled>(entity, (i & 1) == 0);
            if ((i & 1) == 0) { sharedMatches++; enabledMatches++; }
            if (relationHit) relationshipMatches++;
            if (archetype is 0 or 2) changedMatches++;
        }
        manager.ClearAllChangedBitMasks();
        for (int i = 0; i < count; i++)
            if ((i & 3) is 0 or 2) manager.Set(entities[i], new A { Value = 1 });

        // 查询只构造一次：WithShared 要把过滤值装箱，逐次构造会把 GC 压力算进过滤耗时。
        QuerySelection<A, B> baselineQuery = world.Query<A, B>();
        QuerySelection<A, B> sharedQuery = world.Query<A, B>().WithShared(new Material { Value = 1 });
        QuerySelection<A, B> changedQuery = world.Query<A, B>().WithChanged();
        QuerySelection<A, B> enabledQuery = world.Query<A, B>().WithEnabled<Enabled>();
        QuerySelection<A, B> relationshipQuery = world.Query<A, B>().WithRelationship<RelMark>(target);
        Action baseline = () => Accumulate(baselineQuery);
        Action shared = () => Accumulate(sharedQuery);
        Action changed = () => Accumulate(changedQuery);
        Action enabled = () => Accumulate(enabledQuery);
        Action relationship = () => Accumulate(relationshipQuery);

        // 四条过滤配对共用同一条 baseline：先把它与四个过滤臂一起跑进稳态，
        // 否则第一条配对读到分层编译的慢档，比值会随测量顺序变化。
        for (int i = 0; i < 200; i++) { baseline(); shared(); changed(); enabled(); relationship(); }

        Validate("all", baselineQuery, count);
        Validate("shared", sharedQuery, sharedMatches);
        Validate("changed", changedQuery, changedMatches);
        Validate("enabled", enabledQuery, enabledMatches);
        Validate("relationship", relationshipQuery, relationshipMatches);

        Console.WriteLine($"FILTER_MULTI_HEAD entities={count} archetypes=4 samples={Samples} repetitions={Repetitions} shared_match=50% changed_archetypes=2/4 enabled_match=50% relationship_match={relationshipMatches} baseline_chunks={CountChunks(baselineQuery)} shared_chunks={CountChunks(sharedQuery)}");

        // 只测一条过滤臂时用独立进程跑（ENTJOY_FILTER_ONLY=shared|changed|enabled|relationship），
        // 相邻配对会在同一进程里互相影响共享值/变更位的缓存状态。
        string only = Environment.GetEnvironmentVariable("ENTJOY_FILTER_ONLY");
        bool Wants(string name) => string.IsNullOrEmpty(only) || only == "all" || only == name;
        if (Wants("shared")) Measure("shared", baseline, shared);
        if (Wants("changed")) Measure("changed", baseline, changed);
        if (Wants("enabled")) Measure("enabled", baseline, enabled);
        if (Wants("relationship")) Measure("relationship", baseline, relationship);

        void Accumulate(QuerySelection<A, B> query)
        {
            long sum = 0;
            foreach (var chunk in query)
            {
                var a = chunk.ReadOnlySpan<A>();
                var b = chunk.ReadOnlySpan<B>();
                for (int i = 0; i < a.Length; i++) sum += a[i].Value + b[i].Value;
            }
            _sink += sum;
        }

        void Validate(string filter, QuerySelection<A, B> query, int expected)
        {
            int actualEntities = CountMatches(query);
            if (actualEntities != expected) throw new InvalidOperationException($"Multi-archetype filter mismatch: {filter}, expected={expected}, actual={actualEntities}");
        }
    }

    private static long _sink;

    private static int CountMatches(QuerySelection<A, B> query)
    {
        int count = 0;
        foreach (var chunk in query) count += chunk.ReadOnlySpan<A>().Length;
        return count;
    }

    private static int CountChunks(QuerySelection<A, B> query)
    {
        int chunks = 0;
        foreach (var chunk in query) chunks++;
        return chunks;
    }

    private static void Measure(string name, Action baseline, Action filtered)
    {
        var baseTimes = new double[Samples];
        var filteredTimes = new double[Samples];
        // 每条配对先把基线单独跑热：第一条配对否则会读到整条路径的冷态，
        // 基线被抬高到其余配对的两三倍，比值随测量顺序漂移。
        for (int i = 0; i < 100; i++) baseline();
        for (int i = 0; i < 20; i++) { baseline(); filtered(); }
        // 分层编译的最终档由后台重编译产出，就绪时刻按墙钟计；只按次数预热会让首个窗口跨在换档中途。
        var settle = Stopwatch.StartNew();
        while (settle.ElapsedMilliseconds < ComparisonTiming.SteadyStateMs) { baseline(); filtered(); }
        settle.Stop();
        for (int sample = 0; sample < Samples; sample++)
        {
            Action first = (sample & 1) == 0 ? baseline : filtered;
            Action second = (sample & 1) == 0 ? filtered : baseline;
            double firstTime = Run(first);
            double secondTime = Run(second);
            if ((sample & 1) == 0) { baseTimes[sample] = firstTime; filteredTimes[sample] = secondTime; }
            else { filteredTimes[sample] = firstTime; baseTimes[sample] = secondTime; }
        }
        double baselineMedian = Median(baseTimes);
        double filteredMedian = Median(filteredTimes);
        // 两臂各自取中值再相除时，分子分母可能来自不同的编译档；逐样本相除后取中值只受窗口内翻转影响。
        var ratios = new double[Samples];
        for (int i = 0; i < Samples; i++) ratios[i] = filteredTimes[i] / baseTimes[i];
        double baselineMin = baseTimes[0];
        double baselineMax = baseTimes[0];
        for (int i = 1; i < Samples; i++)
        {
            if (baseTimes[i] < baselineMin) baselineMin = baseTimes[i];
            if (baseTimes[i] > baselineMax) baselineMax = baseTimes[i];
        }
        Console.WriteLine($"FILTER_MULTI filter={name} baseline_us={baselineMedian:F2} filtered_us={filteredMedian:F2} filtered_over_baseline={Median(ratios):F4} ratio_of_medians={filteredMedian / baselineMedian:F4} baseline_min_us={baselineMin:F2} baseline_max_us={baselineMax:F2} samples={Samples} repetitions={Repetitions}");
    }

    private static double Run(Action action)
    {
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < Repetitions; i++) action();
        timer.Stop();
        return timer.Elapsed.TotalMicroseconds / Repetitions;
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }
}
