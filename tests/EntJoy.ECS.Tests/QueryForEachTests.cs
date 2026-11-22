using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests;

public sealed class QueryForEachTests
{
    private struct Position { public int Value; }
    private struct Velocity { public int Value; }
    private struct Extra { public int Value; }
    private struct Enabled : IEnableableComponent { public int Value; }
    private struct EnabledGate : IEnableableComponent { public int Value; }
    private struct SharedLabel : ISharedComponentData { public int Value; }
    private struct Parent : IRelationComponent { public RelationSlot Target; }

    private struct AddVelocity : IEntityQueryForEach<Position, Velocity>
    {
        public int Count;

        public void Execute(ref Position position, ref Velocity velocity)
        {
            position.Value += velocity.Value;
            Count++;
        }
    }

    private struct CountThree : IEntityQueryForEach<Position, Velocity, Extra>
    {
        public int Count;

        public void Execute(ref Position position, ref Velocity velocity, ref Extra extra)
        {
            position.Value += velocity.Value + extra.Value;
            Count++;
        }
    }

    private struct AddSingle : IEntityQueryForEach<Position>
    {
        public void Execute(ref Position position) => position.Value++;
    }

    private struct CreateEntityOnFirstCall : IEntityQueryForEach<Position, Velocity>
    {
        public EntityManager Manager;
        public int Calls;

        public void Execute(ref Position position, ref Velocity velocity)
        {
            Calls++;
            if (Calls == 1) Manager.NewEntity(typeof(Position));
        }
    }

    private struct ThrowOnCall : IEntityQueryForEach<Position, Velocity>
    {
        public void Execute(ref Position position, ref Velocity velocity)
            => throw new TestCallbackException();
    }

    private sealed class TestCallbackException : System.Exception { }

    private struct ChangeRelationshipOnFirstCall : IEntityQueryForEach<Position, Velocity>
    {
        public EntityManager Manager;
        public Entity Child;
        public Entity NewTarget;
        public int Calls;

        public void Execute(ref Position position, ref Velocity velocity)
        {
            Calls++;
            if (Calls == 1) Manager.AddRelationship<Parent>(Child, NewTarget);
        }
    }

    private struct ChangeEnabledOnFirstCall : IEntityQueryForEach<Position, Velocity>
    {
        public ComponentLookup<Enabled> Lookup;
        public Entity Disable;
        public Entity Enable;
        public int Calls;

        public void Execute(ref Position position, ref Velocity velocity)
        {
            if (++Calls != 1) return;
            Lookup.SetEnabled(Disable, false);
            Lookup.SetEnabled(Enable, true);
        }
    }

    [Fact]
    public void PairAndGeneratedTupleCallbacksUpdateMatchingColumns()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachValues");
        var em = world.EntityManager;
        em.CreateEntities(32, typeof(Position), typeof(Velocity));
        em.CreateEntities(11, typeof(Position), typeof(Velocity), typeof(Extra));

        int queryCount = 0;
        foreach (var chunk in world.Query<Position, Velocity>()) queryCount += chunk.Count;
        Assert.Equal(43, queryCount);

        var pair = default(AddVelocity);
        world.Query<Position, Velocity>().ForEach(ref pair);

        var triple = default(CountThree);
        world.Query<Position, Velocity, Extra>().ForEach(ref triple);

        Assert.Equal(43, pair.Count);
        Assert.Equal(11, triple.Count);
        Assert.Equal(43, em.LiveEntityCount);

