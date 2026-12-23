using EntJoy.Collections;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class HighArityTupleGeneratorRuntimeTests
    {
        private struct H0 : IComponentData { public int X; }
        private struct H1 : IComponentData { public int X; }
        private struct H2 : IComponentData { public int X; }
        private struct H3 : IComponentData { public int X; }
        private struct H4 : IComponentData { public int X; }
        private struct H5 : IComponentData { public int X; }
        private struct H6 : IComponentData { public int X; }
        private struct H7 : IComponentData { public int X; }
        private struct H8 : IComponentData { public int X; }
        private struct H9 : IComponentData { public int X; }
        private struct H10 : IComponentData { public int X; }
        private struct H11 : IComponentData { public int X; }
        private struct H12 : IComponentData { public int X; }
        private struct H13 : IComponentData { public int X; }
        private struct H14 : IComponentData { public int X; }
        private struct H15 : IComponentData { public int X; }
        private struct H16 : IComponentData { public int X; }

        private static Entity NewSeventeen(EntityManager em)
            => em.NewEntity(typeof(H0), typeof(H1), typeof(H2), typeof(H3), typeof(H4), typeof(H5),
                typeof(H6), typeof(H7), typeof(H8), typeof(H9), typeof(H10), typeof(H11), typeof(H12),
                typeof(H13), typeof(H14), typeof(H15), typeof(H16));

        [Fact]
        public void ExternalGeneratedOverloadsSupportSeventeenComponentGetSetAndTryGet()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HighArityEntityManager");
            var em = world.EntityManager;
            Entity entity = NewSeventeen(em);
            em.Set<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity, (
                new H0 { X = 0 }, new H1 { X = 1 }, new H2 { X = 2 }, new H3 { X = 3 }, new H4 { X = 4 },
                new H5 { X = 5 }, new H6 { X = 6 }, new H7 { X = 7 }, new H8 { X = 8 }, new H9 { X = 9 },
                new H10 { X = 10 }, new H11 { X = 11 }, new H12 { X = 12 }, new H13 { X = 13 },
                new H14 { X = 14 }, new H15 { X = 15 }, new H16 { X = 16 }));
            var (v0, v1, v2, v3, v4, v5, v6, v7, v8, v9, v10, v11, v12, v13, v14, v15, v16) =
                em.Get<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity);
            Assert.Equal(136, v0.X + v1.X + v2.X + v3.X + v4.X + v5.X + v6.X + v7.X + v8.X
                + v9.X + v10.X + v11.X + v12.X + v13.X + v14.X + v15.X + v16.X);

            em.Set<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity,
                new H0 { X = 100 }, new H1 { X = 101 }, new H2 { X = 102 }, new H3 { X = 103 }, new H4 { X = 104 },
                new H5 { X = 105 }, new H6 { X = 106 }, new H7 { X = 107 }, new H8 { X = 108 }, new H9 { X = 109 },
                new H10 { X = 110 }, new H11 { X = 111 }, new H12 { X = 112 }, new H13 { X = 113 },
                new H14 { X = 114 }, new H15 { X = 115 }, new H16 { X = 116 });
            Assert.True(em.TryGet<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity, out var tuple));
            var (g0, g1, g2, g3, g4, g5, g6, g7, g8, g9, g10, g11, g12, g13, g14, g15, g16) = tuple;
            Assert.Equal(1836, g0.X + g1.X + g2.X + g3.X + g4.X + g5.X + g6.X + g7.X + g8.X
                + g9.X + g10.X + g11.X + g12.X + g13.X + g14.X + g15.X + g16.X);
            Assert.True(em.TryGet<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity,
                out var o0, out var o1, out var o2, out var o3, out var o4, out var o5, out var o6, out var o7, out var o8,
                out var o9, out var o10, out var o11, out var o12, out var o13, out var o14, out var o15, out var o16));
            Assert.Equal((100, 116), (o0.X, o16.X));

            Entity partial = em.NewEntity(typeof(H0), typeof(H1));
            Assert.False(em.TryGet<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(partial, out var missing));
            Assert.Equal((0, 0), (missing.Item1.X, missing.Rest.Rest.Item3.X));
        }

        [Fact]
        public void ExternalGeneratedOverloadsSupportSeventeenComponentQueryReadAndWrite()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("HighArityQueryBatch");
            var em = world.EntityManager;
            Entity entity = NewSeventeen(em);
            em.Set<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity, (
                new H0 { X = 1 }, new H1 { X = 2 }, new H2 { X = 3 }, new H3 { X = 4 }, new H4 { X = 5 },
                new H5 { X = 6 }, new H6 { X = 7 }, new H7 { X = 8 }, new H8 { X = 9 }, new H9 { X = 10 },
                new H10 { X = 11 }, new H11 { X = 12 }, new H12 { X = 13 }, new H13 { X = 14 },
                new H14 { X = 15 }, new H15 { X = 16 }, new H16 { X = 17 }));
            var query = world.CreateEntityQuery(new QueryBuilder().WithAll<H0, H16>());
            using (var rows = query.ToComponentTupleArray<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(Allocator.Temp))
            {
                Assert.Equal(1, rows.Length);
                var row = rows[0];
                Assert.Equal((1, 17), (row.Item1.X, row.Rest.Rest.Item3.X));
                var updated = row;
                updated.Item1 = new H0 { X = 51 };
                updated.Rest.Rest.Item3 = new H16 { X = 67 };
                int count = query.SetComponents<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(
                    new[] { updated });
                Assert.Equal(1, count);
            }
            var result = em.Get<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15, H16>(entity);
            Assert.Equal((51, 2, 67), (result.Item1.X, result.Item2.X, result.Rest.Rest.Item3.X));
        }

        [Fact]
        public void LibraryGeneratedSixteenComponentOverloadsCoverGetSetAndQueryBatch()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("SixteenComponentLibraryBoundary");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(H0), typeof(H1), typeof(H2), typeof(H3), typeof(H4), typeof(H5),
                typeof(H6), typeof(H7), typeof(H8), typeof(H9), typeof(H10), typeof(H11), typeof(H12),
                typeof(H13), typeof(H14), typeof(H15));
            em.Set<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15>(entity, (
                new H0 { X = 10 }, new H1 { X = 11 }, new H2 { X = 12 }, new H3 { X = 13 },
                new H4 { X = 14 }, new H5 { X = 15 }, new H6 { X = 16 }, new H7 { X = 17 },
                new H8 { X = 18 }, new H9 { X = 19 }, new H10 { X = 20 }, new H11 { X = 21 },
                new H12 { X = 22 }, new H13 { X = 23 }, new H14 { X = 24 }, new H15 { X = 25 }));
            var read = em.Get<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15>(entity);
            Assert.Equal((10, 25), (read.Item1.X, read.Rest.Rest.Item2.X));
            var query = world.CreateEntityQuery(new QueryBuilder().WithAll<H0, H15>());
            using var rows = query.ToComponentTupleArray<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15>(Allocator.Temp);
            Assert.Equal(1, rows.Length);
            var changed = rows[0];
            changed.Item1 = new H0 { X = 91 };
            changed.Rest.Rest.Item2 = new H15 { X = 99 };
            Assert.Equal(1, query.SetComponents<H0, H1, H2, H3, H4, H5, H6, H7, H8, H9, H10, H11, H12, H13, H14, H15>(new[] { changed }));
            Assert.Equal((91, 11, 24, 99), (em.GetComponent<H0>(entity).X, em.GetComponent<H1>(entity).X,
                em.GetComponent<H14>(entity).X, em.GetComponent<H15>(entity).X));
        }
    }
}
