using System;
using EntJoy.ECS;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct AttrPos : IComponentData { public int X; }
    public struct AttrVel : IComponentData { public int X; }
    public struct AttrMarker : IComponentData { public int X; }
    public struct AttrGate : IEnableableComponent { public int Value; }

    public class JobEntityQueryAttributeTests
    {
        [QueryAll(typeof(AttrMarker))]
        [QueryNone(typeof(AttrVel))]
        public struct AllNoneJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryAny(typeof(AttrVel), typeof(AttrMarker))]
        public struct AnyJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryChanged(typeof(AttrVel))]
        public struct ChangedVelocityJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryChanged]
        public struct ChangedAnyJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryDisabled(typeof(AttrGate))]
        public struct DisabledGateJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryEnabled(typeof(AttrGate))]
        public struct EnabledGateJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [QueryAdded(typeof(AttrVel))]
        public struct AddedVelocityJob : IJobEntity
        {
            public void Execute(ref AttrMarker marker) => marker.X += 1;
        }

        [QueryRemoved(typeof(AttrVel))]
        public struct RemovedVelocityJob : IJobEntity
        {
            public void Execute(ref AttrPos pos) => pos.X += 1;
        }

        [Fact]
        public void AllNoneAndAutoParametersFilterAndWorkWithRunAndWorkerCap()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AttrAllNone");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var match = em.NewEntity(typeof(AttrPos), typeof(AttrMarker));
            var excluded = em.NewEntity(typeof(AttrPos), typeof(AttrMarker), typeof(AttrVel));
            var missing = em.NewEntity(typeof(AttrPos));
            em.Set(match, new AttrPos { X = 5 });
            em.Set(excluded, new AttrPos { X = 20 });
            new AllNoneJob().Schedule(world).Complete();
            Assert.Equal(6, em.GetComponent<AttrPos>(match).X);
            Assert.Equal(20, em.GetComponent<AttrPos>(excluded).X);
            Assert.Equal(0, em.GetComponent<AttrPos>(missing).X);
            new AllNoneJob().ScheduleWithWorkerCap(1, world).Complete();
            Assert.Equal(7, em.GetComponent<AttrPos>(match).X);
            Assert.Equal(20, em.GetComponent<AttrPos>(excluded).X);
        }

        [Fact]
        public void AnyAttributeMatchesUnionAndRunUsesAutoRequiredParameters()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AttrAny");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var vel = em.NewEntity(typeof(AttrPos), typeof(AttrVel));
            var marker = em.NewEntity(typeof(AttrPos), typeof(AttrMarker));
            var neither = em.NewEntity(typeof(AttrPos));
            new AnyJob().Run(world);
            Assert.Equal(1, em.GetComponent<AttrPos>(vel).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(marker).X);
            Assert.Equal(0, em.GetComponent<AttrPos>(neither).X);
        }

        [Fact]
        public void ChangedAttributesMatchTypedColumnAndAnyChunkChange()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AttrChanged");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(AttrPos), typeof(AttrVel));
            var second = em.NewEntity(typeof(AttrPos), typeof(AttrVel), typeof(AttrMarker));
            em.Set(first, new AttrPos { X = 10 });
            em.Set(second, new AttrPos { X = 10 });
            em.Set(first, new AttrVel { X = 1 });
            em.Set(second, new AttrVel { X = 2 });
            em.ClearAllChangedBitMasks();
            em.Set(first, new AttrVel { X = 3 });
            new ChangedVelocityJob().Schedule(world).Complete();
            Assert.Equal(11, em.GetComponent<AttrPos>(first).X);
            Assert.Equal(10, em.GetComponent<AttrPos>(second).X);
            em.ClearAllChangedBitMasks();
            Assert.Null(Record.Exception(() => new ChangedAnyJob().Run(world)));
            Assert.Equal(11, em.GetComponent<AttrPos>(first).X);
            em.Set(second, new AttrVel { X = 4 });
            new ChangedAnyJob().Schedule(world).Complete();
            Assert.Equal(11, em.GetComponent<AttrPos>(second).X);
            Assert.Equal(11, em.GetComponent<AttrPos>(first).X);
        }

        [Fact]
        public void EnabledAndDisabledAttributesUseEnableMask()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AttrGate");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var a = em.NewEntity(typeof(AttrPos), typeof(AttrGate));
            var b = em.NewEntity(typeof(AttrPos), typeof(AttrGate));
            var c = em.NewEntity(typeof(AttrPos), typeof(AttrGate));
            em.SetComponentEnabled<AttrGate>(a, false);
            em.SetComponentEnabled<AttrGate>(c, false);
            new DisabledGateJob().Schedule(world).Complete();
            Assert.Equal(1, em.GetComponent<AttrPos>(a).X);
            Assert.Equal(0, em.GetComponent<AttrPos>(b).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(c).X);
            new EnabledGateJob().Run(world);
            Assert.Equal(1, em.GetComponent<AttrPos>(a).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(b).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(c).X);
        }

        [Fact]
        public void AddedAndRemovedAttributesTrackEventsAndRejectDestroyedEntities()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("AttrAddedRemoved");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(AttrPos), typeof(AttrMarker), typeof(AttrVel));
            var second = em.NewEntity(typeof(AttrPos), typeof(AttrMarker), typeof(AttrVel));
            em.ClearAllChangedBitMasks();
            new AddedVelocityJob().Run(world);
            new RemovedVelocityJob().Run(world);
            Assert.Equal(0, em.GetComponent<AttrMarker>(first).X);
            Assert.Equal(0, em.GetComponent<AttrPos>(first).X);

            em.RemoveComponent<AttrVel>(first);
            new AddedVelocityJob().Schedule(world).Complete();
            new RemovedVelocityJob().Schedule(world).Complete();
            Assert.Equal(0, em.GetComponent<AttrMarker>(first).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(first).X);
            em.AddComponent(first, new AttrVel { X = 9 });
            new AddedVelocityJob().Run(world);
            new RemovedVelocityJob().Run(world);
            Assert.Equal(1, em.GetComponent<AttrMarker>(first).X);
            Assert.Equal(1, em.GetComponent<AttrPos>(first).X);
            em.ClearAllChangedBitMasks();
            new AddedVelocityJob().Run(world);
            Assert.Equal(1, em.GetComponent<AttrMarker>(first).X);
        }
    }
}