        var single = default(AddSingle);
        world.Query<Position>().ForEach(ref single);
        int positions = 0;
        foreach (var chunk in world.Query<Position>()) positions += chunk.Count;
        Assert.Equal(43, positions);
    }

    [Fact]
    public void CallbackUsesRelationshipFilterAndReleasesLeaseAfterException()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachRelationshipFilter");
        var em = world.EntityManager;
        var selected = em.NewEntity(typeof(Extra));
        var other = em.NewEntity(typeof(Extra));
        var first = em.NewEntity(typeof(Position), typeof(Velocity));
        var second = em.NewEntity(typeof(Position), typeof(Velocity));
        em.AddRelationship<Parent>(first, selected);
        em.AddRelationship<Parent>(second, other);

        var body = default(AddVelocity);
        world.Query<Position, Velocity>().WithRelationship<Parent>(selected).ForEach(ref body);
        Assert.Equal(1, body.Count);

        var throwing = default(ThrowOnCall);
        Assert.Throws<TestCallbackException>(() => world.Query<Position, Velocity>().ForEach(ref throwing));
        em.NewEntity(typeof(Position));
    }

    [Fact]
    public void CallbackRejectsStructuralMutationAndRelationshipColumns()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachSafety");
        var em = world.EntityManager;
        em.CreateEntities(3, typeof(Position), typeof(Velocity));
        em.NewEntity(typeof(Parent));
        var body = new CreateEntityOnFirstCall { Manager = em };

        Assert.Throws<System.InvalidOperationException>(() => world.Query<Position, Velocity>().ForEach(ref body));
        Assert.Equal(1, body.Calls);

        var relationBody = default(RelationColumnBody);
        Assert.Throws<System.InvalidOperationException>(() => world.Query<Parent>().ForEach(ref relationBody));
    }

    [Fact]
    public void RelationshipMutationInvalidatesFilteredCallbackBeforeNextEntity()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachRelationBorrow");
        var em = world.EntityManager;
        var selected = em.NewEntity(typeof(Extra));
        var replacement = em.NewEntity(typeof(Extra));
        var children = em.CreateEntities(3, typeof(Position), typeof(Velocity));
        foreach (var child in children) em.AddRelationship<Parent>(child, selected);
        var body = new ChangeRelationshipOnFirstCall
        {
            Manager = em,
            Child = children[1],
            NewTarget = replacement
        };

        Assert.Throws<System.InvalidOperationException>(() =>
            world.Query<Position, Velocity>().WithRelationship<Parent>(selected).ForEach(ref body));
        Assert.Equal(1, body.Calls);
    }

    [Fact]
    public void CallbackVisitsOnlyEnabledEntities()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachEnabledFilter");
        var em = world.EntityManager;
        var entities = em.CreateEntities(24, typeof(Position), typeof(Velocity), typeof(Enabled));
        for (int i = 0; i < entities.Length; i++)
            em.SetComponentEnabled<Enabled>(entities[i], (i & 1) == 0);

        var body = default(AddVelocity);
        world.Query<Position, Velocity>().WithEnabled<Enabled>().ForEach(ref body);

        Assert.Equal(12, body.Count);
    }

    [Fact]
    public void EnabledChangesInCallbackAffectRemainingEntities()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachEnabledMutation");
        var em = world.EntityManager;
        var entities = em.CreateEntities(4, typeof(Position), typeof(Velocity), typeof(Enabled));
        em.SetComponentEnabled<Enabled>(entities[2], false);
        em.SetComponentEnabled<Enabled>(entities[3], false);
        var body = new ChangeEnabledOnFirstCall
        {
            Lookup = em.GetComponentLookup<Enabled>(),
            Disable = entities[1],
            Enable = entities[3]
        };

        world.Query<Position, Velocity>().WithEnabled<Enabled>().ForEach(ref body);

        Assert.Equal(3, body.Calls);
    }

    [Fact]
    public void EnabledCallbackHandlesSparseFiltersAcrossChunks()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachSparseEnabled");
        var em = world.EntityManager;
        var entities = em.CreateEntities(4096, typeof(Position), typeof(Velocity), typeof(Enabled), typeof(EnabledGate));
        int enabledCount = 0;
        int bothCount = 0;
        for (int i = 0; i < entities.Length; i++)
        {
            bool enabled = i % 67 == 0;
            bool gate = i % 3 == 0;
            em.SetComponentEnabled<Enabled>(entities[i], enabled);
            em.SetComponentEnabled<EnabledGate>(entities[i], gate);
            if (enabled) enabledCount++;
            if (enabled && gate) bothCount++;
        }

        var single = default(AddVelocity);
        world.Query<Position, Velocity>().WithEnabled<Enabled>().ForEach(ref single);
        var both = default(AddVelocity);
        world.Query<Position, Velocity>().WithEnabled<Enabled>().WithEnabled<EnabledGate>().ForEach(ref both);

        Assert.Equal(enabledCount, single.Count);
        Assert.Equal(bothCount, both.Count);
    }

    [Fact]
    public void TraversalCursorRejectsNegativeSlotBeforeReadingEnableBitmap()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachNegativeSlot");
        var em = world.EntityManager;
        em.NewEntity(typeof(Position), typeof(Enabled));
        var builder = new QueryBuilder().WithAll<Position>().WithEnabled<Enabled>();
        var columns = new[] { ComponentTypeManager.GetComponentType(typeof(Position)) };
        var cursor = new QueryTraversalCursor(em, builder, columns);
        Assert.True(cursor.MoveNextChunk(out _));

        Assert.Throws<System.ArgumentOutOfRangeException>(() => QueryTraversalCursor.Next(ref cursor, -1));
    }

    private struct RelationColumnBody : IEntityQueryForEach<Parent>
    {
        public void Execute(ref Parent parent) => parent.Target = default;
    }

    [Fact]
    public void CallbackRejectsColumnsWithoutPerEntityStorage()
    {
        TestBackend.EnsureInitialized();
        using var world = new World("QueryForEachSharedColumn");
        world.EntityManager.NewEntity(typeof(SharedLabel));
        var body = default(SharedColumnBody);

        Assert.Throws<System.NotSupportedException>(() => world.Query<SharedLabel>().ForEach(ref body));
    }

    private struct SharedColumnBody : IEntityQueryForEach<SharedLabel>
    {
        public void Execute(ref SharedLabel label) => label.Value++;
    }
}
