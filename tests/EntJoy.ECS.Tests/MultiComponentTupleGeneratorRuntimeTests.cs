using System;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class MultiComponentTupleGeneratorRuntimeTests
    {
        private struct Tg0 : IComponentData { public int X; }
        private struct Tg1 : IComponentData { public int X; }
        private struct Tg2 : IComponentData { public int X; }
        private struct Tg3 : IComponentData { public int X; }
        private struct Tg4 : IComponentData { public int X; }
        private struct Tg5 : IComponentData { public int X; }
        private struct Tg6 : IComponentData { public int X; }
        private struct Tg7 : IComponentData { public int X; }

        private static Entity NewEight(EntityManager em)
            => em.NewEntity(typeof(Tg0), typeof(Tg1), typeof(Tg2), typeof(Tg3),
                typeof(Tg4), typeof(Tg5), typeof(Tg6), typeof(Tg7));

        [Fact]
        public void GeneratedGetSetAndTupleInputWorkForFiveThroughEightComponents()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("GeneratedTupleGetSet");
            var em = world.EntityManager;
            Entity entity = NewEight(em);
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4>(entity,
                new Tg0 { X = 0 }, new Tg1 { X = 1 }, new Tg2 { X = 2 }, new Tg3 { X = 3 }, new Tg4 { X = 4 });
            Assert.Equal(10, em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(entity).Item1.X
                + em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(entity).Item2.X
                + em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(entity).Item3.X
                + em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(entity).Item4.X
                + em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(entity).Item5.X);
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5>(entity,
                new Tg0 { X = 10 }, new Tg1 { X = 11 }, new Tg2 { X = 12 },
                new Tg3 { X = 13 }, new Tg4 { X = 14 }, new Tg5 { X = 15 });
            var six = em.Get<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5>(entity);
            Assert.Equal((10, 11, 12, 13, 14, 15), (six.Item1.X, six.Item2.X, six.Item3.X, six.Item4.X, six.Item5.X, six.Item6.X));
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6>(entity, (
                new Tg0 { X = 20 }, new Tg1 { X = 21 }, new Tg2 { X = 22 }, new Tg3 { X = 23 },
                new Tg4 { X = 24 }, new Tg5 { X = 25 }, new Tg6 { X = 26 }));
            var seven = em.Get<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6>(entity);
            Assert.Equal((20, 21, 22, 23, 24, 25, 26),
                (seven.Item1.X, seven.Item2.X, seven.Item3.X, seven.Item4.X, seven.Item5.X, seven.Item6.X, seven.Item7.X));
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity, (
                new Tg0 { X = 30 }, new Tg1 { X = 31 }, new Tg2 { X = 32 }, new Tg3 { X = 33 },
                new Tg4 { X = 34 }, new Tg5 { X = 35 }, new Tg6 { X = 36 }, new Tg7 { X = 37 }));
            var eight = em.Get<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity);
            Assert.Equal((30, 31, 32, 33, 34, 35, 36, 37),
                (eight.Item1.X, eight.Item2.X, eight.Item3.X, eight.Item4.X, eight.Item5.X, eight.Item6.X, eight.Item7.X, eight.Item8.X));
            eight.Item1.X = 999;
            Assert.Equal(30, em.GetComponent<Tg0>(entity).X);
            Assert.Equal(37, em.GetComponent<Tg7>(entity).X);
        }

        [Fact]
        public void GeneratedTryGetSupportsOutSlotsAndTupleOutWithoutPartialValues()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("GeneratedTupleTryGet");
            var em = world.EntityManager;
            Entity entity = NewEight(em);
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity, (
                new Tg0 { X = 1 }, new Tg1 { X = 2 }, new Tg2 { X = 3 }, new Tg3 { X = 4 },
                new Tg4 { X = 5 }, new Tg5 { X = 6 }, new Tg6 { X = 7 }, new Tg7 { X = 8 }));
            Assert.True(em.TryGet<Tg0, Tg1, Tg2, Tg3, Tg4>(entity, out var a0, out var a1, out var a2, out var a3, out var a4));
            Assert.Equal((1, 2, 3, 4, 5), (a0.X, a1.X, a2.X, a3.X, a4.X));
            Assert.True(em.TryGet<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity, out var tuple));
            Assert.Equal((1, 2, 3, 4, 5, 6, 7, 8),
                (tuple.Item1.X, tuple.Item2.X, tuple.Item3.X, tuple.Item4.X,
                    tuple.Item5.X, tuple.Item6.X, tuple.Item7.X, tuple.Item8.X));
            Assert.True(em.TryGet<Tg6, Tg7>(entity, out var pair));
            Assert.Equal((7, 8), (pair.Item1.X, pair.Item2.X));

            Entity partial = em.NewEntity(typeof(Tg0), typeof(Tg1), typeof(Tg2));
            Assert.False(em.TryGet<Tg0, Tg1, Tg2, Tg3, Tg4>(partial, out var b0, out var b1, out var b2, out var b3, out var b4));
            Assert.Equal((0, 0, 0, 0, 0), (b0.X, b1.X, b2.X, b3.X, b4.X));
            Assert.False(em.TryGet<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(partial, out var missing));
            Assert.Equal((0, 0, 0, 0, 0, 0, 0, 0),
                (missing.Item1.X, missing.Item2.X, missing.Item3.X, missing.Item4.X,
                    missing.Item5.X, missing.Item6.X, missing.Item7.X, missing.Item8.X));
            Assert.Throws<InvalidOperationException>(() => em.Get<Tg0, Tg1, Tg2, Tg3, Tg4>(partial));
            em.DestroyEntity(entity);
            Assert.False(em.TryGet<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity, out var dead));
            Assert.Equal((0, 0, 0, 0, 0, 0, 0, 0),
                (dead.Item1.X, dead.Item2.X, dead.Item3.X, dead.Item4.X,
                    dead.Item5.X, dead.Item6.X, dead.Item7.X, dead.Item8.X));
        }

        [Fact]
        public void GeneratedSetRejectsDuplicatesAndMissingColumnsBeforeWriting()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("GeneratedTupleValidation");
            var em = world.EntityManager;
            Entity entity = NewEight(em);
            em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(entity, (
                new Tg0 { X = 1 }, new Tg1 { X = 2 }, new Tg2 { X = 3 }, new Tg3 { X = 4 },
                new Tg4 { X = 5 }, new Tg5 { X = 6 }, new Tg6 { X = 7 }, new Tg7 { X = 8 }));
            Assert.Throws<ArgumentException>(() => em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg0>(entity, (
                new Tg0 { X = 80 }, new Tg1 { X = 81 }, new Tg2 { X = 82 }, new Tg3 { X = 83 },
                new Tg4 { X = 84 }, new Tg5 { X = 85 }, new Tg6 { X = 86 }, new Tg0 { X = 87 })));
            Assert.Equal((1, 2, 3, 4), (em.GetComponent<Tg0>(entity).X, em.GetComponent<Tg1>(entity).X,
                em.GetComponent<Tg2>(entity).X, em.GetComponent<Tg3>(entity).X));
            Entity partial = em.NewEntity(typeof(Tg0), typeof(Tg1), typeof(Tg2), typeof(Tg3),
                typeof(Tg4), typeof(Tg5), typeof(Tg6));
            em.Set(partial, new Tg0 { X = 40 });
            Assert.Throws<InvalidOperationException>(() => em.Set<Tg0, Tg1, Tg2, Tg3, Tg4, Tg5, Tg6, Tg7>(partial, (
                new Tg0 { X = 70 }, new Tg1 { X = 71 }, new Tg2 { X = 72 }, new Tg3 { X = 73 },
                new Tg4 { X = 74 }, new Tg5 { X = 75 }, new Tg6 { X = 76 }, new Tg7 { X = 77 })));
            Assert.Equal(40, em.GetComponent<Tg0>(partial).X);
            Assert.Equal(0, em.GetComponent<Tg1>(partial).X);
        }
    }
}
