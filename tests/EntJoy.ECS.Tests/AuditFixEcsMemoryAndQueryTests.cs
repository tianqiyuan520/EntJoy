using System;
using System.Threading.Tasks;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class AuditFixEcsMemoryAndQueryTests
    {
        public struct AuditPos : IComponentData { public int X; }
        public struct AuditGate : IComponentData, IEnableableComponent { public int V; }
        public struct AuditRel : IRelationComponent { public RelationSlot Target; }
        public struct AuditShared : ISharedComponentData { public int Id; }
        public struct AuditReqBase : IComponentData { public int V; }

        [RequireComponent(typeof(AuditReqBase))]
        public struct AuditReqRel : IRelationComponent { public RelationSlot Target; }

        private sealed class ChunkHolder
        {
            public ArchetypeChunk Chunk;
        }

        private struct CaptureChunkJob : IJobChunk
        {
            public ChunkHolder Holder;
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) => Holder.Chunk = chunk;
        }

        [Fact]
        public unsafe void RetainedArchetypeChunkRejectsAccessAfterChunkRelease()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("audit-archetype-chunk-lease");
            var em = world.EntityManager;
            var entities = em.CreateEntities(4, typeof(AuditPos));
            var holder = new ChunkHolder();
            new CaptureChunkJob { Holder = holder }.Run(new QueryBuilder().WithAll<AuditPos>(), world);
            var arch = em.GetEntityInfoRef(entities[0].Id).Archetype;

            em.DestroyAllInArchetype(arch);

            Assert.Throws<ObjectDisposedException>(() => { var span = holder.Chunk.GetComponentDataSpan<AuditPos>(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = holder.Chunk.GetComponentDataPtr<AuditPos>(); });
            Assert.Throws<ObjectDisposedException>(() => { var span = holder.Chunk.GetEntitySpan(); });
        }

        [Fact]
        public void ScheduledChunkViewExpiresWhenSameChunkEntitySetChanges()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("audit-archetype-chunk-structural-version");
            var em = world.EntityManager;
            var entities = em.CreateEntities(4, typeof(AuditPos));
            var holder = new ChunkHolder();
            new CaptureChunkJob { Holder = holder }
                .Schedule(new QueryBuilder().WithAll<AuditPos>(), world).Complete();

            em.DestroyEntity(entities[0]);

            Assert.Throws<InvalidOperationException>(() => { _ = holder.Chunk.Count; });
            Assert.Throws<InvalidOperationException>(() => { var span = holder.Chunk.GetComponentDataSpan<AuditPos>(); });
        }

        [Fact]
        public void RelationBorrowTokenExpiresStructurallyWhenRelationIndexIsEmpty()
        {
            using var world = new World("audit-relation-borrow");
            var em = world.EntityManager;
            var source = em.NewEntity(typeof(AuditPos), typeof(AuditRel));
            var iterator = world.Query<AuditPos, AuditRel>().GetEnumerator();
            Assert.True(iterator.MoveNext());
            var result = iterator.Current;
            iterator.Dispose();

            var lookup = em.GetReadOnlyComponentLookup<AuditRel>();
            em.NewEntity(typeof(AuditPos));

            bool resultExpired = false;
            try { _ = result.Count; } catch (InvalidOperationException) { resultExpired = true; }
            Assert.True(resultExpired, "ChunkResult must expire after structural change even when the relation index is empty.");

            bool lookupExpired = false;
            try { _ = lookup[source]; } catch (InvalidOperationException) { lookupExpired = true; }
            Assert.True(lookupExpired, "ReadOnlyComponentLookup must expire after structural change.");
        }

        [Fact]
        public void ChunkPerEntityAccessorsRejectOutOfRangeIndices()
        {
            using var world = new World("audit-chunk-bounds");
            var em = world.EntityManager;
            em.CreateEntities(2, typeof(AuditPos));
            var chunk = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<AuditPos>()).Chunks[0];
            int count = chunk.EntityCount;

            Entity ignored = default;
            Assert.Throws<IndexOutOfRangeException>(() => { ignored = chunk.GetEntity(-1); });
            Assert.Throws<IndexOutOfRangeException>(() => { ignored = chunk.GetEntity(count); });
            Assert.Throws<IndexOutOfRangeException>(() => { _ = chunk.IsEntityChanged(-1); });
            Assert.Throws<IndexOutOfRangeException>(() => { _ = chunk.IsEntityChanged(count); });
            Assert.Throws<IndexOutOfRangeException>(() => chunk.MarkEntityChanged(-1));
            Assert.Throws<IndexOutOfRangeException>(() => chunk.MarkEntityChanged(count));
        }

        [Fact]
        public void SetComponentRelationAddsMissingRequiredDependencies()
        {
            using var world = new World("audit-relation-set-required");
            var em = world.EntityManager;
            var target = em.NewEntity(typeof(AuditPos));
            var entity = em.NewEntity(typeof(AuditReqBase), typeof(AuditReqRel));
            Assert.True(em.Has<AuditReqBase>(entity));
            em.RemoveComponent<AuditReqBase>(entity);
            Assert.False(em.Has<AuditReqBase>(entity));

            em.SetComponent(entity, new AuditReqRel { Target = RelationSlot.From(target) });

            Assert.True(em.Has<AuditReqBase>(entity));
            Assert.True(em.TryGetRelationship<AuditReqRel>(entity, out Entity actual));
            Assert.Equal(target, actual);
        }

        [Fact]
        public void ParallelWriterRelationWriteAddsMissingRequiredDependencies()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("audit-parallel-relation-required");
            var em = world.EntityManager;
            var target = em.NewEntity(typeof(AuditPos));
            var entity = em.NewEntity(typeof(AuditReqBase), typeof(AuditReqRel));
            em.RemoveComponent<AuditReqBase>(entity);
            Assert.False(em.Has<AuditReqBase>(entity));

            using var commands = new DeferredCommandBuffer();
            commands.EnsureParallelWriters(1);
            var writer = commands.CreateParallelWriter(0);
            writer.SetComponent(entity, new AuditReqRel { Target = RelationSlot.From(target) });
            commands.PlaybackParallel(em);

            Assert.True(em.Has<AuditReqBase>(entity));
            Assert.True(em.TryGetRelationship<AuditReqRel>(entity, out Entity actual));
            Assert.Equal(target, actual);
        }

        [Fact]
        public void CloneMarksSharedColumnsChanged()
        {
            using var world = new World("audit-clone-shared-changed");
            var em = world.EntityManager;
            var source = world.Spawn()
                .WithShared(new AuditShared { Id = 7 })
                .With(new AuditPos { X = 1 })
                .Build();
            em.ClearAllChangedBitMasks();

            em.CloneEntities(new[] { source });
            em.DestroyEntity(source);

            int visited = 0;
            foreach (var chunk in world.Query<AuditPos>().WithChanged<AuditShared>())
                visited += chunk.ReadOnlySpan<AuditPos>().Length;
            Assert.Equal(1, visited);
        }

        [Fact]
        public void SingleLeaseIsReleasedWhenCursorConstructionThrows()
        {
            using var world = new World("audit-single-lease");
            var em = world.EntityManager;
            em.NewEntity(typeof(AuditPos));
            var builder = new QueryBuilder().WithAll<AuditPos>();
            QueryTraversalCursor.ConstructionFailureCount = 1;
            try
            {
                Assert.Throws<InvalidOperationException>(() => world.Query<AuditPos>(builder).Single());
            }
            finally
            {
                QueryTraversalCursor.ConstructionFailureCount = 0;
            }

            Entity after = em.NewEntity(typeof(AuditPos));
            Assert.True(em.Has<AuditPos>(after));
        }

        [Fact]
        public void CreateChunkReusedHoleFailureRestoresSlabAccounting()
        {
            TestBackend.EnsureInitialized();
            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var world = new World("audit-slab-failure");
                var em = world.EntityManager;
                var types = new ComponentType[] { typeof(AuditPos), typeof(AuditShared) };
                var entities = new Entity[128];
                for (int i = 0; i < entities.Length; i++)
                    entities[i] = em.NewEntity(types.AsSpan(), (typeof(AuditShared), new AuditShared { Id = 7 }));
                var arch = em.GetEntityInfoRef(entities[0].Id).Archetype;
                Assert.Equal(2, arch.ChunkCount);
                for (int i = 0; i < 64; i++) em.DestroyEntity(entities[i]);
                em.CompactChunks();
                Assert.Equal(1, arch.ChunkCount);
                Assert.Equal(0, arch.VerifySlabInvariants());

                arch.ChunkConstructionFailureCount = 1;
                Assert.Throws<InvalidOperationException>(
                    () => em.NewEntity(types.AsSpan(), (typeof(AuditShared), new AuditShared { Id = 7 })));
                Assert.Equal(1, arch.ChunkCount);
                Assert.Equal(0, arch.VerifySlabInvariants());

                Entity extra = em.NewEntity(types.AsSpan(), (typeof(AuditShared), new AuditShared { Id = 7 }));
                Assert.True(em.Has<AuditPos>(extra));
                Assert.Equal(0, arch.VerifySlabInvariants());
            }
            finally
            {
                Archetype.ChunkCapacityOverride = savedCapacity;
            }
        }

        [Fact]
        public void DirectDisabledBuilderMatchesDisabledSemantics()
        {
            using var world = new World("audit-direct-disabled");
            var em = world.EntityManager;
            Entity without = em.NewEntity(typeof(AuditPos));
            Entity with = em.NewEntity(typeof(AuditPos), typeof(AuditGate));
            em.SetComponentEnabled<AuditGate>(with, false);
            var builder = new QueryBuilder();
            builder.All = new[] { ComponentTypeManager.GetComponentType(typeof(AuditPos)) };
            builder.Disabled = new[] { ComponentTypeManager.GetComponentType(typeof(AuditGate)) };

            Assert.Equal(1, world.CreateEntityQuery(builder).CalculateEntityCount());
            int visited = 0;
            foreach (var chunk in world.Query<AuditPos>(builder))
                visited += chunk.ReadOnlySpan<AuditPos>().Length;
            Assert.Equal(1, visited);
            Assert.NotEqual(without, with);

            var missing = new QueryBuilder();
            missing.All = new[] { ComponentTypeManager.GetComponentType(typeof(AuditPos)) };
            missing.Disabled = new[] { new ComponentType(int.MaxValue) };
            Assert.Equal(0, world.CreateEntityQuery(missing).CalculateEntityCount());
            int none = 0;
            foreach (var chunk in world.Query<AuditPos>(missing))
                none += chunk.ReadOnlySpan<AuditPos>().Length;
            Assert.Equal(0, none);
        }
    }
}
