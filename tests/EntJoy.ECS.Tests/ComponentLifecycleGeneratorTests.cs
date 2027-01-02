using System;
using System.IO;
using System.Linq;
using EntJoy.ECS;
using EntJoy.ECS.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public struct GeneratedLifecycleResource : IDisposable, ICopyable<GeneratedLifecycleResource>, IComponentSnapshot<GeneratedLifecycleResource>
    {
        public static int Copies;
        public static int Disposals;
        public static bool ThrowOnDispose;
        public static bool ThrowOnCopy;

        public int Handle;
        public int Value;

        public static void Reset()
        {
            Copies = 0;
            Disposals = 0;
            ThrowOnDispose = false;
            ThrowOnCopy = false;
        }

        public void OnCopy(in GeneratedLifecycleResource src, ref GeneratedLifecycleResource dst)
        {
            Copies++;
            dst = src;
            if (!ThrowOnCopy) return;
            ThrowOnCopy = false;
            throw new InvalidOperationException("Simulated resource copy failure.");
        }

        public void Dispose()
        {
            Disposals++;
            if (!ThrowOnDispose) return;
            ThrowOnDispose = false;
            throw new InvalidOperationException("Simulated resource disposal failure.");
        }

        public void WriteSnapshot(BinaryWriter writer)
        {
            writer.Write(Handle);
            writer.Write(Value);
        }

        public void ReadSnapshot(BinaryReader reader)
        {
            Handle = reader.ReadInt32();
            Value = reader.ReadInt32();
        }
    }

    [ECSComponentLifecycle]
    public partial struct GeneratedLifecycleComponent : IComponentData
    {
        public int Plain;
        public GeneratedLifecycleResource Owned;
        public FixedString64 Label;
    }

    [ECSComponent, ECSComponentLifecycle]
    public partial struct GeneratedLifecycleAutoComponent
    {
        public GeneratedLifecycleResource Owned;
    }

    [ECSComponentLifecycle]
    public partial struct GeneratedLifecycleTwoResources : IComponentData
    {
        public GeneratedLifecycleResource First;
        public GeneratedLifecycleResource Second;
    }

    public struct ManualSnapshotComponent : IComponentData, IComponentSnapshot<ManualSnapshotComponent>
    {
        public int Value;

        public void WriteSnapshot(BinaryWriter writer) => writer.Write(Value);

        public void ReadSnapshot(BinaryReader reader) => Value = reader.ReadInt32();
    }

    public class ComponentLifecycleGeneratorTests
    {
        [Fact]
        public void GeneratedLifecycle_CopiesDisposesAndSnapshotsResourceFields()
        {
            GeneratedLifecycleResource.Reset();
            using (var world = new World("GeneratedLifecycle"))
            {
                var em = world.EntityManager;
                var entity = em.NewEntity(typeof(GeneratedLifecycleComponent));
                em.Set(entity, new GeneratedLifecycleComponent
                {
                    Plain = 7,
                    Owned = new GeneratedLifecycleResource { Handle = 42, Value = 9 },
                    Label = FixedString64.From("owned"),
                });
                GeneratedLifecycleResource.Reset();

                Entity clone = Assert.Single(world.CloneEntities(new[] { entity }));
                Assert.Equal(1, GeneratedLifecycleResource.Copies);
                GeneratedLifecycleComponent copy = em.GetComponent<GeneratedLifecycleComponent>(clone);
                Assert.Equal(7, copy.Plain);
                Assert.Equal(42, copy.Owned.Handle);
                Assert.Equal(9, copy.Owned.Value);
                Assert.Equal("owned", copy.Label.ToString());

                var snapshot = world.TakeSnapshot();
                using (var target = new World("GeneratedLifecycleTarget"))
                {
                    target.Restore(snapshot);
                    GeneratedLifecycleComponent restored = target.EntityManager.GetComponent<GeneratedLifecycleComponent>(entity);
                    Assert.Equal(7, restored.Plain);
                    Assert.Equal(42, restored.Owned.Handle);
                    Assert.Equal(9, restored.Owned.Value);
                    Assert.Equal("owned", restored.Label.ToString());
                }

                GeneratedLifecycleResource.Reset();
                em.DestroyEntity(entity);
                em.DestroyEntity(clone);
                Assert.Equal(2, GeneratedLifecycleResource.Disposals);
            }
            Assert.Equal(2, GeneratedLifecycleResource.Disposals);
        }

        [Fact]
        public void GeneratedLifecycle_WorksTogetherWithEcsComponentMarker()
        {
            using var world = new World("GeneratedLifecycleMarker");
            var em = world.EntityManager;
            var entity = em.NewEntity(typeof(GeneratedLifecycleAutoComponent));
            em.Set(entity, new GeneratedLifecycleAutoComponent
            {
                Owned = new GeneratedLifecycleResource { Handle = 5, Value = 11 },
            });
            Assert.Equal(5, em.GetComponent<GeneratedLifecycleAutoComponent>(entity).Owned.Handle);

            Entity clone = Assert.Single(world.CloneEntities(new[] { entity }));
            Assert.Equal(5, em.GetComponent<GeneratedLifecycleAutoComponent>(clone).Owned.Handle);
            em.DestroyEntity(entity);
            em.DestroyEntity(clone);
        }

        [Fact]
        public void GeneratedLifecycle_DisposesRemainingResourcesAfterFailure()
        {
            GeneratedLifecycleResource.Reset();
            var value = new GeneratedLifecycleTwoResources
            {
                First = new GeneratedLifecycleResource { Handle = 1 },
                Second = new GeneratedLifecycleResource { Handle = 2 },
            };
            GeneratedLifecycleResource.ThrowOnDispose = true;
            Assert.Throws<InvalidOperationException>(() => value.Dispose());
            Assert.Equal(2, GeneratedLifecycleResource.Disposals);
        }

        [Fact]
        public void GeneratedReadSnapshot_OldDisposeFailureKeepsOldValueAndDisposesCandidate()
        {
            GeneratedLifecycleResource.Reset();
            var source = new GeneratedLifecycleComponent
            {
                Plain = 7,
                Owned = new GeneratedLifecycleResource { Handle = 42, Value = 9 },
                Label = FixedString64.From("restored"),
            };
            byte[] bytes = WriteSnapshot(source);
            var target = new GeneratedLifecycleComponent
            {
                Plain = 1,
                Owned = new GeneratedLifecycleResource { Handle = 5, Value = 6 },
                Label = FixedString64.From("old"),
            };
            GeneratedLifecycleResource.ThrowOnDispose = true;
            Assert.Throws<InvalidOperationException>(() =>
                target.ReadSnapshot(new BinaryReader(new MemoryStream(bytes))));

            Assert.Equal(2, GeneratedLifecycleResource.Disposals);
            Assert.Equal(1, target.Plain);
            Assert.Equal(5, target.Owned.Handle);
            Assert.Equal(6, target.Owned.Value);
            Assert.Equal("old", target.Label.ToString());

            target.ReadSnapshot(new BinaryReader(new MemoryStream(bytes)));
            Assert.Equal(7, target.Plain);
            Assert.Equal(42, target.Owned.Handle);
            Assert.Equal(9, target.Owned.Value);
            Assert.Equal("restored", target.Label.ToString());
        }

        [Fact]
        public void GeneratedReadSnapshot_TruncatedStreamKeepsOldValueAndDisposesCandidate()
        {
            GeneratedLifecycleResource.Reset();
            var target = new GeneratedLifecycleComponent
            {
                Plain = 1,
                Owned = new GeneratedLifecycleResource { Handle = 5, Value = 6 },
                Label = FixedString64.From("old"),
            };
            Assert.ThrowsAny<Exception>(() =>
                target.ReadSnapshot(new BinaryReader(new MemoryStream(new byte[] { 0x01 }))));

            Assert.Equal(1, GeneratedLifecycleResource.Disposals);
            Assert.Equal(1, target.Plain);
            Assert.Equal(5, target.Owned.Handle);
            Assert.Equal(6, target.Owned.Value);
            Assert.Equal("old", target.Label.ToString());
        }

        private static byte[] WriteSnapshot(GeneratedLifecycleComponent source)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                source.WriteSnapshot(writer);
            return stream.ToArray();
        }

        [Fact]
        public void GeneratedLifecycle_ClearsAllResourceFieldsBeforeCopying()
        {
            GeneratedLifecycleResource.Reset();
            var source = new GeneratedLifecycleTwoResources
            {
                First = new GeneratedLifecycleResource { Handle = 1 },
                Second = new GeneratedLifecycleResource { Handle = 2 },
            };
            var destination = default(GeneratedLifecycleTwoResources);
            GeneratedLifecycleResource.ThrowOnCopy = true;
            Assert.Throws<InvalidOperationException>(() => destination.OnCopy(in source, ref destination));
            Assert.Equal(0, destination.Second.Handle);
        }

        [Fact]
        public void ComponentSnapshotHook_RegistersWithoutManualCall()
        {
            using var source = new World("AutoSnapshotSource");
            var entity = source.EntityManager.NewEntity(typeof(ManualSnapshotComponent));
            source.EntityManager.Set(entity, new ManualSnapshotComponent { Value = 73 });
            var snapshot = source.TakeSnapshot();
            using var target = new World("AutoSnapshotTarget");
            target.Restore(snapshot);
            Assert.Equal(73, target.EntityManager.GetComponent<ManualSnapshotComponent>(entity).Value);
        }

        [Fact]
        public void LifecycleGenerator_ReportsMissingResourceHooks()
        {
            const string source = @"
using System;
using EntJoy.ECS;
public struct OnlyDispose : IDisposable { public void Dispose() { } }
[ECSComponentLifecycle]
public partial struct BadLifecycle : IComponentData { public OnlyDispose Owned; }
";
            var run = Run(source);
            Assert.Null(run.Results[0].Exception);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2033");
            Assert.Empty(run.Results[0].GeneratedSources);
        }

        [Fact]
        public void LifecycleGenerator_RequiresPartialStruct()
        {
            const string source = @"
using EntJoy.ECS;
[ECSComponentLifecycle]
public struct NotPartialLifecycle : IComponentData { public int Value; }
";
            var run = Run(source);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2031");
            Assert.Empty(run.Results[0].GeneratedSources);
        }

        private static Microsoft.CodeAnalysis.GeneratorDriverRunResult Run(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "LifecycleGeneratorTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(IComponentData).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ComponentLifecycleSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);
            return driver.GetRunResult();
        }
    }
}
