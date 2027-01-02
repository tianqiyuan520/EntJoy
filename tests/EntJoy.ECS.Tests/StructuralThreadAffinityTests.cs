#if DEBUG
using System;
using System.Threading;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class StructuralThreadAffinityTests
    {
        [Fact]
        public void OptInOwnerThreadGuard_RejectsStructuralChangeFromAnotherThread()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("owner-thread-guard");
            var manager = world.EntityManager;
            var entity = manager.NewEntity(typeof(Position));
            bool previous = EntityManager.RequireMainThreadStructuralAccess;
            Exception failure = null;
            try
            {
                EntityManager.RequireMainThreadStructuralAccess = true;
                var thread = new Thread(() =>
                {
                    try { manager.NewEntity(typeof(Position)); }
                    catch (Exception error) { failure = error; }
                });
                thread.Start();
                thread.Join();

                Assert.IsType<InvalidOperationException>(failure);
                manager.DestroyEntity(entity);
            }
            finally
            {
                EntityManager.RequireMainThreadStructuralAccess = previous;
            }
        }

        [Fact]
        public void OptInOwnerThreadGuard_RejectsEnableableWriteFromAnotherThread()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("owner-thread-enableable");
            var manager = world.EntityManager;
            var entity = manager.NewEntity(typeof(SnapshotToggle));
            var lookup = manager.GetComponentLookup<SnapshotToggle>();
            bool previous = EntityManager.RequireMainThreadStructuralAccess;
            Exception failure = null;
            try
            {
                EntityManager.RequireMainThreadStructuralAccess = true;
                var thread = new Thread(() =>
                {
                    try { lookup.SetEnabled(entity, false); }
                    catch (Exception error) { failure = error; }
                });
                thread.Start();
                thread.Join();

                Assert.IsType<InvalidOperationException>(failure);
                Assert.True(manager.IsComponentEnabled<SnapshotToggle>(entity));
            }
            finally
            {
                EntityManager.RequireMainThreadStructuralAccess = previous;
            }
        }
    }
}
#endif
