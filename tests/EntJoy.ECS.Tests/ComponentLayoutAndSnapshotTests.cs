using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    [StructLayout(LayoutKind.Sequential)]
    public struct ByteFlags : IComponentData { public bool Enabled; public byte Tag; }
    public struct CharFlags : IComponentData { public bool Enabled; public char Code; public byte Tag; }
    public struct SharedFlags : ISharedComponentData { public bool Enabled; public byte Tag; }
    public struct SharedCounter : ISharedComponentData { public long Value; }
    public struct AlignedFlagEvent { public bool Enabled; public byte Tag; public char Code; }
    public struct SnapshotToggle : IComponentData, IEnableableComponent { public int Value; }

    /// <summary>拥有资源的组件：快照只写逻辑值，不写宿主指针。</summary>
    public struct SnapshotOwned : IComponentData, IDisposable, ICopyable<SnapshotOwned>, IComponentSnapshot<SnapshotOwned>
    {
        public static int Copies;
        public int Value;
        public void OnCopy(in SnapshotOwned source, ref SnapshotOwned destination)
        {
            destination.Value = source.Value;
            Copies++;
        }
        public void Dispose() { }
        public void WriteSnapshot(BinaryWriter writer) => writer.Write(Value);
        public void ReadSnapshot(BinaryReader reader) => Value = reader.ReadInt32();
        public static void Register()
        {
            ComponentTypeManager.RegisterDisposable<SnapshotOwned>();
            ComponentTypeManager.RegisterCopyable<SnapshotOwned>();
            ComponentTypeManager.RegisterSnapshot<SnapshotOwned>();
        }
    }

    public class ComponentLayoutAndSnapshotTests
    {
        private struct ReferenceValue { public string Text; }

        [Fact]
        public unsafe void Snapshot_RestoresSparseIdsWithSpaceForOnlyOccupiedPages()
        {
            using var source = new World("SparseSource");
            var manager = source.EntityManager;
            var first = manager.NewEntity(Array.Empty<Type>());
            manager.NewEntity(Array.Empty<Type>());
            var snapshot = source.TakeSnapshot();
            const int firstId = 8 + 4 * sizeof(int);
            int farId = int.MaxValue - 2;
            BinaryPrimitives.WriteInt32LittleEndian(snapshot.Data.AsSpan(firstId + 3 * sizeof(int)), farId);

            using var target = new World("SparseTarget");
            var restored = target.EntityManager;
            restored.NewEntity(Array.Empty<Type>());
            var stale = restored.NewEntity(Array.Empty<Type>());
            target.Restore(snapshot);
            Assert.Equal(farId + 1, restored.LocateCapacity);
            Assert.Equal(2, restored.LocatePageCount);
            Assert.Equal(0, restored.VerifyLocateTable(out int count));
            Assert.Equal(2, count);
            var lookup = restored.CreateNativeEntityLookup();
            Assert.True(lookup.IsAllocated(first.Id));
            Assert.True(lookup.IsAllocated(farId));
            Assert.False(lookup.IsAllocated(farId / 2));
            Assert.Equal(-1, lookup.Locate[farId / 2].SlotInChunk);
            Assert.True(lookup.TryGet(farId, out _, out _, out int farVersion));
            var far = new Entity { Id = farId, Version = farVersion };
            restored.AddComponent(far, new ByteFlags { Tag = 42 });
            var componentLookup = restored.CreateNativeLookup<ByteFlags>(restored.GetEntityInfoRef(farId).Archetype);
            Assert.True(componentLookup.TryResolveValidated(farId, farVersion, out var value));
            Assert.Equal(42, value->Tag);
            Assert.False(componentLookup.TryResolve(first.Id, out _));
            Assert.False(componentLookup.TryResolve(farId / 2, out _));
            Assert.False(restored.IsRelationshipTargetAlive(RelationSlot.From(new Entity { Id = farId / 2 })));
            Assert.Equal(farId + 1, restored.NewEntity(Array.Empty<Type>()).Id);
            restored.RelationshipFailureInjector = stage =>
            {
                if (stage == "clone-before-publish") throw new OutOfMemoryException();
            };
            Assert.Throws<OutOfMemoryException>(() => restored.CloneEntities(new[] { first }));
            restored.RelationshipFailureInjector = null;
            var filled = restored.NewEntity(Array.Empty<Type>());
            Assert.Equal(stale.Id, filled.Id);
            Assert.NotEqual(stale.Version, filled.Version);
            Assert.False(restored.IsRelationshipTargetAlive(RelationSlot.From(stale)));
            var cloned = Assert.Single(restored.CloneEntities(new[] { first }));
            Assert.Equal(filled.Id + 1, cloned.Id);
            Assert.Equal(0, restored.VerifyLocateTable(out count));
            Assert.Equal(5, count);
            using var empty = new World("EmptySource");
            target.Restore(empty.TakeSnapshot());
            Assert.Equal(0, restored.LocatePageCount);
            var reset = restored.NewEntity(Array.Empty<Type>());
            Assert.Equal(first.Id, reset.Id);
            Assert.NotEqual(first.Version, reset.Version);
            Assert.False(restored.IsRelationshipTargetAlive(RelationSlot.From(first)));
        }

        [Fact]
        public void Snapshot_RejectsAnUnrepresentableIdBeforePublication()
        {
            using var world = new World("OutOfRangeSnapshot");
            var em = world.EntityManager;
            var entity = em.NewEntity(Array.Empty<Type>());
            var snapshot = world.TakeSnapshot();
            const int idOffset = 8 + 4 * sizeof(int);
            BinaryPrimitives.WriteInt32LittleEndian(snapshot.Data.AsSpan(idOffset), int.MaxValue);
            Assert.Throws<InvalidDataException>(() => world.Restore(snapshot));
            Assert.True(em.CreateNativeEntityLookup().IsAllocated(entity.Id));
        }

        public struct HookedShared : ISharedComponentData, IComponentSnapshot<HookedShared>
        {
            public int Value;
            public void WriteSnapshot(BinaryWriter writer) => writer.Write($"value={Value}");
            public void ReadSnapshot(BinaryReader reader) => Value = int.Parse(reader.ReadString().AsSpan(6));
        }

        public struct OptionalSnapshotShared : ISharedComponentData, IComponentSnapshot<OptionalSnapshotShared>
        {
            public int Value;
            public override int GetHashCode() => 0;

            public void WriteSnapshot(BinaryWriter writer)
            {
                writer.Write(Value != 0);
                if (Value != 0) writer.Write(Value);
            }

            public void ReadSnapshot(BinaryReader reader)
            {
                if (reader.ReadBoolean()) Value = reader.ReadInt32();
            }
        }

        [Fact]
        public void Snapshot_SharedHookRestoresDistinctValuesWithTheSameHash()
        {
            ComponentTypeManager.RegisterSnapshot<OptionalSnapshotShared>();
            using var source = new World("OptionalSharedSnapshot");
            ComponentType[] types = { typeof(Position), typeof(Material), typeof(OptionalSnapshotShared) };
            var em = source.EntityManager;
            var present = em.NewEntity(types, (typeof(Material), (object)new Material(1)),
                (typeof(OptionalSnapshotShared), (object)new OptionalSnapshotShared { Value = 42 }));
            var absent = em.NewEntity(types, (typeof(Material), (object)new Material(1)),
                (typeof(OptionalSnapshotShared), (object)default(OptionalSnapshotShared)));

            using var target = new World("OptionalSharedRestored");
            target.Restore(source.TakeSnapshot());
            Assert.Equal(42, target.EntityManager.GetSharedComponent<OptionalSnapshotShared>(present).Value);
            Assert.Equal(0, target.EntityManager.GetSharedComponent<OptionalSnapshotShared>(absent).Value);
        }

        [Fact]
        public void Snapshot_RemapsEnableableRowsAfterSharedChunkRegrouping()
        {
            int originalCapacity = Archetype.ChunkCapacityOverride;
            Archetype.ChunkCapacityOverride = 64;
            try
            {
                using var source = new World("SharedEnableableSource");
                var em = source.EntityManager;
                ComponentType[] types = { typeof(SnapshotToggle), typeof(Material) };
                Entity Create(int label) => em.NewEntity(types, (typeof(Material), (object)new Material(label)));
                var first = Create(1);
                var deleted = Create(1);
                for (int i = 2; i < 64; i++) Create(1);
                var disabled = Create(2);
                var last = Create(1);
                em.DestroyEntity(deleted);
                em.SetComponentEnabled<SnapshotToggle>(disabled, false);

                using var target = new World("SharedEnableableRestored");
                target.Restore(source.TakeSnapshot());
                Assert.True(target.EntityManager.IsComponentEnabled<SnapshotToggle>(first));
                Assert.False(target.EntityManager.IsComponentEnabled<SnapshotToggle>(disabled));
                Assert.True(target.EntityManager.IsComponentEnabled<SnapshotToggle>(last));
            }
            finally { Archetype.ChunkCapacityOverride = originalCapacity; }
        }

        [Fact]
        public void Snapshot_UsesHookEncodingForSharedValuesBeforeGroupingRows()
        {
            ComponentTypeManager.RegisterSnapshot<HookedShared>();
            using var source = new World("SharedHookSource");
            ComponentType[] types = { typeof(HookedShared) };
            var a = source.EntityManager.NewEntity(types, (typeof(HookedShared), (object)new HookedShared { Value = 42 }));
            var b = source.EntityManager.NewEntity(types, (typeof(HookedShared), (object)new HookedShared { Value = -123 }));
            using var target = new World("SharedHookRestored");
            target.Restore(source.TakeSnapshot());
            Assert.Equal(42, target.EntityManager.GetSharedComponent<HookedShared>(a).Value);
            Assert.Equal(-123, target.EntityManager.GetSharedComponent<HookedShared>(b).Value);
        }

        [Fact]
        public void Snapshot_ReadsVersionFiveSharedRowsWithARegisteredHook()
        {
            ComponentTypeManager.RegisterSnapshot<HookedShared>();
            var type = ComponentTypeManager.GetComponentType<HookedShared>();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("EJSNAP05".ToCharArray());
            writer.Write(IntPtr.Size);
            writer.Write(1); // Archetypes.
            writer.Write(1); // Columns.
            writer.Write(type.Id);
            writer.Write(type.Size);
            writer.Write(type.Type.AssemblyQualifiedName);
            writer.Write(type.Type.Module.ModuleVersionId.ToByteArray());
            writer.Write(1); // Entity rows.
            var entity = new Entity { Id = 0, Version = 1 };
            writer.Write(entity.Id);
            writer.Write(entity.Version);
            writer.Write(0); // Archetype index.
            writer.Write(314);
            writer.Write(0); // Enableable sections.
            writer.Write(0); // Managed relation groups.

            using var target = new World("VersionFiveShared");
            target.Restore(new WorldSnapshot(stream.ToArray()));
            Assert.Equal(314, target.EntityManager.GetSharedComponent<HookedShared>(entity).Value);
        }

        [Fact]
        public void Snapshot_RejectsInvalidEnableableBitmapLengthBeforePublication()
        {
            using var world = new World("InvalidBitmap");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(SnapshotToggle));
            var snapshot = world.TakeSnapshot();
            byte[] data = snapshot.Data;
            // The single bitmap contains one byte and precedes the empty relation section.
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - sizeof(int) - 1 - sizeof(int)), 0);
            em.SetComponentEnabled<SnapshotToggle>(entity, false);
            Assert.Throws<InvalidDataException>(() => world.Restore(snapshot));
            Assert.False(em.IsComponentEnabled<SnapshotToggle>(entity));
        }

        [Fact]
        public void BoolAndCharColumns_UseTheClrElementStride()
        {
            TestBackend.EnsureInitialized(2);
            Assert.Equal(Unsafe.SizeOf<ByteFlags>(), ComponentTypeManager.GetComponentType(typeof(ByteFlags)).Size);
            Assert.Equal(Unsafe.SizeOf<CharFlags>(), ComponentTypeManager.GetComponentType(typeof(CharFlags)).Size);
            using var world = new World("ClrColumns");
            var em = world.EntityManager;
            var entities = em.CreateEntities(130, typeof(ByteFlags), typeof(CharFlags));
            for (int i = 0; i < entities.Length; i++)
            {
                em.SetRaw(entities[i], typeof(ByteFlags), new ByteFlags { Enabled = true, Tag = (byte)i });
                em.SetComponent(entities[i], new CharFlags { Enabled = true, Code = '\u4e2d', Tag = (byte)i });
            }
            for (int i = 0; i < entities.Length; i++)
            {
                em.SetComponent(entities[i], new ByteFlags { Enabled = false, Tag = (byte)(i + 1) });
                Assert.Equal((byte)(i + 1), em.GetComponent<ByteFlags>(entities[i]).Tag);
                Assert.False(em.GetComponent<ByteFlags>(entities[i]).Enabled);
                Assert.Equal('\u4e2d', em.GetComponent<CharFlags>(entities[i]).Code);
                Assert.Equal((byte)i, em.GetComponent<CharFlags>(entities[i]).Tag);
            }
        }

        [Fact]
        public void ReferenceFields_AreNotRawValueComponents()
        {
            Assert.False(ComponentTypeManager.IsBlittable(typeof(ReferenceValue)));
            Assert.Throws<InvalidOperationException>(() => ComponentTypeManager.GetComponentType(typeof(ReferenceValue)));
        }

        [Fact]
        public void BoolSharedValues_UseTheSameBoxedAndTypedLayout()
        {
            using var world = new World("ClrShared");
            var types = new ComponentType[] { typeof(Position), typeof(SharedFlags) };
            world.EntityManager.NewEntity(types, (typeof(SharedFlags), (object)new SharedFlags { Enabled = true, Tag = 73 }));
            world.EntityManager.NewEntity(types, (typeof(SharedFlags), (object)new SharedFlags { Enabled = true, Tag = 74 }));
            var query = new QueryBuilder().WithAll<Position>().WithShared(new SharedFlags { Enabled = true, Tag = 74 });
            Assert.Equal(1, world.GetOrCreateEntityQuery(query).CalculateEntityCount());
            Assert.Equal(Unsafe.SizeOf<SharedFlags>(), ComponentTypeManager.GetComponentType(typeof(SharedFlags)).Size);
        }

        [Fact]
        public void ChunkLayout_AlignsEnableWordsAndIndividualSharedValues()
        {
            ComponentType[] types = { typeof(SnapshotToggle), typeof(SharedFlags), typeof(SharedCounter) };
            foreach (int capacity in new[] { 64, 65, 129 })
            {
                var meta = ChunkMetadata.Create(null, capacity, types);
                Assert.True(meta.EnableBitOffsets[0] >= meta.ComponentOffsets[0] + capacity * Unsafe.SizeOf<SnapshotToggle>());
                Assert.Equal(0, meta.EnableBitOffsets[0] % sizeof(ulong));
                Assert.True(meta.SharedValueOffsets[2] >= meta.SharedValueOffsets[1] + Unsafe.SizeOf<SharedFlags>());
                Assert.Equal(0, meta.SharedValueOffsets[2] % ManagedValueLayout.AlignmentOf<SharedCounter>());
            }
        }

        [Fact]
        public unsafe void NativeEventBuffer_UsesTheClrElementSize()
        {
            Type[] types = { typeof(byte), typeof(ByteFlags), typeof(CharFlags), typeof(AlignedFlagEvent), typeof(long) };
            var headers = ChunkJobScheduler.AllocateEventBuffers(types);
            try
            {
                for (int i = 0; i < types.Length; i++)
                {
                    Assert.Equal(ManagedValueLayout.SizeOf(types[i]), headers[i]->elementSize);
                    Assert.Equal(0, (long)headers[i]->dataPtr % ManagedValueLayout.AlignmentOf(types[i]));
                }
                *(int*)headers[0]->countPtr = 1;
                Assert.Equal(0, *(int*)headers[1]->countPtr);
            }
            finally { NativeMemory.AlignedFree(headers); }
        }

        [Fact]
        public void Snapshot_RestoresClrBytesAndEntityVersions()
        {
            using var world = new World("ClrSnapshot");
            var em = world.EntityManager;
            var previous = em.NewEntity(typeof(ByteFlags));
            em.DestroyEntity(previous);
            var current = em.NewEntity(typeof(ByteFlags));
            em.SetComponent(current, new ByteFlags { Enabled = true, Tag = 73 });
            var snapshot = world.TakeSnapshot();
            world.Restore(snapshot);
            Assert.Equal((byte)73, em.GetComponent<ByteFlags>(current).Tag);
            em.SetComponent(current, new ByteFlags { Tag = 74 });
            Assert.Equal((byte)74, em.GetComponent<ByteFlags>(current).Tag);
        }

        [Theory]
        [InlineData("legacy")]
        [InlineData("size")]
        [InlineData("truncated")]
        [InlineData("module")]
        public void RejectedSnapshot_PreservesTheExistingWorld(string corruption)
        {
            using var source = new World("SnapshotSource");
            source.EntityManager.NewEntity(typeof(ByteFlags));
            byte[] data = (byte[])source.TakeSnapshot().Data.Clone();
            if (corruption == "legacy") data = System.Text.Encoding.ASCII.GetBytes("ENTJOY\0\0\0\0\0\0\0\0");
            else if (corruption == "truncated") Array.Resize(ref data, data.Length - 1);
            else
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream);
                reader.ReadChars(8);
                reader.ReadInt32(); // Pointer width.
                reader.ReadInt32(); // Archetype count.
                reader.ReadInt32(); // Component count.
                reader.ReadInt32(); // Component ID.
                if (corruption == "size") BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan((int)stream.Position), 8);
                else { reader.ReadInt32(); reader.ReadString(); data[stream.Position] ^= 1; }
            }
            using var target = new World("SnapshotTarget");
            var entity = target.EntityManager.NewEntity(typeof(Position));
            target.EntityManager.SetComponent(entity, new Position { X = 99 });
            Assert.Throws<InvalidDataException>(() => target.Restore(new WorldSnapshot(data)));
            Assert.Equal(99f, target.EntityManager.GetComponent<Position>(entity).X);
        }

        [Fact]
        public void Snapshot_WaitsForTrackedWritersBeforeCopying()
        {
            TestBackend.EnsureInitialized(2);
            using var world = new World("SnapshotWriter");
            World.DefaultWorld = world;
            var entity = world.EntityManager.NewEntity(typeof(Position));
            HandleProbeSlowWriteJob.Started = 0;
            HandleProbeSlowWriteJob.Finished = 0;
            var handle = new HandleProbeSlowWriteJob().Schedule(new QueryBuilder().WithAll<Position>());
            try
            {
                var snapshot = world.TakeSnapshot();
                Assert.Equal(1, HandleProbeSlowWriteJob.Finished);
                world.Restore(snapshot);
                Assert.Equal(42f, world.EntityManager.GetComponent<Position>(entity).X);
            }
            finally { handle.Complete(); }
        }

        [Fact]
        public void Snapshot_RestoresEnableableState()
        {
            using var world = new World("EnableableSnapshot");
            var em = world.EntityManager;
            var enabled = em.NewEntity(typeof(SnapshotToggle));
            var disabled = em.NewEntity(typeof(SnapshotToggle));
            em.SetComponent(enabled, new SnapshotToggle { Value = 5 });
            em.SetComponent(disabled, new SnapshotToggle { Value = 6 });
            em.SetComponentEnabled<SnapshotToggle>(disabled, false);

            world.Restore(world.TakeSnapshot());

            Assert.True(em.IsComponentEnabled<SnapshotToggle>(enabled));
            Assert.False(em.IsComponentEnabled<SnapshotToggle>(disabled));
            Assert.Equal(5, em.GetComponent<SnapshotToggle>(enabled).Value);
            Assert.Equal(6, em.GetComponent<SnapshotToggle>(disabled).Value);
        }

        [Fact]
        public void Snapshot_RoundTripsOwnedResourceThroughHook()
        {
            SnapshotOwned.Register();
            SnapshotOwned.Copies = 0;
            using var source = new World("OwnedSnapshotSource");
            var entity = source.EntityManager.NewEntity(typeof(SnapshotOwned));
            source.EntityManager.SetComponent(entity, new SnapshotOwned { Value = 42 });
            var snapshot = source.TakeSnapshot();

            using var target = new World("OwnedSnapshotTarget");
            target.Restore(snapshot);

            Assert.Equal(42, target.EntityManager.GetComponent<SnapshotOwned>(entity).Value);
        }

        [Fact]
        public void Snapshot_RejectsOwnedResourceWithoutHook()
        {
            ComponentTypeManager.RegisterDisposable<NativeBufferComponent>();
            using var world = new World("ResourceSnapshot");
            world.EntityManager.NewEntity(typeof(NativeBufferComponent));
            Assert.Throws<NotSupportedException>(() => world.TakeSnapshot());
        }

        [Fact]
        public void Snapshot_RoundTripsBlittableSharedValues()
        {
            using var world = new World("SharedSnapshot");
            var types = new ComponentType[] { typeof(Position), typeof(Material) };
            var red = world.EntityManager.NewEntity(types,
                (typeof(Material), (object)new Material(1)));
            var blue = world.EntityManager.NewEntity(types,
                (typeof(Material), (object)new Material(2)));
            world.EntityManager.SetComponent(red, new Position { X = 3 });
            world.EntityManager.SetComponent(blue, new Position { X = 6 });

            var snapshot = world.TakeSnapshot();
            using var target = new World("SharedSnapshotTarget");
            target.Restore(snapshot);
            var em = target.EntityManager;

            Assert.Equal(3f, em.GetComponent<Position>(red).X);
            Assert.Equal(6f, em.GetComponent<Position>(blue).X);
            Assert.Equal(1, em.GetSharedComponent<Material>(red).Id);
            Assert.Equal(2, em.GetSharedComponent<Material>(blue).Id);
            int redCount = 0;
            foreach (var chunk in target.Query<Position>(new QueryBuilder().WithShared(new Material(1))))
                redCount += chunk.ReadOnlySpan<Position>().Length;
            Assert.Equal(1, redCount);
        }

        [Fact]
        public void Snapshot_RejectsManagedSharedComponent()
        {
            using var world = new World("ManagedSharedSnapshot");
            world.EntityManager.NewEntity(new ComponentType[] { typeof(Position), typeof(MeshAsset) },
                (typeof(MeshAsset), (object)new MeshAsset("mesh")));
            Assert.Throws<NotSupportedException>(() => world.TakeSnapshot());
        }
    }
}
