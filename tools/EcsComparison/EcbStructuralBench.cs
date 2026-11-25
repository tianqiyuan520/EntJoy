using System;
using System.Diagnostics;
using EntJoy.ECS;
using EntWorld = EntJoy.ECS.World;

internal static unsafe class EcbStructuralBench
{
    public static void Run(int count, int rounds)
    {
        if (count < 1 || rounds < 3) throw new ArgumentOutOfRangeException();

        var types2 = new[]
        {
            ComponentTypeManager.GetComponentType(typeof(A)),
            ComponentTypeManager.GetComponentType(typeof(B))
        };
        var types3 = new[]
        {
            types2[0], types2[1], ComponentTypeManager.GetComponentType(typeof(C))
        };
        using var world = new EntWorld("ecb-structural", threadSafe: false);
        var manager = world.EntityManager;
        var entities = new Entity[count];
        using var ecb = new DeferredCommandBuffer();
        Console.WriteLine($"STRUCT_ECB_HEAD entities={count} rounds={rounds} api=direct-vs-record-plus-playback");

        MeasureCreate("create", rounds, () =>
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < count; i++) entities[i] = manager.NewEntity(types2);
            timer.Stop();
            DestroyBuffer(manager, entities, count);
            return timer.Elapsed.TotalMicroseconds;
        }, () =>
        {
            double record = Timed(() => ecb.CreateEntitiesRange(count, types2));
            int commands = ecb.CommandCount;
            double playback = Timed(() => ecb.Playback(manager));
            if (ecb.CreatedEntityCount != count) throw new InvalidOperationException("ECB create count mismatch");
            manager.DestroyEntities(ecb.CreatedEntities, count);
            return (record, playback, commands);
        });

        MeasurePerEntity("add", rounds,
            () =>
            {
                CreateBase(manager, entities, count, types2);
                double elapsed = Timed(() =>
                {
                    for (int i = 0; i < count; i++) manager.AddComponent(entities[i], default(C));
                });
                DestroyBuffer(manager, entities, count);
                return elapsed;
            },
            () =>
            {
                CreateBase(manager, entities, count, types2);
                double record = Timed(() =>
                {
                    for (int i = 0; i < count; i++) ecb.AddComponent(entities[i], default(C));
                });
                int commands = ecb.CommandCount;
                double playback = Timed(() => ecb.Playback(manager));
                if (ecb.CommandCount != 0) throw new InvalidOperationException("ECB add batch was not consumed");
                DestroyBuffer(manager, entities, count);
                return (record, playback, commands);
            });

        MeasurePerEntity("remove", rounds,
            () =>
            {
                CreateBase(manager, entities, count, types3);
                double elapsed = Timed(() =>
                {
                    for (int i = 0; i < count; i++) manager.RemoveComponent<C>(entities[i]);
                });
                DestroyBuffer(manager, entities, count);
                return elapsed;
            },
            () =>
            {
                CreateBase(manager, entities, count, types3);
                double record = Timed(() =>
                {
                    for (int i = 0; i < count; i++) ecb.RemoveComponent<C>(entities[i]);
                });
                int commands = ecb.CommandCount;
                double playback = Timed(() => ecb.Playback(manager));
                DestroyBuffer(manager, entities, count);
                return (record, playback, commands);
            });

        MeasurePerEntity("destroy", rounds,
            () =>
            {
                CreateBase(manager, entities, count, types2);
                return Timed(() =>
                {
                    for (int i = 0; i < count; i++) manager.DestroyEntity(entities[i]);
                });
            },
            () =>
            {
                CreateBase(manager, entities, count, types2);
                double record = Timed(() =>
                {
                    for (int i = 0; i < count; i++) ecb.DestroyEntity(entities[i]);
                });
                int commands = ecb.CommandCount;
                if (ecb.DestroyedEntityCount != count) throw new InvalidOperationException("ECB destroy entity count mismatch");
                double playback = Timed(() => ecb.Playback(manager));
                if (ecb.DestroyedEntityCount != 0) throw new InvalidOperationException("ECB destroy batch was not consumed");
                return (record, playback, commands);
            });

        MeasurePerEntity("destroy-range", rounds,
            () =>
            {
                CreateBase(manager, entities, count, types2);
                return Timed(() => DestroyBuffer(manager, entities, count));
            },
            () =>
            {
                CreateBase(manager, entities, count, types2);
                double record = Timed(() => ecb.DestroyEntities(entities.AsSpan(0, count)));
                int commands = ecb.CommandCount;
                if (ecb.DestroyedEntityCount != count) throw new InvalidOperationException("ECB destroy range entity count mismatch");
                double playback = Timed(() => ecb.Playback(manager));
                if (ecb.DestroyedEntityCount != 0) throw new InvalidOperationException("ECB destroy range batch was not consumed");
                return (record, playback, commands);
            });

        void MeasureCreate(string operation, int sampleCount, Func<double> direct, Func<(double Record, double Playback, int Commands)> deferred)
        {
            var directTimes = new double[sampleCount];
            var recordTimes = new double[sampleCount];
            var playbackTimes = new double[sampleCount];
            for (int r = -1; r < sampleCount; r++)
            {
                if ((r & 1) == 0)
                {
                    var e = deferred();
                    if (e.Commands != 1) throw new InvalidOperationException("ECB create command count mismatch");
                    if (r >= 0) { recordTimes[r] = e.Record; playbackTimes[r] = e.Playback; }
                    var d = direct();
                    if (r >= 0) directTimes[r] = d;
                }
                else
                {
                    var d = direct();
                    if (r >= 0) directTimes[r] = d;
                    var e = deferred();
                    if (e.Commands != 1) throw new InvalidOperationException("ECB create command count mismatch");
                    if (r >= 0) { recordTimes[r] = e.Record; playbackTimes[r] = e.Playback; }
                }
            }
            Print(operation, directTimes, recordTimes, playbackTimes, sampleCount);
        }

        void MeasurePerEntity(string operation, int sampleCount,
            Func<double> direct,
            Func<(double Record, double Playback, int Commands)> deferred)
        {
            var directTimes = new double[sampleCount];
            var recordTimes = new double[sampleCount];
            var playbackTimes = new double[sampleCount];
            int expectedCommands = operation is "destroy" or "destroy-range" ? 1 : count;
            for (int r = -1; r < sampleCount; r++)
            {
                if ((r & 1) == 0)
                {
                    var e = deferred();
                    if (e.Commands != expectedCommands) throw new InvalidOperationException("ECB per-entity command count mismatch");
                    if (r >= 0) { recordTimes[r] = e.Record; playbackTimes[r] = e.Playback; }
                    var d = direct();
                    if (r >= 0) directTimes[r] = d;
                }
                else
                {
                    var d = direct();
                    if (r >= 0) directTimes[r] = d;
                    var e = deferred();
                    if (e.Commands != expectedCommands) throw new InvalidOperationException("ECB per-entity command count mismatch");
                    if (r >= 0) { recordTimes[r] = e.Record; playbackTimes[r] = e.Playback; }
                }
            }
            Print(operation, directTimes, recordTimes, playbackTimes, sampleCount);
        }

        void Print(string operation, double[] direct, double[] record, double[] playback, int samples)
        {
            var totals = new double[samples];
            for (int i = 0; i < samples; i++) totals[i] = record[i] + playback[i];
            double totalMedian = Median(totals);
            double directMedian = Median(direct);
            double recordMedian = Median(record);
            double playbackMedian = Median(playback);
            int commands = operation is "create" or "destroy" ? 1 : count;
            Console.WriteLine($"STRUCT_ECB op={operation} direct_us={directMedian:F1} record_us={recordMedian:F1} playback_us={playbackMedian:F1} ecb_total_us={totalMedian:F1} ratio={(totalMedian / directMedian):F4} commands={commands} samples={samples} entities={count}");
        }
    }

    private static void CreateBase(EntityManager manager, Entity[] entities, int count, ComponentType[] types)
    {
        for (int i = 0; i < count; i++) entities[i] = manager.NewEntity(types);
    }

    private static void DestroyBuffer(EntityManager manager, Entity[] entities, int count)
    {
        fixed (Entity* pointer = entities) manager.DestroyEntities(pointer, count);
    }

    private static double Timed(Action action)
    {
        var timer = Stopwatch.StartNew();
        action();
        timer.Stop();
        return timer.Elapsed.TotalMicroseconds;
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        int middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }
}
