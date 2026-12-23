using System;
using EntJoy.Collections;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class HeterogeneousQueryBatchTests
    {
        private struct Qa : IComponentData { public int X; }
        private struct Qb : IComponentData { public int X; }
        private struct Qc : IComponentData { public int X; }
        private struct Qflag : IEnableableComponent { public int X; }
        private struct Qshared : ISharedComponentData { public int X; }

        [Fact]
        public void GeneratedQueryTupleReadAppliesMasksAndSkipsChunksWithoutAllRequestedColumns()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HeterogeneousQueryRead");
            var em = world.EntityManager;
            Entity disabled = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qc), typeof(Qflag));
            Entity enabled = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qc), typeof(Qflag));
            Entity missingC = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qflag));
            Entity missingB = em.NewEntity(typeof(Qa), typeof(Qc), typeof(Qflag));
            em.Set(disabled, new Qa { X = 1 }); em.Set(disabled, new Qb { X = 10 }); em.Set(disabled, new Qc { X = 100 });
            em.Set(enabled, new Qa { X = 2 }); em.Set(enabled, new Qb { X = 20 }); em.Set(enabled, new Qc { X = 200 });
            em.Set(missingC, new Qa { X = 3 }); em.Set(missingC, new Qb { X = 30 });
            em.Set(missingB, new Qa { X = 4 }); em.Set(missingB, new Qc { X = 400 });
            em.SetComponentEnabled<Qflag>(disabled, false);
            em.SetComponentEnabled<Qflag>(missingC, false);

            var disabledQuery = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa, Qb, Qc>().WithDisabled<Qflag>());
            using (var rows = disabledQuery.ToComponentTupleArray<Qa, Qb, Qc>(Allocator.Temp))
            {
                Assert.Equal(1, rows.Length);
                var row = rows[0];
                Assert.Equal((1, 10, 100), (row.Item1.X, row.Item2.X, row.Item3.X));
            }
            var enabledQuery = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa, Qb, Qc>().WithEnabled<Qflag>());
            using (var rows = enabledQuery.ToComponentTupleArray<Qa, Qb, Qc>(Allocator.Temp))
            {
                Assert.Equal(1, rows.Length);
                var row = rows[0];
                Assert.Equal((2, 20, 200), (row.Item1.X, row.Item2.X, row.Item3.X));
            }
            var allColumns = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa, Qb, Qc>());
            using (var rows = allColumns.ToComponentTupleArray<Qa, Qb, Qc>(Allocator.Temp))
            {
                Assert.Equal(2, rows.Length);
                Assert.Equal((1, 10, 100, 2, 20, 200),
                    (rows[0].Item1.X, rows[0].Item2.X, rows[0].Item3.X, rows[1].Item1.X, rows[1].Item2.X, rows[1].Item3.X));
            }
            using (var rows = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa>()).ToComponentTupleArray<Qa, Qb, Qc>(Allocator.Temp))
                Assert.Equal(2, rows.Length);
            using (var rows = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa>().WithNone<Qb>()).ToComponentTupleArray<Qa, Qb>(Allocator.Temp))
                Assert.Equal(0, rows.Length);
        }

        [Fact]
        public void GeneratedQueryTupleWriteValidatesWholeBatchBeforeOrdinaryStructuralWrites()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HeterogeneousQueryWrite");
            var em = world.EntityManager;
            Entity first = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qc), typeof(Qflag));
            Entity second = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qc), typeof(Qflag));
            Entity missingC = em.NewEntity(typeof(Qa), typeof(Qb), typeof(Qflag));
            em.Set(first, new Qa { X = 1 }); em.Set(first, new Qb { X = 10 }); em.Set(first, new Qc { X = 100 });
            em.Set(second, new Qa { X = 2 }); em.Set(second, new Qb { X = 20 }); em.Set(second, new Qc { X = 200 });
            em.Set(missingC, new Qa { X = 3 }); em.Set(missingC, new Qb { X = 30 });
            em.SetComponentEnabled<Qflag>(first, false);
            em.SetComponentEnabled<Qflag>(missingC, false);
            var query = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa, Qb>().WithDisabled<Qflag>());

            Assert.Throws<ArgumentException>(() => query.SetComponents<Qa, Qb, Qc>(new[]
            {
                (new Qa { X = 500 }, new Qb { X = 500 }, new Qc { X = 500 })
            }));
            Assert.Equal((1, 10, 100), (em.GetComponent<Qa>(first).X, em.GetComponent<Qb>(first).X, em.GetComponent<Qc>(first).X));

            Assert.Throws<InvalidOperationException>(() => query.SetComponents<Qa, Qb, Qc>(new[]
            {
                (new Qa { X = 500 }, new Qb { X = 500 }, new Qc { X = 500 }),
                (new Qa { X = 501 }, new Qb { X = 501 }, new Qc { X = 501 })
            }));
            Assert.Equal((1, 10, 100), (em.GetComponent<Qa>(first).X, em.GetComponent<Qb>(first).X, em.GetComponent<Qc>(first).X));
            Assert.Equal((3, 30), (em.GetComponent<Qa>(missingC).X, em.GetComponent<Qb>(missingC).X));

            em.SetComponentEnabled<Qflag>(missingC, true);
            int processed = query.SetComponents<Qa, Qb, Qc>(new[]
            {
                (new Qa { X = 11 }, new Qb { X = 110 }, new Qc { X = 1100 })
            });
            Assert.Equal(1, processed);
            Assert.Equal((11, 110, 1100), (em.GetComponent<Qa>(first).X, em.GetComponent<Qb>(first).X, em.GetComponent<Qc>(first).X));
            Assert.Equal((2, 20, 200), (em.GetComponent<Qa>(second).X, em.GetComponent<Qb>(second).X, em.GetComponent<Qc>(second).X));
            Assert.Equal((3, 30), (em.GetComponent<Qa>(missingC).X, em.GetComponent<Qb>(missingC).X));
        }

        [Fact]
        public void GeneratedQueryTupleReadWriteRejectDuplicateAndSharedTypesBeforeWriting()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HeterogeneousQueryValidation");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(Qa), typeof(Qb));
            em.Set(entity, new Qa { X = 1 });
            em.Set(entity, new Qb { X = 2 });
            var query = world.CreateEntityQuery(new QueryBuilder().WithAll<Qa, Qb>());

            Assert.Throws<ArgumentException>(() => query.ToComponentTupleArray<Qa, Qa>(Allocator.Temp));
            Assert.Throws<NotSupportedException>(() => query.ToComponentTupleArray<Qa, Qshared>(Allocator.Temp));
            Assert.Throws<ArgumentException>(() => query.SetComponents<Qa, Qa>(new[]
            {
                (new Qa { X = 90 }, new Qa { X = 91 })
            }));
            Assert.Throws<NotSupportedException>(() => query.SetComponents<Qa, Qshared>(new[]
            {
                (new Qa { X = 90 }, new Qshared { X = 91 })
            }));
            Assert.Equal((1, 2), (em.GetComponent<Qa>(entity).X, em.GetComponent<Qb>(entity).X));

            Assert.Throws<ArgumentException>(() => query.SetComponents<Qa, Qb>(new[]
            {
                (new Qa { X = 5 }, new Qb { X = 6 }),
                (new Qa { X = 7 }, new Qb { X = 8 })
            }));
            Assert.Equal((1, 2), (em.GetComponent<Qa>(entity).X, em.GetComponent<Qb>(entity).X));
            using var rows = query.ToComponentTupleArray<Qa, Qb>(Allocator.Temp);
            Assert.Equal(1, rows.Length);
            var row = rows[0];
            Assert.Equal((1, 2), (row.Item1.X, row.Item2.X));
        }
    }
}
