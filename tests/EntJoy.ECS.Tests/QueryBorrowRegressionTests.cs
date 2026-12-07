using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class QueryBorrowRegressionTests
    {
        [Fact]
        public void QueryUsesByRefLikeChunkEnumerator()
        {
            Assert.True(typeof(ChunkEnumerator<Position, Velocity>).IsByRefLike);
        }

        [Fact]
        public void FilteredChunkViewExpiresWhenRelationshipChanges()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkRelationshipBorrow");
            var em = world.EntityManager;
            var target = em.NewEntity(typeof(Position));
            var other = em.NewEntity(typeof(Position));
            var source = em.NewEntity(typeof(Position), typeof(Velocity));
            em.AddRelationship<ChildOf>(source, target);

            var iterator = world.Query<Position, Velocity>()
                .WithRelationship<ChildOf>(target)
                .GetEnumerator();
            Assert.True(iterator.MoveNext());
            var chunk = iterator.Current;
            iterator.Dispose();

            em.AddRelationship<ChildOf>(source, other);

            bool stale = false;
            try { _ = chunk.Count; }
            catch (System.InvalidOperationException) { stale = true; }
            Assert.True(stale);
        }

        [Fact]
        public void OrdinaryChunkViewExpiresWhenWorldChangesStructurally()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkStructuralBorrow");
            var em = world.EntityManager;
            em.CreateEntities(2, typeof(Position), typeof(Velocity));

            var iterator = world.Query<Position, Velocity>().GetEnumerator();
            Assert.True(iterator.MoveNext());
            var chunk = iterator.Current;
            iterator.Dispose();
            em.NewEntity(typeof(Position));

            bool stale = false;
            try { _ = chunk.Count; }
            catch (System.InvalidOperationException) { stale = true; }
            Assert.True(stale);
        }

        [Fact]
        public void ChunkCurrentIsValidOnlyAfterSuccessfulMoveNext()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ChunkCurrentState");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity), typeof(Health));

            var single = world.Query<Position>().GetEnumerator();
            Assert.True(SingleCurrentThrows(ref single));
            Assert.True(single.MoveNext());
            Assert.Equal(1, single.Current.Count);
            Assert.False(single.MoveNext());
            Assert.True(SingleCurrentThrows(ref single));
            single.Dispose();

            var pair = world.Query<Position, Velocity>().GetEnumerator();
            Assert.True(PairCurrentThrows(ref pair));
            Assert.True(pair.MoveNext());
            Assert.Equal(1, pair.Current.Count);
            Assert.False(pair.MoveNext());
            Assert.True(PairCurrentThrows(ref pair));
            pair.Dispose();

            var tuple = world.Query<Position, Velocity, Health>().GetEnumerator();
            Assert.True(TupleCurrentThrows(ref tuple));
            Assert.True(tuple.MoveNext());
            Assert.Equal(1, tuple.Current.Count);
            Assert.False(tuple.MoveNext());
            Assert.True(TupleCurrentThrows(ref tuple));
            tuple.Dispose();
        }

        private static bool SingleCurrentThrows(ref ChunkEnumerator<Position> iterator)
        {
            try { _ = iterator.Current.Count; }
            catch (System.InvalidOperationException) { return true; }
            return false;
        }

        private static bool PairCurrentThrows(ref ChunkEnumerator<Position, Velocity> iterator)
        {
            try { _ = iterator.Current.Count; }
            catch (System.InvalidOperationException) { return true; }
            return false;
        }

        private static bool TupleCurrentThrows(ref ChunkEnumerator<Position, Velocity, Health> iterator)
        {
            try { _ = iterator.Current.Count; }
            catch (System.InvalidOperationException) { return true; }
            return false;
        }

    }
}
