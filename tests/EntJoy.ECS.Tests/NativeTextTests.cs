using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using EntJoy.ECS;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct UnitLabel : IComponentData
    {
        public StringId Title;
        public FixedString64 DebugName;
        public FixedString128 Description;
    }

    public class NativeTextTests
    {
        [Fact]
        public void StringId_IsFourBytesAndOrdersByValue()
        {
            Assert.Equal(4, Unsafe.SizeOf<StringId>());
            Assert.True(StringId.None.IsNone);
            var two = new StringId(2);
            var three = new StringId(3);
            Assert.Equal(two, new StringId(2));
            Assert.NotEqual(two, three);
            Assert.True(two < three);
            Assert.Equal(two.GetHashCode(), new StringId(2).GetHashCode());
        }

        [Fact]
        public void StringTable_InternsDeduplicatesAndKeepsWorldsIndependent()
        {
            using var first = new World("TextFirst");
            using var second = new World("TextSecond");
            StringId title = first.Strings.GetOrAdd("铁卫");
            Assert.Equal(title, first.Strings.GetOrAdd("铁卫"));
            Assert.NotEqual(StringId.None, title);
            Assert.Equal("铁卫", first.Strings.Get(title));
            Assert.Equal(1, first.Strings.Count);

            StringId otherTitle = second.Strings.GetOrAdd("弓手");
            Assert.Equal("铁卫", first.Strings.Get(title));
            Assert.Equal("弓手", second.Strings.Get(otherTitle));
            Assert.True(first.Strings.TryGetId("铁卫", out StringId lookup));
            Assert.Equal(title, lookup);
            Assert.False(first.Strings.TryGetId("弓手", out _));
            Assert.Equal(1, second.Strings.Count);

            first.Strings.GetOrAdd("只属于第一个 World");
            Assert.Equal(2, first.Strings.Count);
            Assert.Equal(1, second.Strings.Count);
        }

        [Fact]
        public void StringTable_HandlesEmptyTextAndRejectsInvalidIds()
        {
            using var world = new World("TextInvalid");
            StringId empty = world.Strings.GetOrAdd("");
            Assert.False(empty.IsNone);
            Assert.Equal("", world.Strings.Get(empty));
            Assert.Throws<ArgumentNullException>(() => world.Strings.GetOrAdd(null));
            Assert.Throws<ArgumentException>(() => world.Strings.GetOrAdd("\uD800"));
            Assert.Throws<ArgumentOutOfRangeException>(() => world.Strings.Get(StringId.None));
            Assert.Throws<ArgumentOutOfRangeException>(() => world.Strings.Get(new StringId(999)));
            Assert.False(world.Strings.TryGet(new StringId(999), out string resolved));
            Assert.Null(resolved);
        }

        [Fact]
        public void FixedString_ExposesStableInlineLayout()
        {
            Assert.Equal(64, FixedString64.Capacity);
            Assert.Equal(128, FixedString128.Capacity);
            Assert.Equal(72, Unsafe.SizeOf<FixedString64>());
            Assert.Equal(136, Unsafe.SizeOf<FixedString128>());
            Assert.Equal(0UL, (ulong)Marshal.OffsetOf(typeof(FixedString64), "Word0"));
            Assert.Equal(64UL, (ulong)Marshal.OffsetOf(typeof(FixedString64), "Length"));
            Assert.Equal(0UL, (ulong)Marshal.OffsetOf(typeof(FixedString128), "Word0"));
            Assert.Equal(128UL, (ulong)Marshal.OffsetOf(typeof(FixedString128), "Length"));
            Assert.Equal("", default(FixedString64).ToString());
            Assert.Equal("", default(FixedString128).ToString());
        }

        [Fact]
        public void FixedString_TracksUtf8BytesAndRejectsOverflowWithoutTruncation()
        {
            string exact = "a" + new string('中', 21);
            Assert.Equal(64, Encoding.UTF8.GetByteCount(exact));
            FixedString64 value = FixedString64.From(exact);
            Assert.Equal(64, value.Length);
            Assert.Equal(exact, value.ToString());
            Assert.Equal(exact, Encoding.UTF8.GetString(value.AsReadOnlySpan()));

            Assert.False(value.TrySet(exact + "x"));
            Assert.Equal(exact, value.ToString());
            Assert.Equal(64, value.Length);
            Assert.Throws<ArgumentException>(() => FixedString64.From(exact + "x"));

            string exact128 = new string('x', 128);
            FixedString128 wide = FixedString128.From(exact128);
            Assert.Equal(128, wide.Length);
            Assert.Equal(exact128, wide.ToString());
            Assert.False(wide.TrySet(exact128 + "x"));
            Assert.Equal(exact128, wide.ToString());
            Assert.Throws<ArgumentException>(() => FixedString128.From(exact128 + "x"));
            Assert.ThrowsAny<ArgumentException>(() => FixedString64.From("\uD800"));
        }

        [Fact]
        public void Label_WorksAcrossQueryCloneAndDeferredCommands()
        {
            using var world = new World("LabelComponents");
            var em = world.EntityManager;
            var label = new UnitLabel
            {
                Title = world.Strings.GetOrAdd("铁卫"),
                DebugName = FixedString64.From("IronGuard"),
                Description = FixedString128.From("守卫北境的三级重装单位"),
            };
            Entity entity = em.NewEntity(typeof(UnitLabel));
            em.Set(entity, label);

            int seen = 0;
            foreach (var chunk in world.Query<UnitLabel>())
            {
                var values = chunk.ReadOnlySpan<UnitLabel>();
                for (int i = 0; i < values.Length; i++)
                {
                    Assert.Equal(label.Title, values[i].Title);
                    Assert.Equal("IronGuard", values[i].DebugName.ToString());
                    Assert.Equal(label.Description.ToString(), values[i].Description.ToString());
                    seen++;
                }
            }
            Assert.Equal(1, seen);

            Entity clone = Assert.Single(world.CloneEntities(new[] { entity }));
            UnitLabel copied = em.GetComponent<UnitLabel>(clone);
            Assert.Equal(label.Title, copied.Title);
            Assert.Equal("IronGuard", copied.DebugName.ToString());
            Assert.Equal(label.Description.ToString(), copied.Description.ToString());

            Entity deferred = em.NewEntity(Array.Empty<Type>());
            var buffer = new DeferredCommandBuffer();
            try
            {
                buffer.AddComponent(deferred, label);
                buffer.Playback(em);
            }
            finally
            {
                buffer.Dispose();
            }
            Assert.Equal(label.Title, em.GetComponent<UnitLabel>(deferred).Title);
            Assert.Equal("IronGuard", em.GetComponent<UnitLabel>(deferred).DebugName.ToString());
        }

        [Fact]
        public void Snapshot_RestoresStringTableWithStableIdsAndRollsBackNewEntries()
        {
            using var source = new World("TextSnapshotSource");
            StringId title = source.Strings.GetOrAdd("铁卫");
            StringId orphan = source.Strings.GetOrAdd("未被组件引用");
            string longText = new('长', 40);
            var label = new UnitLabel
            {
                Title = title,
                DebugName = FixedString64.From("IronGuard"),
                Description = FixedString128.From(longText),
            };
            var entity = source.EntityManager.NewEntity(typeof(UnitLabel));
            source.EntityManager.Set(entity, label);
            var snapshot = source.TakeSnapshot();
            int tableCount = source.Strings.Count;

            source.Strings.GetOrAdd("快照之后新增");
            source.Restore(snapshot);
            Assert.Equal(tableCount, source.Strings.Count);
            Assert.False(source.Strings.TryGetId("快照之后新增", out _));
            Assert.Equal("铁卫", source.Strings.Get(title));
            Assert.Equal(orphan, source.Strings.GetOrAdd("未被组件引用"));
            Assert.Equal(longText, source.EntityManager.GetComponent<UnitLabel>(entity).Description.ToString());

            using var target = new World("TextSnapshotTarget");
            target.Strings.GetOrAdd("目标原有条目");
            target.EntityManager.NewEntity(typeof(UnitLabel));
            target.Restore(snapshot);

            Assert.Equal(tableCount, target.Strings.Count);
            Assert.False(target.Strings.TryGetId("目标原有条目", out _));
            UnitLabel restored = target.EntityManager.GetComponent<UnitLabel>(entity);
            Assert.Equal(title, restored.Title);
            Assert.Equal("铁卫", target.Strings.Get(restored.Title));
            Assert.Equal("IronGuard", restored.DebugName.ToString());
            Assert.Equal(longText, restored.Description.ToString());
            Assert.Equal("未被组件引用", target.Strings.Get(orphan));
            Assert.True(target.Strings.TryGetId("铁卫", out StringId targetTitle));
            Assert.Equal(title, targetTitle);
        }

        [Fact]
        public void DebugExport_ResolvesStringIdsAndFixedStrings()
        {
            using var world = new World("TextDebugExport");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(UnitLabel));
            em.Set(entity, new UnitLabel
            {
                Title = world.Strings.GetOrAdd("铁卫"),
                DebugName = FixedString64.From("IronGuard"),
                Description = FixedString128.From("守卫北境"),
            });

            using (JsonDocument document = JsonDocument.Parse(em.ExportDebugJson()))
            {
                var fields = document.RootElement.GetProperty("entities")[0]
                    .GetProperty("components")[0].GetProperty("fields");
                Assert.Equal("铁卫", fields.GetProperty("Title").GetString());
                Assert.Equal("IronGuard", fields.GetProperty("DebugName").GetString());
                Assert.Equal("守卫北境", fields.GetProperty("Description").GetString());
            }
            string dump = em.DumpEntity(entity);
            Assert.Contains("Title=铁卫", dump);
            Assert.Contains("DebugName=IronGuard", dump);
            Assert.Contains("Description=守卫北境", dump);

            var unresolved = em.NewEntity(typeof(UnitLabel));
            em.Set(unresolved, new UnitLabel { DebugName = FixedString64.From("NoTitle") });
            Assert.Throws<InvalidDataException>(() => em.ExportDebugJson());
            Assert.Throws<InvalidDataException>(() => em.DumpEntity(unresolved));
        }

        [Fact]
        public void QueryReadsLabelsWithoutManagedAllocations()
        {
            using var world = new World("TextAllocation");
            var em = world.EntityManager;
            StringId target = world.Strings.GetOrAdd("target");
            for (int i = 0; i < 256; i++)
            {
                var entity = em.NewEntity(typeof(UnitLabel));
                em.Set(entity, new UnitLabel
                {
                    Title = i % 2 == 0 ? target : world.Strings.GetOrAdd("other"),
                    DebugName = FixedString64.From("name"),
                });
            }
            EntityQuery query = world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<UnitLabel>());
            Assert.Equal(128, CountTitle(world, query, target));
            long before = GC.GetAllocatedBytesForCurrentThread();
            int count = 0;
            for (int pass = 0; pass < 8; pass++) count += CountTitle(world, query, target);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(1024, count);
            Assert.Equal(0, allocated);
        }

        [Fact]
        public void SnapshotStringTable_RejectsUnpairedUtf16Surrogate()
        {
            Assert.Throws<InvalidDataException>(() =>
                StringTable.FromEntries(new[] { "ok", "\uD800" }));
        }

        private static int CountTitle(World world, EntityQuery query, StringId target)
        {
            int count = 0;
            foreach (var chunk in world.QueryChunks<UnitLabel>(query))
            {
                var values = chunk.ReadOnlySpan<UnitLabel>();
                for (int i = 0; i < values.Length; i++)
                    if (values[i].Title == target) count++;
            }
            return count;
        }
    }
}
