using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class AuditFixEcsLifecycleAndJobsTests
    {
        public struct AuditPos : IComponentData { public int X; }
        public struct AuditEnableFlag : IComponentData, IEnableableComponent { public int V; }

        public struct AuditDisposable : IComponentData, IDisposable
        {
            public int Value;
            public static int Disposed;
            public void Dispose() => Disposed++;
        }

#pragma warning disable EJ2036 // Intentionally used to exercise the runtime registration guard.
        public struct AuditLeakyHolder : IComponentData
        {
            public NativeList<int> Values;
        }

        public struct AuditLeakyInner
        {
            public NativeList<int> Values;
        }

        public struct AuditLeakyNestedHolder : IComponentData
        {
            public AuditLeakyInner Inner;
        }
#pragma warning restore EJ2036

        public struct AuditManualSnapshot : IComponentData, IComponentSnapshot<AuditManualSnapshot>
        {
            public int Value;
            public static int Observed;
            public void WriteSnapshot(BinaryWriter writer) => writer.Write(Value);
            public void ReadSnapshot(BinaryReader reader)
            {
                Observed = Value;
                Value = reader.ReadInt32();
            }
        }

        private struct AuditGateJob : IJobChunk
        {
            public ManualResetEventSlim Started;
            public ManualResetEventSlim Release;
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
            {
                Started.Set();
                if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Audit gate job timed out.");
            }
        }

        [Fact]
        public void PureValueComponentWithResourceFieldIsRejectedAtRegistration()
        {
            using var world = new World("audit-resource-field");
            var em = world.EntityManager;
            var direct = Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(AuditLeakyHolder)));
            Assert.Contains("resource field", direct.Message);
            var nested = Assert.Throws<InvalidOperationException>(() => em.NewEntity(typeof(AuditLeakyNestedHolder)));
            Assert.Contains("resource field", nested.Message);
        }

        [Fact]
        public void ArchetypeSetDisposesOldDisposableComponentValue()
        {
            ComponentTypeManager.RegisterDisposable<AuditDisposable>();
            using var world = new World("audit-archetype-set-lifecycle");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(AuditDisposable));
            em.Set(entity, new AuditDisposable { Value = 1 });
            AuditDisposable.Disposed = 0;
            ref var info = ref em.GetEntityInfoRef(entity.Id);

            info.Archetype.Set(info.ChunkIndex, info.SlotInChunk, new AuditDisposable { Value = 2 });

            Assert.Equal(1, AuditDisposable.Disposed);
            Assert.Equal(2, em.GetComponent<AuditDisposable>(entity).Value);
        }

        [Fact]
        public void ReadComponentSnapshotPassesExistingTargetToManualHook()
        {
            var type = ComponentTypeManager.GetComponentType(typeof(AuditManualSnapshot));
            ComponentTypeManager.RegisterSnapshot<AuditManualSnapshot>();
            var target = new AuditManualSnapshot { Value = 42 };
            AuditManualSnapshot.Observed = 0;
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                writer.Write(7);
            byte[] bytes = stream.ToArray();

            unsafe
            {
                AuditManualSnapshot* ptr = &target;
                using var reader = new BinaryReader(new MemoryStream(bytes));
                ComponentTypeManager.ReadComponentSnapshot(type, reader, ptr);
            }

            Assert.Equal(42, AuditManualSnapshot.Observed);
            Assert.Equal(7, target.Value);
        }

        [Fact]
        public void ComponentLookupSetEnabledWaitsForActiveJobs()
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("audit-lookup-enabled-wait");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(AuditPos), typeof(AuditEnableFlag));
            using var started = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var handle = new AuditGateJob { Started = started, Release = release }
                .Schedule(new QueryBuilder().WithAll<AuditPos>(), world);
            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)), "gate job did not start");
                var lookup = em.GetComponentLookup<AuditEnableFlag>();
                Task setTask = Task.Run(() => lookup.SetEnabled(entity, false));
                Assert.False(setTask.Wait(TimeSpan.FromMilliseconds(200)), "SetEnabled must wait for the active job");
                release.Set();
                Assert.True(setTask.Wait(TimeSpan.FromSeconds(5)), "SetEnabled did not finish after job release");
                Assert.False(em.IsComponentEnabled<AuditEnableFlag>(entity));
            }
            finally
            {
                release.Set();
                handle.Complete();
            }
        }

        [Fact]
        public void ComponentLookupSetEnabledSerializesWithStructuralOperationGate()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("audit-lookup-enabled-gate");
            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(AuditPos), typeof(AuditEnableFlag));
            var gateField = typeof(EntityManager).GetField("_structuralOperationLock",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(gateField);
            object gate = gateField!.GetValue(em)!;

            using var acquired = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var holder = new Thread(() =>
            {
                lock (gate)
                {
                    acquired.Set();
                    release.Wait();
                }
            });
            holder.Start();
            try
            {
                Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)));
                var lookup = em.GetComponentLookup<AuditEnableFlag>();
                Task setTask = Task.Run(() => lookup.SetEnabled(entity, false));
                Assert.False(setTask.Wait(TimeSpan.FromMilliseconds(200)),
                    "SetEnabled must serialize with structural operations.");
                release.Set();
                Assert.True(setTask.Wait(TimeSpan.FromSeconds(5)),
                    "SetEnabled did not finish after the structural gate was released.");
                Assert.False(em.IsComponentEnabled<AuditEnableFlag>(entity));
            }
            finally
            {
                release.Set();
                holder.Join();
            }
        }
    }
}
