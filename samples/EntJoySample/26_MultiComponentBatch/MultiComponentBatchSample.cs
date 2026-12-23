using System;
using EntJoy.Collections;
using EntJoy.ECS;

namespace EntJoySample.MultiComponentBatch
{
    internal struct SamplePosition : IComponentData { public int X; }
    internal struct SampleVelocity : IComponentData { public int X; }
    internal struct SampleHealth : IComponentData { public int Value; }
    internal struct SampleFlag : IEnableableComponent { public int Value; }

    internal static class MultiComponentBatchSample
    {
        public static void Main()
        {
            using var world = new World("tuple-batch-sample");
            var em = world.EntityManager;

            Entity actor = em.NewEntity(typeof(SamplePosition), typeof(SampleVelocity), typeof(SampleHealth), typeof(SampleFlag));
            em.Set(actor, new SamplePosition { X = 10 }, new SampleVelocity { X = 2 }, new SampleHealth { Value = 100 });
            var initial = em.Get<SamplePosition, SampleVelocity, SampleHealth>(actor);
            Console.WriteLine($"Get: position={initial.Item1.X} velocity={initial.Item2.X} health={initial.Item3.Value}");

            em.Set<SamplePosition, SampleVelocity, SampleHealth>(actor, (
                new SamplePosition { X = 14 }, new SampleVelocity { X = 4 }, new SampleHealth { Value = 90 }));
            if (!em.TryGet<SamplePosition, SampleVelocity, SampleHealth>(actor, out var current))
                throw new InvalidOperationException("Expected the complete entity to succeed.");
            Console.WriteLine($"Set/TryGet: position={current.Item1.X} velocity={current.Item2.X} health={current.Item3.Value}");

            Entity partial = em.NewEntity(typeof(SamplePosition));
            bool hasAll = em.TryGet<SamplePosition, SampleVelocity, SampleHealth>(partial, out var missing);
            Console.WriteLine($"Missing: success={hasAll} default={missing.Item1.X}/{missing.Item2.X}/{missing.Item3.Value}");

            Entity other = em.NewEntity(typeof(SamplePosition), typeof(SampleVelocity), typeof(SampleHealth), typeof(SampleFlag));
            em.Set(other, new SamplePosition { X = 20 }, new SampleVelocity { X = 5 }, new SampleHealth { Value = 110 });
            em.SetComponentEnabled<SampleFlag>(actor, false);

            var query = world.CreateEntityQuery(new QueryBuilder()
                .WithAll<SamplePosition, SampleVelocity, SampleHealth>()
                .WithDisabled<SampleFlag>());
            using (var rows = query.ToComponentTupleArray<SamplePosition, SampleVelocity, SampleHealth>(Allocator.Temp))
                Console.WriteLine($"Query read: rows={rows.Length} position={rows[0].Item1.X} velocity={rows[0].Item2.X} health={rows[0].Item3.Value}");

            int processed = query.SetComponents<SamplePosition, SampleVelocity, SampleHealth>(new[]
            {
                (new SamplePosition { X = 30 }, new SampleVelocity { X = 6 }, new SampleHealth { Value = 70 })
            });
            Console.WriteLine($"Query write: processed={processed} actor=({Format(em.Get<SamplePosition, SampleVelocity, SampleHealth>(actor))}) other=({Format(em.Get<SamplePosition, SampleVelocity, SampleHealth>(other))})");

            var projection = world.CreateEntityQuery(new QueryBuilder().WithAll<SamplePosition>());
            using (var rows = projection.ToComponentTupleArray<SamplePosition, SampleVelocity, SampleHealth>(Allocator.Temp))
                Console.WriteLine($"Query projection: rows={rows.Length} skipped={projection.CalculateEntityCount() - rows.Length}");
        }

        private static string Format((SamplePosition, SampleVelocity, SampleHealth) value)
            => $"{value.Item1.X}/{value.Item2.X}/{value.Item3.Value}";
    }
}
