using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EntJoy.ECS.SourceGenerator;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class MultiComponentTupleGeneratorTests
    {
        [Fact]
        public void EcsLibraryReceivesGeneratedManagerAndQueryOverloadsThroughInlineBoundary()
        {
            var run = RunOnLibraryCompilation();
            var generated = Assert.Single(run.Results.SelectMany(r => r.GeneratedSources));
            Assert.Equal("EntityManager.MultiComponent.Generated.g.cs", generated.HintName);
            string text = generated.SourceText.ToString();
            for (int arity = 2; arity <= Config.MaxInlineBatchTupleArity; arity++)
            {
                string types = string.Join(", ", Enumerable.Range(0, arity).Select(i => $"T{i}"));
                string tuple = "(" + types + ")";
                Assert.Contains($"public {tuple} Get<{types}>(Entity entity)", text);
                Assert.Contains($"public void Set<{types}>(Entity entity, {ParameterValues(arity)})", text);
                Assert.Contains($"public void Set<{types}>(Entity entity, {tuple} values)", text);
                Assert.Contains($"public bool TryGet<{types}>(Entity entity, {OutValues(arity)})", text);
                Assert.Contains($"public bool TryGet<{types}>(Entity entity, out {tuple} value)", text);
                Assert.Contains($"public NativeArray<{tuple}> ToComponentTupleArray<{types}>(Allocator allocator = Allocator.Persistent)", text);
                Assert.Contains($"public int SetComponents<{types}>(ReadOnlySpan<{tuple}> values)", text);
            }
            Assert.Contains("values.Item7, values.Rest.Item1", text);
            Assert.Contains("values.Rest.Item3", text);
            Assert.Contains("values.Rest.Rest.Item2", text);
            Assert.DoesNotContain("Get<T0, T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11, T12, T13, T14, T15, T16>(Entity entity)", text);
            Assert.Contains("SetMultiComponentValues(entity, (t0,", text);
            Assert.Contains("GetMultiComponentTuple<(T0, T1), MultiComponentAccessor2<T0, T1>.Reader>", text);
            Assert.Contains("TryGetMultiComponentTuple<(T0, T1), MultiComponentAccessor2<T0, T1>.Reader>", text);
            Assert.Contains("SetComponentsCore(values, new MultiComponentAccessor2<T0, T1>.Writer(), MultiComponentAccessor2<T0, T1>.Types)", text);
            Assert.Contains("MultiComponentAccessor2<T0, T1>.Types", text);
            Assert.Contains("ToComponentTupleArrayCore<(T0, T1), MultiComponentTupleReader2<T0, T1>>", text);
            Assert.DoesNotContain("SetComponentsHeterogeneous<", text);
            Assert.DoesNotContain("ReadExisting", text);
            Assert.DoesNotContain("TryGetComponentTypeIndex<T0>(chunk.Archetype", text);
            Assert.DoesNotContain("Span<ulong> stackScratch", text);
            Assert.DoesNotContain("BeginStructuralMutation", text);
            Assert.DoesNotContain("SetStorageRaw(info.ChunkIndex", text);
            Assert.DoesNotContain("Get<T0>(Entity entity)", text);
            Assert.Equal(Config.MaxInlineBatchTupleArity - 1, Regex.Matches(text, @"public \(T0[^)]*\) Get<").Count);
        }

        [Fact]
        public void ConsumerCompilationDoesNotRedefineEntityManagerPartials()
        {
            var tree = CSharpSyntaxTree.ParseText("using EntJoy.ECS; public class Consumer { }",
                new CSharpParseOptions(LanguageVersion.Preview));
            var references = ReferencePaths().Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            references.Add(MetadataReference.CreateFromFile(typeof(EntityManager).Assembly.Location));
            var compilation = CSharpCompilation.Create("Consumer", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            Assert.Empty(RunGenerator(new InternalMultiComponentTupleSourceGenerator(), compilation)
                .Results.SelectMany(r => r.GeneratedSources));
            Assert.Empty(RunGenerator(new ExternalMultiComponentTupleSourceGenerator(), compilation)
                .Results.SelectMany(r => r.GeneratedSources));
        }

        [Fact]
        public void ExternalGeneratorSkipsItsOwnEcsLibraryEvenWithHighArityCalls()
        {
            string typeList = string.Join(", ", Enumerable.Range(0, Config.MaxInlineBatchTupleArity + 1).Select(i => $"OwnT{i}"));
            string source = $@"
namespace EntJoy.ECS
{{
    public struct Entity {{ }}
    public unsafe partial class EntityManager
    {{
        public void M(EntityManager em, Entity entity) => em.Get<{typeList}>(entity);
    }}
}}";
            var compilation = CSharpCompilation.Create("EntJoy.ECS",
                new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)) },
                ReferencePaths().Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            Assert.Empty(RunGenerator(new ExternalMultiComponentTupleSourceGenerator(), compilation)
                .Results.SelectMany(r => r.GeneratedSources));
            var library = RunGenerator(new InternalMultiComponentTupleSourceGenerator(), compilation);
            Assert.Single(library.Results.SelectMany(r => r.GeneratedSources));
        }

        [Fact]
        public void ConsumerUsesAboveInlineBoundaryGenerateCompilableManagerAndQueryExtensions()
        {
            const int arity = Config.MaxInlineBatchTupleArity + 1;
            string typeList = string.Join(", ", Enumerable.Range(0, arity).Select(i => $"BatchH{i}"));
            string declarations = string.Join(" ", Enumerable.Range(0, arity).Select(i => $"public struct BatchH{i} {{ public int X; }}"));
            string source = $@"
using System;
using EntJoy.Collections;
using EntJoy.ECS;
{declarations}
public static class BatchConsumer
{{
    public static ({typeList}) Read(EntityManager em, Entity entity)
        => em.Get<{typeList}>(entity);
    public static void Write(EntityManager em, Entity entity, ({typeList}) values)
        => em.Set<{typeList}>(entity, values);
    public static NativeArray<({typeList})> ReadQuery(EntityQuery query)
        => query.ToComponentTupleArray<{typeList}>(Allocator.Persistent);
    public static int WriteQuery(EntityQuery query, ReadOnlySpan<({typeList})> values)
        => query.SetComponents<{typeList}>(values);
}}";
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
            var references = ReferencePaths().Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            references.Add(MetadataReference.CreateFromFile(typeof(EntityManager).Assembly.Location));
            var compilation = CSharpCompilation.Create("HighArityConsumer", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ExternalMultiComponentTupleSourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
            var generated = Assert.Single(driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources));
            Assert.Equal($"MultiComponentAndQueryBatch_{arity}.g.cs", generated.HintName);
            string text = generated.SourceText.ToString();
            Assert.Contains($"internal static class EntityManagerMultiComponentExtensions{arity}", text);
            Assert.Contains($"internal static class EntityQueryBatchExtensions{arity}", text);
            Assert.Contains("ToComponentTupleArray<T0, T1,", text);
            Assert.Contains("SetComponents<T0, T1,", text);
            Assert.Contains("(this EntityQuery query", text);
            Assert.DoesNotContain(generatorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        }

        private static GeneratorDriverRunResult RunOnLibraryCompilation()
        {
            var tree = CSharpSyntaxTree.ParseText(
                "namespace EntJoy.ECS { public unsafe partial class EntityManager { } }",
                new CSharpParseOptions(LanguageVersion.Preview));
            var compilation = CSharpCompilation.Create("EntJoy.ECS", new[] { tree },
                ReferencePaths().Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new InternalMultiComponentTupleSourceGenerator().AsSourceGenerator() },
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
            driver = driver.RunGenerators(compilation);
            return driver.GetRunResult();
        }

        private static GeneratorDriverRunResult RunGenerator(IIncrementalGenerator generator, CSharpCompilation compilation)
        {
            var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { generator.AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);
            return driver.GetRunResult();
        }

        private static string[] ReferencePaths()
            => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator).Where(File.Exists).ToArray();

        private static string ParameterValues(int arity)
            => string.Join(", ", Enumerable.Range(0, arity).Select(i => $"T{i} t{i}"));

        private static string OutValues(int arity)
            => string.Join(", ", Enumerable.Range(0, arity).Select(i => $"out T{i} t{i}"));
    }
}
