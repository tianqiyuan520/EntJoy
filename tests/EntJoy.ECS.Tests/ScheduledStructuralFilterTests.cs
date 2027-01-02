using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class ScheduledStructuralFilterTests
    {
        private struct ProbePosition { public int X; }
        private struct ProbeMarker { public int X; }
        private struct ProbeGate : IEnableableComponent { public int Value; }
        private struct RawProbeJob : IJobChunk
        {
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) { }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private unsafe delegate void RawChunkProbeDelegate(IntPtr context, ChunkJobData* data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private unsafe delegate void RawEntityRangeProbeDelegate(IntPtr context, EntityBatchData* batches, int startIndex, int count);

        private static readonly RawChunkProbeDelegate RawChunkProbe;
        private static readonly RawEntityRangeProbeDelegate RawEntityRangeProbe;
        private static readonly IntPtr RawChunkProbePointer;
        private static readonly IntPtr RawEntityRangeProbePointer;
        private static ConcurrentBag<int> _rawSeen = new();

        static ScheduledStructuralFilterTests()
        {
            unsafe
            {
                RawChunkProbe = ProbeRawChunk;
                RawEntityRangeProbe = ProbeRawEntityRange;
            }
            RawChunkProbePointer = Marshal.GetFunctionPointerForDelegate(RawChunkProbe);
            RawEntityRangeProbePointer = Marshal.GetFunctionPointerForDelegate(RawEntityRangeProbe);
        }

        private static unsafe void ProbeRawChunk(IntPtr context, ChunkJobData* data)
        {
            int* values = (int*)data->requiredComponentArrays[0];
            ulong* bits = data->filter.relationshipBits;
            for (int i = 0; i < data->entityCount; i++)
                if (bits == null || ((bits[i >> 6] >> (i & 63)) & 1UL) != 0)
                    _rawSeen.Add(values[i]);
        }

        private static unsafe void ProbeRawEntityRange(IntPtr context, EntityBatchData* batches, int startIndex, int count)
        {
            for (int index = startIndex; index < startIndex + count; index++)
            {
                EntityBatchData* data = batches + index;
                int* values = (int*)data->componentArrays[0];
                ulong* bits = data->filter.relationshipBits;
                for (int i = 0; i < data->entityCount; i++)
                    if (bits == null || ((bits[i >> 6] >> (i & 63)) & 1UL) != 0)
                        _rawSeen.Add(values[i]);
            }
        }

        private static int[] RunRawChunk(World world, QueryBuilder query)
        {
            _rawSeen = new ConcurrentBag<int>();
            var job = new RawProbeJob();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ProbeMarker)).Id };
            NativeJobHandle handle = ChunkJobScheduler.ScheduleChunkRawWithWorkerCap(
                ref job, world.EntityManager, query, RawChunkProbePointer, required, workerCap: 2, world: world);
            NativeJobScheduler.Complete(ref handle);
            return _rawSeen.OrderBy(x => x).ToArray();
        }

        private static int[] RunRawEntityRange(World world, QueryBuilder query)
        {
            _rawSeen = new ConcurrentBag<int>();
            var job = new RawProbeJob();
            int[] required = { ComponentTypeManager.GetComponentType(typeof(ProbeMarker)).Id };
            NativeJobHandle handle = ChunkJobScheduler.ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize(
                ref job, world.EntityManager, query, RawEntityRangeProbePointer, required, workerCap: 2, rangeSize: 16, world: world);
            NativeJobScheduler.Complete(ref handle);
            return _rawSeen.OrderBy(x => x).ToArray();
        }

        private struct CollectPositionsJob : IJobChunk
        {
            public static ConcurrentBag<int> Seen;
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
            {
                var values = chunk.GetComponentDataSpan<ProbePosition>();
                int start = 0;
                while (mask.TryGetNextRange(ref start, out int rangeStart, out int rangeEnd))
                    for (int i = rangeStart; i < rangeEnd; i++) Seen.Add(values[i].X);
            }
        }

        private struct CollectMarkersJob : IJobChunk
        {
            public static ConcurrentBag<int> Seen;
            public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
            {
                var values = chunk.GetComponentDataSpan<ProbeMarker>();
                int start = 0;
                while (mask.TryGetNextRange(ref start, out int rangeStart, out int rangeEnd))
                    for (int i = rangeStart; i < rangeEnd; i++) Seen.Add(values[i].X);
            }
        }

        private static int[] RunPositions(World world, QueryBuilder query, bool runSynchronously = false)
        {
            CollectPositionsJob.Seen = new ConcurrentBag<int>();
            var job = new CollectPositionsJob();
            if (runSynchronously) job.Run(query, world);
            else job.Schedule(query, world).Complete();
            return CollectPositionsJob.Seen.OrderBy(x => x).ToArray();
        }

        private static int[] RunMarkers(World world, QueryBuilder query, bool runSynchronously = false)
        {
            CollectMarkersJob.Seen = new ConcurrentBag<int>();
            var job = new CollectMarkersJob();
            if (runSynchronously) job.Run(query, world);
            else job.Schedule(query, world).Complete();
            return CollectMarkersJob.Seen.OrderBy(x => x).ToArray();
        }

        [Fact]
        public void DisabledAndEnabledFiltersScheduleAndRunWithMask()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ScheduledDisabledFilter");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entities = new Entity[8];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = em.NewEntity(typeof(ProbePosition), typeof(ProbeGate));
                em.Set(entities[i], new ProbePosition { X = i });
            }
            foreach (int index in new[] { 1, 3, 7 }) em.SetComponentEnabled<ProbeGate>(entities[index], false);
            var disabled = new QueryBuilder().WithAll<ProbePosition>().WithDisabled<ProbeGate>();
            var enabled = new QueryBuilder().WithAll<ProbePosition>().WithEnabled<ProbeGate>();
            Assert.Equal(new[] { 1, 3, 7 }, RunPositions(world, disabled));
            Assert.Equal(new[] { 0, 2, 4, 5, 6 }, RunPositions(world, enabled));
            Assert.Equal(new[] { 1, 3, 7 }, RunPositions(world, disabled, runSynchronously: true));
            em.SetComponentEnabled<ProbeGate>(entities[0], false);
            em.SetComponentEnabled<ProbeGate>(entities[7], true);
            Assert.Equal(new[] { 0, 1, 3 }, RunPositions(world, disabled));
            Assert.Equal(new[] { 2, 4, 5, 6, 7 }, RunPositions(world, enabled));
        }

        [Fact]
        public void AddedAndRemovedFiltersUseScheduleTimeEventsAndClear()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ScheduledEventFilters");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entities = new Entity[3];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = em.NewEntity(typeof(ProbeMarker), typeof(ProbePosition));
                em.Set(entities[i], new ProbeMarker { X = i });
                em.Set(entities[i], new ProbePosition { X = i });
            }
            em.ClearAllChangedBitMasks();
            var added = new QueryBuilder().WithAll<ProbeMarker>().WithAdded<ProbePosition>();
            var removed = new QueryBuilder().WithAll<ProbeMarker>().WithRemoved<ProbePosition>();
            Assert.Empty(RunMarkers(world, added));
            Assert.Empty(RunMarkers(world, removed));

            em.RemoveComponent<ProbePosition>(entities[1]);
            Assert.Equal(new[] { 1 }, RunMarkers(world, removed));
            Assert.Equal(new[] { 1 }, RunMarkers(world, removed, runSynchronously: true));
            Assert.Empty(RunMarkers(world, added));
            var fresh = em.NewEntity(typeof(ProbeMarker), typeof(ProbePosition));
            em.Set(fresh, new ProbeMarker { X = 9 });
            Assert.Equal(new[] { 9 }, RunMarkers(world, added));
            em.ClearAllChangedBitMasks();
            Assert.Empty(RunMarkers(world, added));
            Assert.Empty(RunMarkers(world, removed));
        }

        [Fact]
        public void ScheduledFiltersIntersectAndDoNotMixCaches()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("ScheduledStructuralIntersection");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entities = new Entity[6];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = em.NewEntity(typeof(ProbeMarker), typeof(ProbePosition), typeof(ProbeGate));
                em.Set(entities[i], new ProbeMarker { X = i });
                em.Set(entities[i], new ProbePosition { X = i });
            }
            em.ClearAllChangedBitMasks();
            foreach (int index in new[] { 1, 3, 4 }) em.SetComponentEnabled<ProbeGate>(entities[index], false);
            foreach (int index in new[] { 2, 3, 5 })
            {
                em.RemoveComponent<ProbePosition>(entities[index]);
                em.AddComponent(entities[index], new ProbePosition { X = index });
            }
            em.RemoveComponent<ProbePosition>(entities[4]);
            var combined = new QueryBuilder().WithAll<ProbeMarker>().WithAdded<ProbePosition>().WithDisabled<ProbeGate>();
            Assert.Equal(new[] { 3 }, RunMarkers(world, combined));
            Assert.Equal(new[] { 3 }, RunMarkers(world, combined));
            var disabledOnly = new QueryBuilder().WithAll<ProbeMarker>().WithDisabled<ProbeGate>();
            Assert.Equal(new[] { 1, 3, 4 }, RunMarkers(world, disabledOnly));
            var removedOnly = new QueryBuilder().WithAll<ProbeMarker>().WithRemoved<ProbePosition>();
            Assert.Equal(new[] { 4 }, RunMarkers(world, removedOnly));
            Assert.Empty(RunMarkers(world, new QueryBuilder().WithAll<ProbeMarker>()
                .WithRemoved<ProbePosition>().WithAdded<ProbePosition>()));
        }

        [Fact]
        public void NativeRawChunksReceiveSubmissionTimeStructuralMasksAndRebuildOnChange()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            using var world = new World("NativeRawStructuralChunks");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entities = new Entity[6];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = em.NewEntity(typeof(ProbeMarker), typeof(ProbePosition), typeof(ProbeGate));
                em.Set(entities[i], new ProbeMarker { X = i });
                em.Set(entities[i], new ProbePosition { X = i });
            }
            em.ClearAllChangedBitMasks();
            foreach (int index in new[] { 1, 3, 4 }) em.SetComponentEnabled<ProbeGate>(entities[index], false);
            foreach (int index in new[] { 2, 3, 5 })
            {
                em.RemoveComponent<ProbePosition>(entities[index]);
                em.AddComponent(entities[index], new ProbePosition { X = index });
            }
            em.RemoveComponent<ProbePosition>(entities[4]);
            var disabled = new QueryBuilder().WithAll<ProbeMarker>().WithDisabled<ProbeGate>();
            var added = new QueryBuilder().WithAll<ProbeMarker>().WithAdded<ProbePosition>();
            var removed = new QueryBuilder().WithAll<ProbeMarker>().WithRemoved<ProbePosition>();
            var combined = new QueryBuilder().WithAll<ProbeMarker>().WithAdded<ProbePosition>().WithDisabled<ProbeGate>();
            Assert.Equal(new[] { 1, 3, 4 }, RunRawChunk(world, disabled));
            Assert.Equal(new[] { 2, 3, 5 }, RunRawChunk(world, added));
            Assert.Equal(new[] { 4 }, RunRawChunk(world, removed));
            Assert.Equal(new[] { 3 }, RunRawChunk(world, combined));
            em.SetComponentEnabled<ProbeGate>(entities[3], true);
            em.SetComponentEnabled<ProbeGate>(entities[5], false);
            Assert.Equal(new[] { 1, 4, 5 }, RunRawChunk(world, disabled));
            em.ClearAllChangedBitMasks();
            Assert.Empty(RunRawChunk(world, added));
            Assert.Empty(RunRawChunk(world, removed));
        }

        [Fact]
        public void NativeRawEntityBatchUsesTheSamePrecomputedStructuralMasks()
        {
            TestBackend.EnsureInitialized();
            if (!TestBackend.IsNative) return;
            using var world = new World("NativeRawStructuralEntityBatch");
            World.DefaultWorld = world;
            var em = world.EntityManager;
            var entities = new Entity[5];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = em.NewEntity(typeof(ProbeMarker), typeof(ProbeGate));
                em.Set(entities[i], new ProbeMarker { X = i });
            }
            em.ClearAllChangedBitMasks();
            foreach (int index in new[] { 1, 4 }) em.SetComponentEnabled<ProbeGate>(entities[index], false);
            var disabled = new QueryBuilder().WithAll<ProbeMarker>().WithDisabled<ProbeGate>();
            Assert.Equal(new[] { 1, 4 }, RunRawEntityRange(world, disabled));
            em.SetComponentEnabled<ProbeGate>(entities[1], true);
            em.SetComponentEnabled<ProbeGate>(entities[2], false);
            Assert.Equal(new[] { 2, 4 }, RunRawEntityRange(world, disabled));
            em.RemoveComponent<ProbeMarker>(entities[0]);
            em.AddComponent(entities[0], new ProbeMarker { X = 9 });
            em.SetComponentEnabled<ProbeGate>(entities[0], false);
            Assert.Equal(new[] { 9 }, RunRawEntityRange(world,
                new QueryBuilder().WithAll<ProbeMarker>().WithAdded<ProbeMarker>().WithDisabled<ProbeGate>()));
        }
    }
}
