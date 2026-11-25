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

    public static void Run(int count)
    {
        if (count < 4) throw new ArgumentOutOfRangeException(nameof(count));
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
            var entity = manager.NewEntity(archetypes[archetype]);
            entities[i] = entity;
            manager.Set(entity, new B { Value = 1 });
            manager.SetSharedComponent(entity, new Material { Value = (i & 1) == 0 ? 1 : 2 });
            manager.AddRelationship<RelMark>(entity, (i & 1) == 0 ? target : otherTarget);
            manager.SetComponentEnabled<Enabled>(entity, (i & 1) == 0);
            if ((i & 1) == 0) { sharedMatches++; enabledMatches++; relationshipMatches++; }
            if (archetype is 0 or 2) changedMatches++;
        }
        manager.ClearAllChangedBitMasks();
        for (int i = 0; i < count; i++)
            if ((i & 3) is 0 or 2) manager.Set(entities[i], new A { Value = 1 });

        Func<QuerySelection<A, B>> baselineQuery = () => world.Query<A, B>();
        Func<QuerySelection<A, B>> sharedQuery = () => world.Query<A, B>().WithShared(new Material { Value = 1 });
        Func<QuerySelection<A, B>> changedQuery = () => world.Query<A, B>().WithChanged<A>();
        Func<QuerySelection<A, B>> enabledQuery = () => world.Query<A, B>().WithEnabled<Enabled>();
        Func<QuerySelection<A, B>> relationshipQuery = () => world.Query<A, B>().WithRelationship<RelMark>(target);
        Action baseline = () => Accumulate(baselineQuery());
        Action shared = () => Accumulate(sharedQuery());
        Action changed = () => Accumulate(changedQuery());
        Action enabled = () => Accumulate(enabledQuery());
        Action relationship = () => Accumulate(relationshipQuery());

        Validate("all", baselineQuery, count);
        Validate("shared", sharedQuery, sharedMatches);
        Validate("changed", changedQuery, changedMatches);
        Validate("enabled", enabledQuery, enabledMatches);
        Validate("relationship", relationshipQuery, relationshipMatches);

        Console.WriteLine($"FILTER_MULTI_HEAD entities={count} archetypes=4 samples={Samples} repetitions={Repetitions} shared_match=50% changed_archetypes=2/4 enabled_match=50% relationship_match=50%");
        Measure("shared", baseline, shared);
        Measure("changed", baseline, changed);
        Measure("enabled", baseline, enabled);
        Measure("relationship", baseline, relationship);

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

        void Validate(string filter, Func<QuerySelection<A, B>> query, int expected)
        {
            int actualEntities = CountMatches(query());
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

    private static void Measure(string name, Action baseline, Action filtered)
    {
        var baseTimes = new double[Samples];
        var filteredTimes = new double[Samples];
        for (int i = 0; i < 20; i++) { baseline(); filtered(); }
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
        Console.WriteLine($"FILTER_MULTI filter={name} baseline_us={baselineMedian:F2} filtered_us={filteredMedian:F2} filtered_over_baseline={filteredMedian / baselineMedian:F4} samples={Samples} repetitions={Repetitions}");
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
