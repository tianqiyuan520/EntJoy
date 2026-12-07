using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class ReviewFixesRegressionTests
    {
        private struct ReviewExtra : IComponentData { public int Value; }
        private struct ReviewFlag : IEnableableComponent { public int Value; }
        private struct ReviewSharedValue : ISharedComponentData { public int Value; }
        private struct ReviewTypedShared : ISharedComponentData, IEquatable<ReviewTypedShared>
        {
            public int Raw;
            public bool Equals(ReviewTypedShared other) => Raw / 10 == other.Raw / 10;
            public override int GetHashCode() => (Raw / 10).GetHashCode();
        }
        private struct ReviewNoopJob : IJob { public void Execute() { } }
        private struct ReviewThrowJob : IJob
        {
            public void Execute() => throw new InvalidOperationException("review-throw");
        }
        private struct ReviewParallelJob : IJobParallelFor { public void Execute(int index) { } }
        private struct ReviewForJob : IJobFor { public void Execute(int index) { } }
        private struct ReviewBatchJob : IJobParallelForBatch
        {
            public void Execute(int startIndex, int count) { }
        }

        public struct ReviewOwned : IComponentData, IDisposable
        {
            public int Handle;
            public static int DisposeCount;
            public void Dispose() => DisposeCount++;
        }

        [DisableAutoCreation]
        private struct ReviewProbeChunkJob : IJobChunk
        {
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask) { }
        }

        [DisableAutoCreation]
        private struct ReviewDependencyProbeSystem : ISystem, ISystemWithState
        {
            public static bool ReturnedNonNull;
            public static bool DependencyNonNull;
            public static World FeedWorld;

            public void OnUpdate(ref SystemState state)
            {
                var handle = ChunkJobExtensions.Schedule(new ReviewProbeChunkJob(), new QueryBuilder().WithAll<Position>(), FeedWorld);
                ReturnedNonNull = !handle.IsNull;
                DependencyNonNull = !state.Dependency.IsNull;
            }
        }

        [DisableAutoCreation]
        private struct ReviewDuplicateSystem : ISystem
        {
            public void OnUpdate() { }
        }

        [Fact]
        public void ThreeArityWithAll_MutatesBuilderInStatementForm()
        {
            var builder = new QueryBuilder();
            builder.WithAll<Position, Velocity, ReviewExtra>();
            Assert.NotNull(builder.All);
            Assert.Equal(3, builder.All.Length);
        }

        [Fact]
        public void InvalidSchedulingDimensions_Throw()
        {
            TestBackend.EnsureInitialized();
            var parallel = new ReviewParallelJob();
            Assert.Throws<ArgumentOutOfRangeException>(() => JobScheduler.ScheduleParallelFor(ref parallel, -1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => JobScheduler.ScheduleParallelFor(ref parallel, 1, int.MinValue));
            var forJob = new ReviewForJob();
            Assert.Throws<ArgumentOutOfRangeException>(() => JobScheduler.ScheduleFor(ref forJob, -1));
            var batch = new ReviewBatchJob();
            Assert.Throws<ArgumentOutOfRangeException>(() => JobScheduler.ScheduleBatch(ref batch, -1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => JobScheduler.ScheduleBatch(ref batch, 1, int.MinValue));
        }

        [Fact]
        public void StaleNativeDependency_IsRejectedInsteadOfDropped()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;

            var first = new ReviewNoopJob();
            JobHandle live = JobScheduler.Schedule(ref first);
            JobHandle stale = live;
            live.Complete();

            var second = new ReviewNoopJob();
            Assert.Throws<InvalidOperationException>(() => JobScheduler.Schedule(ref second, stale));
            using var scope = new BatchScope();
            Assert.Throws<InvalidOperationException>(() => scope.Add(ref second, stale));
        }

        [Fact]
        public void DestroyEntity_FastPath_StillNotifiesDestroyedObservers()
        {
            using var world = new World("ReviewObserverFastPath");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));
            int destroyed = 0;
            em.AddObserver<Position>(ObserverEvents.Destroyed, (entities, values) => destroyed += entities.Length);

            em.DestroyEntity(entity);

            Assert.Equal(1, destroyed);
        }

        [Fact]
        public void SharedCreation_RejectsMismatchedValueType()
        {
            using var world = new World("ReviewSharedType");
            var em = world.EntityManager;
            var types = new ComponentType[] { typeof(Material), typeof(Position) };

            Assert.Throws<ArgumentException>(() =>
                em.NewEntity(types, (typeof(Material), (object)"not-a-material")));
        }

        [Fact]
        public void SharedCreationAndSet_NotifyObserversWithActualValue()
        {
            using var world = new World("ReviewSharedObserver");
            var em = world.EntityManager;
            int addedMaterial = 0, addedPosition = 0, setMaterial = 0;
            int addedValue = -1, setValue = -1;
            em.AddObserver<Material>(ObserverEvents.Added, (entities, values) =>
            {
                addedMaterial += entities.Length;
                addedValue = values[0].Id;
            });
            em.AddObserver<Position>(ObserverEvents.Added, (entities, values) => addedPosition += entities.Length);
            em.AddObserver<Material>(ObserverEvents.Set, (entities, values) =>
            {
                setMaterial += entities.Length;
                setValue = values[0].Id;
            });

            var types = new ComponentType[] { typeof(Material), typeof(Position) };
            var entity = em.NewEntity(types, (typeof(Material), (object)new Material(7)));
            Assert.Equal(1, addedMaterial);
            Assert.Equal(7, addedValue);
            Assert.Equal(1, addedPosition);

            em.SetSharedComponent(entity, new Material(9));
            Assert.Equal(1, setMaterial);
            Assert.Equal(9, setValue);
            Assert.Equal(9, em.GetSharedComponent<Material>(entity).Id);

            Assert.Throws<NotSupportedException>(() => em.Set(entity, new Material(11)));
            Assert.Throws<NotSupportedException>(() => em.SetRaw(entity, typeof(Material), new Material(12)));
        }

        [Fact]
        public unsafe void DeferredAndPointerBatchCreation_NotifyAddedObservers()
        {
            using var world = new World("ReviewBatchObserver");
            var em = world.EntityManager;
            int added = 0;
            em.AddObserver<Position>(ObserverEvents.Added, (entities, values) => added += entities.Length);

            using (var ecb = new DeferredCommandBuffer())
            {
                ecb.CreateEntitiesRange(2, typeof(Position));
                ecb.Playback(em);
            }
            Assert.Equal(2, added);

            Entity* buffer = stackalloc Entity[2];
            Assert.Equal(2, em.CreateEntities(2,
                new[] { ComponentTypeManager.GetComponentType(typeof(Position)) }, buffer, 2));
            Assert.Equal(4, added);
            Assert.True(em.IsAlive(buffer[0]));
            Assert.True(em.IsAlive(buffer[1]));
        }

        [Fact]
        public void BlittableSharedComparison_UsesSameObjectEqualityAsFiltering()
        {
            using var world = new World("ReviewSharedComparer");
            var em = world.EntityManager;
            var type = typeof(ReviewTypedShared);
            var entity = em.NewEntity(new[] { ComponentTypeManager.GetComponentType(type) },
                new[] { (type, (object)new ReviewTypedShared { Raw = 1 }) });

            em.SetSharedComponent(entity, new ReviewTypedShared { Raw = 2 });
            Assert.Equal(2, em.GetSharedComponent<ReviewTypedShared>(entity).Raw);
            var query = em.GetOrCreateEntityQuery(new QueryBuilder()
                .WithAll<ReviewTypedShared>()
                .WithShared(new ReviewTypedShared { Raw = 2 }));
            Assert.Equal(1, query.CalculateEntityCount());
        }

        [Fact]
        public unsafe void RawComponentSizeMismatch_IsRejected()
        {
            using var world = new World("ReviewRawSize");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));
            byte* buffer = stackalloc byte[64];
            bool threw = false;
            try
            {
                em.AddComponentRaw(entity, ComponentTypeManager.GetComponentType(typeof(Position)), buffer, 64);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Assert.True(threw);
        }

        [Fact]
        public unsafe void RawComponentOverwrite_DisposesOldValue()
        {
            ComponentTypeManager.RegisterDisposable<ReviewOwned>();
            ReviewOwned.DisposeCount = 0;
            using var world = new World("ReviewRawDispose");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(ReviewOwned));
            var replacement = new ReviewOwned { Handle = 7 };

            em.AddComponentRaw(entity, ComponentTypeManager.GetComponentType(typeof(ReviewOwned)),
                (byte*)&replacement, System.Runtime.CompilerServices.Unsafe.SizeOf<ReviewOwned>());

            Assert.Equal(1, ReviewOwned.DisposeCount);
            Assert.Equal(7, em.GetComponentReadOnly<ReviewOwned>(entity).Handle);
        }

        [Fact]
        public unsafe void AddComponent_SharedComponent_IsRejected()
        {
            using var world = new World("ReviewSharedAdd");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));
            var material = new Material(5);

            Assert.Throws<NotSupportedException>(() => em.AddComponent(entity, new Material(5)));
            bool threw = false;
            try
            {
                em.AddComponentRaw(entity, ComponentTypeManager.GetComponentType(typeof(Material)),
                    (byte*)&material, System.Runtime.CompilerServices.Unsafe.SizeOf<Material>());
            }
            catch (NotSupportedException)
            {
                threw = true;
            }
            Assert.True(threw);
        }

        [Fact]
        public void QueryChunksWithQuery_PreservesEnabledFilter()
        {
            using var world = new World("ReviewQueryChunksFilter");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(ReviewFlag));
            var disabled = em.NewEntity(typeof(Position), typeof(ReviewFlag));
            em.SetComponentEnabled<ReviewFlag>(disabled, false);
            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>().WithEnabled<ReviewFlag>());

            int count = 0;
            foreach (var chunk in world.QueryChunks<Position>(query))
                count += chunk.Length;

            Assert.Equal(1, count);
        }

        [Fact]
        public void QueryTraversalPlan_DetectsMutatedColumnsArray()
        {
            using var world = new World("ReviewMutatedTraversalColumns");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity));
            em.NewEntity(typeof(Position), typeof(ReviewExtra));
            var builder = new QueryBuilder().WithAll<Position>();
            var query = em.GetOrCreateEntityQuery(builder);
            var columns = new[] { ComponentTypeManager.GetComponentType(typeof(Position)) };
            _ = new QueryTraversalCursor(query, builder, columns);

            columns[0] = ComponentTypeManager.GetComponentType(typeof(ReviewExtra));
            Assert.Throws<KeyNotFoundException>(() => new QueryTraversalCursor(query, builder, columns));
        }

        [Fact]
        public void CommandBufferRejectsSharedComponentValueWritesAtRecordTime()
        {
            using var world = new World("ReviewEcbSharedReject");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position));
            using var ecb = new DeferredCommandBuffer();

            Assert.Throws<NotSupportedException>(() => ecb.AddComponent(entity, new Material(1)));
            using (var values = new NativeArray<Material>(1, Allocator.Temp))
            {
                int batchId = ecb.CreateEntitiesRange(1, typeof(Position));
                Assert.Throws<NotSupportedException>(() => ecb.SetComponentRange(batchId, values));
            }

            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            Assert.Throws<NotSupportedException>(() => writer.SetComponent(entity, new Material(2)));
        }

        [Fact]
        public void SetComponentRange_WithUnknownBatchId_ThrowsWithoutRecord()
        {
            using var world = new World("ReviewSetRangeBatchValidation");
            using var ecb = new DeferredCommandBuffer();
            var values = new NativeArray<Position>(1, Allocator.Temp);
            try
            {
                values[0] = new Position { X = 3 };
                Assert.Throws<ArgumentOutOfRangeException>(() => ecb.SetComponentRange(0, values));
                Assert.Equal(0, ecb.CommandCount);

                int batchId = ecb.CreateEntitiesRange(1, typeof(Position));
                ecb.SetComponentRange(batchId, values);
                Assert.Equal(2, ecb.CommandCount);
                ecb.Playback(world.EntityManager);
                Assert.Equal(1, world.EntityManager
                    .GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>())
                    .CalculateEntityCount());
            }
            finally { values.Dispose(); }
        }

        [Fact]
        public void BatchScope_SubmitSingleHandle_IsIdempotent()
        {
            TestBackend.EnsureInitialized(2);
            using var scope = new BatchScope();
            var first = new ReviewNoopJob();
            var second = new ReviewNoopJob();
            scope.Add(ref first);
            scope.Add(ref second);

            var h1 = scope.SubmitSingleHandle();
            var h2 = scope.SubmitSingleHandle();
            Assert.Equal(h1, h2);
            h1.Complete();
        }

        [Fact]
        public void ParallelWriter_AfterOwnerDispose_ThrowsInsteadOfUsingFreedState()
        {
            using var world = new World("ReviewWriterAfterDispose");
            var ecb = new DeferredCommandBuffer();
            ecb.EnsureParallelWriters(1);
            var writer = ecb.CreateParallelWriter(0);
            ecb.Dispose();

            Assert.Throws<ObjectDisposedException>(() => writer.SetComponent(default, new Position()));
            Assert.Throws<ObjectDisposedException>(() => writer.DestroyEntity(default));
        }

        [Fact]
        public void DuplicateComponentTypes_AreRejectedBeforeCreatingArchetypeOrCommand()
        {
            using var world = new World("ReviewDuplicateComponentTypes");
            var em = world.EntityManager;
            Assert.Throws<ArgumentException>(() => em.NewEntity(typeof(Position), typeof(Position)));

            using var ecb = new DeferredCommandBuffer();
            Assert.Throws<ArgumentException>(() => ecb.CreateEntitiesRange(1, typeof(Position), typeof(Position)));
            Assert.Equal(0, ecb.CommandCount);
        }

        [Fact]
        public void QueryBuilder_DoesNotShareStaticTypeArraysAndDeduplicates()
        {
            var first = new QueryBuilder().WithAll<Position>();
            var second = new QueryBuilder().WithAll<Position>();
            Assert.NotSame(first.All, second.All);

            first.All[0] = ComponentTypeManager.GetComponentType(typeof(Velocity));
            var third = new QueryBuilder().WithAll<Position>();
            Assert.Equal(ComponentTypeManager.GetComponentType(typeof(Position)).Id, third.All[0].Id);

            var duplicate = new QueryBuilder().WithAll<Position, Position>();
            Assert.Single(duplicate.All);
        }

        [Fact]
        public void QueryBuilder_HighArityGeneratedWithAll_Deduplicates()
        {
            var builder = new QueryBuilder();
            builder.WithAll<Position, Position, Position, Position, Position, Position, Position, Position, Position,
                Position, Position, Position, Position, Position, Position, Position, Position>();
            Assert.Single(builder.All);
        }

        [Fact]
        public void HighArityWorldQuery_BuilderWithRequiredType_DeduplicatesQueryKey()
        {
            using var world = new World("ReviewHighArityQueryDedup");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity), typeof(ReviewExtra));
            var builder = new QueryBuilder().WithAll<Position>();
            foreach (var _ in world.Query<Position, Velocity, ReviewExtra>(builder)) { }

            world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position, Velocity, ReviewExtra>());
            Assert.Equal(1, world.QueryCacheCount);
        }

        [Fact]
        public void ThreeArityQueryChunksWithQuery_PreservesEnabledFilter()
        {
            using var world = new World("ReviewTupleQueryChunksFilter");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(Velocity), typeof(ReviewExtra), typeof(ReviewFlag));
            var disabled = em.NewEntity(typeof(Position), typeof(Velocity), typeof(ReviewExtra), typeof(ReviewFlag));
            em.SetComponentEnabled<ReviewFlag>(disabled, false);
            var query = em.GetOrCreateEntityQuery(
                new QueryBuilder().WithAll<Position, Velocity, ReviewExtra>().WithEnabled<ReviewFlag>());

            int count = 0;
            foreach (var chunk in world.QueryChunks<Position, Velocity, ReviewExtra>(query))
                count += chunk.Length;

            Assert.Equal(1, count);
        }

        [Fact]
        public void ToComponentDataArray_SharedComponent_IsRejected()
        {
            using var world = new World("ReviewSharedArray");
            var em = world.EntityManager;
            var types = new ComponentType[] { typeof(Material), typeof(Position) };
            em.NewEntity(types, (typeof(Material), (object)new Material(3)));
            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Material, Position>());

            Assert.Throws<NotSupportedException>(() => query.ToComponentDataArray<Material>());
        }

        [Fact]
        public void GetGroupsOf_StaleVersion_ReturnsEmptyAfterIdReuse()
        {
            using var world = new World("ReviewGroupStale");
            var em = world.EntityManager;
            var old = em.NewEntity(typeof(Position));
            em.DestroyEntity(old);
            var fresh = em.NewEntity(typeof(Position));
            Assert.Equal(old.Id, fresh.Id);
            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());

            Assert.Empty(world.GetGroupsOf(old));
            Assert.Contains(query, world.GetGroupsOf(fresh));
        }

        [Fact]
        public void QueryChunksView_RemainsSnapshotAfterRefresh()
        {
            TestBackend.EnsureInitialized();
            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var world = new World("ReviewChunksSnapshot");
                var em = world.EntityManager;
                var entities = em.CreateEntities(128, typeof(Position));
                var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithAll<Position>());
                var view = query.Chunks;
                Assert.Equal(2, view.Count);

                foreach (var entity in entities)
                    em.DestroyEntity(entity);

                Assert.Equal(0, query.Chunks.Count);
                Assert.Equal(2, view.Count);
            }
            finally
            {
                Archetype.ChunkCapacityOverride = savedCapacity;
            }
        }

        [Fact]
        public void Compaction_PreservesEntityColumnChangeStateAndChunkVersion()
        {
            TestBackend.EnsureInitialized();
            int savedCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var world = new World("ReviewCompactionChanged");
                var em = world.EntityManager;
                var entities = em.CreateEntities(65, typeof(Position), typeof(Velocity));
                em.DestroyEntity(entities[0]);
                var moved = entities[64];
                em.ClearAllChangedBitMasks();
                ulong generation = em.ChangeVersion;
                em.Set(moved, new Position { X = 7 });

                em.CompactChunks(30f);

                ref var info = ref em.GetEntityInfoRef(moved.Id);
                var chunk = info.Archetype.ChunkListInternal[info.ChunkIndex];
                int positionColumn = info.Archetype.GetComponentTypeIndex(
                    ComponentTypeManager.GetComponentType(typeof(Position)));
                int velocityColumn = info.Archetype.GetComponentTypeIndex(
                    ComponentTypeManager.GetComponentType(typeof(Velocity)));
                Assert.True(chunk.IsEntityChanged(info.SlotInChunk));
                Assert.True(chunk.HasColumnChanged(positionColumn));
                Assert.False(chunk.HasColumnChanged(velocityColumn));
                Assert.True(chunk.ChangeVersion >= generation);
            }
            finally
            {
                Archetype.ChunkCapacityOverride = savedCapacity;
            }
        }

        [Fact]
        public void AddOrRemoveComponent_PreservesExistingChangedColumn()
        {
            using var world = new World("ReviewComponentMoveChanged");
            var em = world.EntityManager;
            var added = em.NewEntity(typeof(Position));
            em.ClearAllChangedBitMasks();
            em.Set(added, new Position { X = 3 });
            em.AddComponent(added, new Velocity { X = 1 });
            ref var addedInfo = ref em.GetEntityInfoRef(added.Id);
            var addedChunk = addedInfo.Archetype.ChunkListInternal[addedInfo.ChunkIndex];
            Assert.True(addedChunk.HasColumnChanged(addedInfo.Archetype.GetComponentTypeIndex(
                ComponentTypeManager.GetComponentType(typeof(Position)))));

            var removed = em.NewEntity(typeof(Position), typeof(Velocity));
            em.ClearAllChangedBitMasks();
            em.Set(removed, new Position { X = 4 });
            em.RemoveComponent<Velocity>(removed);
            ref var removedInfo = ref em.GetEntityInfoRef(removed.Id);
            var removedChunk = removedInfo.Archetype.ChunkListInternal[removedInfo.ChunkIndex];
            Assert.True(removedChunk.HasColumnChanged(removedInfo.Archetype.GetComponentTypeIndex(
                ComponentTypeManager.GetComponentType(typeof(Position)))));
        }

        [Fact]
        public void SetSharedComponent_MarksSharedColumnChanged()
        {
            using var world = new World("ReviewSharedChanged");
            var em = world.EntityManager;
            var types = new ComponentType[] { typeof(Material), typeof(Position) };
            var entity = em.NewEntity(types, (typeof(Material), (object)new Material(1)));
            em.ClearAllChangedBitMasks();

            em.SetSharedComponent(entity, new Material(2));

            ref var info = ref em.GetEntityInfoRef(entity.Id);
            var chunk = info.Archetype.ChunkListInternal[info.ChunkIndex];
            Assert.True(chunk.IsEntityChanged(info.SlotInChunk));
            Assert.True(chunk.HasColumnChanged(info.Archetype.GetComponentTypeIndex(
                ComponentTypeManager.GetComponentType(typeof(Material)))));
        }

        [Fact]
        public void CombinedDependencyRelease_WithUnobservedFailure_ReleasesHandleStates()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            try { NativeJobScheduler.FlushRecordedExceptions(); } catch { }
            if (!NativeJobCore.TryGetLiveHandleStateCount(out long baseline)) return;

            var throwing = new ReviewThrowJob();
            JobHandle failed = JobScheduler.Schedule(ref throwing);
            var noop = new ReviewNoopJob();
            JobHandle ok = JobScheduler.Schedule(ref noop);
            Assert.True(SpinWait.SpinUntil(() => failed.IsCompleted && ok.IsCompleted, TimeSpan.FromSeconds(5)));

            JobHandle combined = JobHandle.CombineDependencies(failed, ok);
            Assert.True(SpinWait.SpinUntil(() => combined.IsCompleted, TimeSpan.FromSeconds(5)));
            try { combined.Complete(); } catch { }
            try { NativeJobScheduler.FlushRecordedExceptions(); } catch { }

            Assert.True(SpinWait.SpinUntil(() =>
            {
                NativeJobCore.TryGetLiveHandleStateCount(out long now);
                return now <= baseline;
            }, TimeSpan.FromSeconds(2)));
            NativeJobCore.TryGetLiveHandleStateCount(out long after);
            Assert.True(after <= baseline, $"live handle states after release: {after}, baseline: {baseline}");
        }

        [Fact]
        public unsafe void ContextPool_AfterManagedFallback_UsesTaggedCleanup()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            var field = typeof(NativeJobCore).GetField(
                "s_managedContextsEverAllocated", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(field);
            int previous = (int)field!.GetValue(null)!;
            try
            {
                field.SetValue(null, 1);
                var cleanup = (delegate* unmanaged[Cdecl]<void*, void>)NativeJobScheduler.PooledJobContextCleanupPtr;
                IntPtr nativeContext = NativeJobScheduler.RentJobContext(32);
                cleanup((void*)nativeContext);

                byte* raw = (byte*)Marshal.AllocHGlobal(64);
                *(int*)raw = 32;
                *(int*)(raw + sizeof(int)) = 0x4D414E41;
                cleanup(raw + 16);
            }
            finally
            {
                field.SetValue(null, previous);
            }
        }

        [Fact]
        public unsafe void ContextPool_ManagedRentReturnedAfterNativeLoad_UsesManagedPath()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            var dllField = typeof(NativeJobCore).GetField(
                "_nativeDll", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(dllField);
            IntPtr previous = (IntPtr)dllField!.GetValue(null)!;
            try
            {
                dllField.SetValue(null, IntPtr.Zero);
                IntPtr raw = NativeJobCore.ContextPool.Rent(128);
                dllField.SetValue(null, previous);
                NativeJobCore.ContextPool.Return(raw, 128);
            }
            finally
            {
                if ((IntPtr)dllField.GetValue(null)! == IntPtr.Zero)
                    dllField.SetValue(null, previous);
            }
        }

        [Fact]
        public void SystemStateDependency_ReflectsImplicitScheduling()
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("ReviewSystemState");
            world.EntityManager.NewEntity(typeof(Position));
            ReviewDependencyProbeSystem.FeedWorld = world;
            var runner = new SystemRunner(world);
            runner.RegisterSystem<ReviewDependencyProbeSystem>();
            ReviewDependencyProbeSystem.ReturnedNonNull = false;
            ReviewDependencyProbeSystem.DependencyNonNull = false;

            runner.Update();

            Assert.True(ReviewDependencyProbeSystem.ReturnedNonNull);
            Assert.True(ReviewDependencyProbeSystem.DependencyNonNull);
        }

        [Fact]
        public void DuplicateSystemRegistration_Throws()
        {
            using var world = new World("ReviewDuplicateSystem");
            var runner = new SystemRunner(world);
            runner.RegisterSystem<ReviewDuplicateSystem>();
            Assert.Throws<InvalidOperationException>(() => runner.RegisterSystem<ReviewDuplicateSystem>());
        }

        [Fact]
        public unsafe void DeferredCreateEntitiesRange_ClonesTypeArray()
        {
            using var world = new World("ReviewEcbTypes");
            var em = world.EntityManager;
            var types = new ComponentType[] { typeof(Position) };
            using var ecb = new DeferredCommandBuffer();
            ecb.CreateEntitiesRange(1, types);
            types[0] = ComponentTypeManager.GetComponentType(typeof(Velocity));

            ecb.Playback(em);

            Assert.Equal(1, ecb.CreatedEntityCount);
            var created = ecb.CreatedEntities[0];
            var archetype = em.GetEntityInfoRef(created.Id).Archetype;
            Assert.True(archetype.HasComponent(ComponentTypeManager.GetComponentType(typeof(Position))));
            Assert.False(archetype.HasComponent(ComponentTypeManager.GetComponentType(typeof(Velocity))));
        }

        [Fact]
        public void RemovedObserver_OnSharedComponent_ReceivesOldSharedValue()
        {
            using var world = new World("ReviewSharedRemovedObserver");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(Position), typeof(ReviewSharedValue));
            em.SetSharedComponent(entity, new ReviewSharedValue { Value = 5 });
            int seen = -1;
            em.AddObserver<ReviewSharedValue>(ObserverEvents.Removed,
                (entities, values) => seen = values.Length > 0 ? values[0].Value : -1);

            em.RemoveComponent<ReviewSharedValue>(entity);

            Assert.Equal(5, seen);
        }

        [Fact]
        public void ManagedShared_DefaultValue_IsIndependentOfFirstSetValue()
        {
            using var world = new World("ReviewManagedSharedDefault");
            var em = world.EntityManager;
            var first = em.NewEntity(typeof(Position), typeof(MeshAsset));
            var second = em.NewEntity(typeof(Position), typeof(MeshAsset));
            Assert.Null(em.GetSharedComponent<MeshAsset>(first));
            Assert.Null(em.GetSharedComponent<MeshAsset>(second));

            var mesh = new MeshAsset("mesh");
            em.SetSharedComponent(first, mesh);

            Assert.Same(mesh, em.GetSharedComponent<MeshAsset>(first));
            Assert.Null(em.GetSharedComponent<MeshAsset>(second));
            Assert.NotEqual(em.GetEntityInfoRef(first.Id).ChunkIndex, em.GetEntityInfoRef(second.Id).ChunkIndex);
        }

        [Fact]
        public void SharedFilter_ExplicitNull_MatchesOnlyDefaultManagedValue()
        {
            using var world = new World("ReviewSharedNullFilter");
            var em = world.EntityManager;
            em.NewEntity(typeof(Position), typeof(MeshAsset));
            em.NewEntity(new ComponentType[] { typeof(Position), typeof(MeshAsset) },
                (typeof(MeshAsset), (object)new MeshAsset("mesh")));
            int count = 0;
            foreach (var chunk in world.Query<Position>(new QueryBuilder().WithShared<MeshAsset>(null)))
                count += chunk.Count;

            Assert.Equal(1, count);
        }

        [Fact]
        public void MatchesSharedValue_DoesNotMutateWildcardQueryRules()
        {
            using var world = new World("ReviewSharedQueryRules");
            var em = world.EntityManager;
            var mesh = new MeshAsset("mesh");
            em.NewEntity(typeof(Position), typeof(MeshAsset));
            var explicitEntity = em.NewEntity(new ComponentType[] { typeof(Position), typeof(MeshAsset) },
                (typeof(MeshAsset), (object)mesh));
            var wildcard = em.GetArchetypeQuery(new QueryBuilder().WithShared<MeshAsset>(mesh));
            Assert.False(wildcard.SnapshotRules().HasSharedFilterValue);

            var info = em.GetEntityInfoRef(explicitEntity.Id);
            var chunk = info.Archetype.ChunkListInternal[info.ChunkIndex];
            Assert.True(wildcard.MatchesSharedValue(chunk, mesh));
            Assert.False(wildcard.SnapshotRules().HasSharedFilterValue);
            Assert.Null(wildcard.SnapshotRules().SharedFilterValue);
        }

        [Fact]
        public void WildcardSharedQueryKey_IgnoresStaleFilterValue()
        {
            using var world = new World("ReviewSharedQueryKey");
            var first = new QueryBuilder().WithShared<MeshAsset>(new MeshAsset("a"));
            first.HasSharedFilterValue = false;
            var second = new QueryBuilder().WithShared<MeshAsset>(new MeshAsset("b"));
            second.HasSharedFilterValue = false;

            Assert.Same(world.GetOrCreateEntityQuery(first), world.GetOrCreateEntityQuery(second));
        }

        [Fact]
        public void MatchesSharedValue_OnChunkWithoutSharedType_ReturnsFalse()
        {
            using var world = new World("ReviewSharedFilterMissingType");
            var em = world.EntityManager;
            var mesh = new MeshAsset("mesh");
            em.NewEntity(typeof(Position), typeof(MeshAsset));
            var plain = em.NewEntity(typeof(Position));
            var query = em.GetOrCreateEntityQuery(new QueryBuilder().WithShared<MeshAsset>(mesh));
            var info = em.GetEntityInfoRef(plain.Id);
            var chunk = info.Archetype.ChunkListInternal[info.ChunkIndex];

            Assert.False(query.MatchesSharedValue(chunk, mesh));
        }

        [Fact]
        public void WildcardSharedFilter_OnChunkWithoutSharedType_ReturnsFalse()
        {
            using var world = new World("ReviewWildcardSharedFilterMissingType");
            var em = world.EntityManager;
            var plain = em.NewEntity(typeof(Position));
            var info = em.GetEntityInfoRef(plain.Id);
            var chunk = info.Archetype.ChunkListInternal[info.ChunkIndex];
            var builder = new QueryBuilder().WithShared<MeshAsset>(new MeshAsset("mesh"));
            builder.HasSharedFilterValue = false;

            Assert.False(em.MatchesSharedFilter(builder, chunk));
        }

        [Fact]
        public void DisabledSharedFilterQueryKey_IgnoresStaleSharedType()
        {
            using var world = new World("ReviewSharedFilterDisabledKey");
            var plain = new QueryBuilder();
            var stale = new QueryBuilder().WithShared<MeshAsset>(new MeshAsset("mesh"));
            stale.HasSharedFilter = false;

            Assert.Same(world.GetOrCreateEntityQuery(plain), world.GetOrCreateEntityQuery(stale));
        }

        [Fact]
        public void DisabledRelationshipFilterQueryKey_IgnoresStaleTarget()
        {
            using var world = new World("ReviewRelationshipFilterDisabledKey");
            var target = world.EntityManager.NewEntity(typeof(Position));
            var plain = new QueryBuilder();
            var stale = new QueryBuilder().WithRelationship<ChildOf>(target);
            stale.HasRelationshipFilter = false;

            Assert.Same(world.GetOrCreateEntityQuery(plain), world.GetOrCreateEntityQuery(stale));
        }

        [Fact]
        public void DisabledChangedSinceQueryKey_IgnoresStaleVersion()
        {
            using var world = new World("ReviewChangedSinceDisabledKey");
            var plain = new QueryBuilder();
            var stale = new QueryBuilder().ChangedSince(7);
            stale.HasChangedSince = false;

            Assert.Same(world.GetOrCreateEntityQuery(plain), world.GetOrCreateEntityQuery(stale));
        }

        [Fact]
        public void QueryKeyCapture_NormalizesInactiveFilterFields()
        {
            using var world = new World("ReviewQueryKeyNormalization");
            var target = world.EntityManager.NewEntity(typeof(Position));
            var builder = new QueryBuilder()
                .WithRelationship<ChildOf>(target)
                .WithShared<MeshAsset>(new MeshAsset("mesh"))
                .ChangedSince(7);
            builder.HasRelationshipFilter = false;
            builder.HasSharedFilter = false;
            builder.HasChangedSince = false;

            var rules = world.CreateEntityQuery(builder).SnapshotRules();

            Assert.False(rules.HasRelationshipFilter);
            Assert.Equal(0, rules.RelationshipFilterTarget.TargetId);
            Assert.False(rules.HasSharedFilter);
            Assert.Null(rules.SharedFilterValue);
            Assert.Equal(0, rules.SharedFilterType.Id);
            Assert.False(rules.HasChangedSince);
            Assert.Equal(0UL, rules.ChangedSinceVersion);
        }

        [Fact]
        public void NewEntityWithoutSharedValues_UsesDefaultSharedChunk()
        {
            using var world = new World("ReviewSharedDefaultCreation");
            var em = world.EntityManager;
            var explicitEntity = em.NewEntity(new ComponentType[] { typeof(Position), typeof(MeshAsset) },
                (typeof(MeshAsset), (object)new MeshAsset("mesh")));
            var defaultEntity = em.NewEntity(typeof(Position), typeof(MeshAsset));

            Assert.Null(em.GetSharedComponent<MeshAsset>(defaultEntity));
            Assert.NotEqual(em.GetEntityInfoRef(explicitEntity.Id).ChunkIndex,
                em.GetEntityInfoRef(defaultEntity.Id).ChunkIndex);

            var batch = em.CreateEntities(2, typeof(Position), typeof(MeshAsset));
            foreach (var entity in batch)
                Assert.Null(em.GetSharedComponent<MeshAsset>(entity));
        }

        [Fact]
        public void PartialSharedValues_UseDefaultForUnspecifiedSharedTypes()
        {
            using var world = new World("ReviewPartialSharedValues");
            var em = world.EntityManager;
            em.NewEntity(new ComponentType[] { typeof(Position), typeof(Material), typeof(MeshAsset) },
                (typeof(Material), (object)new Material(7)),
                (typeof(MeshAsset), (object)new MeshAsset("mesh")));

            var partial = em.NewEntity(new ComponentType[] { typeof(Position), typeof(Material), typeof(MeshAsset) },
                (typeof(MeshAsset), (object)new MeshAsset("mesh")));

            Assert.Equal(0, em.GetSharedComponent<Material>(partial).Id);
            Assert.Same("mesh", em.GetSharedComponent<MeshAsset>(partial).Name);
        }
    }
}
