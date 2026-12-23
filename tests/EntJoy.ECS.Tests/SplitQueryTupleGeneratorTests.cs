using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EntJoy.ECS.SourceGenerator;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class SplitQueryTupleGeneratorTests
    {
        private const int HighArity = Config.MaxInlineQueryBuilderArity + 1;

        [Fact]
        public void QueryTupleInternalAndExternalGeneratorsHaveSeparateOwnership()
        {
            var library = CreateLibraryCompilation("public class World { }");
            var internalSources = RunGenerator(new InternalQueryTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources).ToArray();
            Assert.Equal(Config.MaxInlineQueryBuilderArity, internalSources.Length);
            Assert.Contains(internalSources, s => s.HintName == "QueryTuple_1.g.cs" &&
                s.SourceText.ToString().Contains("public ref struct QueryEnumerable<T0>"));
            Assert.Contains(internalSources, s => s.HintName == "QueryTuple_16.g.cs");
            Assert.Empty(RunGenerator(new ExternalQueryTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources));

            string types = TypeList(HighArity);
            string consumerSource = $@"
using EntJoy.ECS;
{DeclareTypes(HighArity)}
public static class HighQueryConsumer
{{
    public static void Run(World world) {{ var selection = world.Query<{types}>(); }}
}}";
            var consumer = CreateConsumerCompilation(consumerSource);
            Assert.Empty(RunGenerator(new InternalQueryTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources));
            var externalSources = RunGenerator(new ExternalQueryTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources).ToArray();
            var source = Assert.Single(externalSources);
            Assert.Equal($"QueryTuple_{HighArity}.g.cs", source.HintName);
            string text = source.SourceText.ToString();
            Assert.Contains($"internal ref struct QueryEnumerable<T0, T1,", text);
            Assert.Contains($"internal readonly struct QuerySelection<T0, T1,", text);
            Assert.Contains($"internal static class QueryTupleWorldExtensions{HighArity}", text);
            CompileConsumer(consumer, new IIncrementalGenerator[]
            {
                new ExternalQueryTupleSourceGenerator(),
                new ExternalChunkQueryTupleSourceGenerator(),
            });
        }

        [Fact]
        public void ChunkQueryTupleInternalAndExternalGeneratorsHaveSeparateOwnership()
        {
            var library = CreateLibraryCompilation("public class World { }");
            var internalSources = RunGenerator(new InternalChunkQueryTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources).ToArray();
            Assert.Equal(Config.MaxInlineQueryBuilderArity - 2, internalSources.Length);
            var first = Assert.Single(internalSources, s => s.HintName == "ChunkQueryTuple_3.g.cs");
            Assert.Contains("public unsafe ref struct ChunkEnumerable<T0, T1, T2>", first.SourceText.ToString());
            Assert.Contains(internalSources, s => s.HintName == "ChunkQueryTuple_16.g.cs");
            Assert.Empty(RunGenerator(new ExternalChunkQueryTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources));

            string types = TypeList(HighArity);
            string consumerSource = $@"
using EntJoy.ECS;
{DeclareTypes(HighArity)}
public static class HighChunkConsumer
{{
    public static void Run(World world) {{ var query = world.QueryChunks<{types}>(); }}
}}";
            var consumer = CreateConsumerCompilation(consumerSource);
            Assert.Empty(RunGenerator(new InternalChunkQueryTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources));
            var source = Assert.Single(RunGenerator(new ExternalChunkQueryTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources));
            Assert.Equal($"ChunkQueryTuple_{HighArity}.g.cs", source.HintName);
            string text = source.SourceText.ToString();
            Assert.Contains($"internal unsafe ref struct ChunkEnumerable<T0, T1,", text);
            Assert.Contains($"internal interface IEntityForEach<T0, T1,", text);
            Assert.Contains($"internal static class ChunkQueryTupleWorldExtensions{HighArity}", text);
            CompileConsumer(consumer, new IIncrementalGenerator[] { new ExternalChunkQueryTupleSourceGenerator() });
            var present = EntJoy.ECS.OptionalSpan<int>.Some(new ReadOnlySpan<int>(new[] { 3, 4 }));
            Assert.True(present.HasValue);
            Assert.Equal(new[] { 3, 4 }, present.Span.ToArray());
            Assert.False(EntJoy.ECS.OptionalSpan<int>.None.HasValue);
        }

        [Fact]
        public void QueryBuilderTupleInternalAndExternalGeneratorsHaveSeparateOwnership()
        {
            var library = CreateLibraryCompilation("public partial struct QueryBuilder { }");
            var internalSources = RunGenerator(new InternalQueryBuilderTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources).ToArray();
            Assert.Equal(Config.MaxInlineQueryBuilderArity - Config.MinTupleArity + 1, internalSources.Length);
            var first = Assert.Single(internalSources, s => s.HintName == "QueryBuilderWithAllInstance_3.g.cs");
            Assert.Contains("public partial struct QueryBuilder", first.SourceText.ToString());
            Assert.Contains("public QueryBuilder WithAll<T0, T1, T2>()", first.SourceText.ToString());
            Assert.Contains(internalSources, s => s.HintName == "QueryBuilderWithAllInstance_16.g.cs");
            Assert.Empty(RunGenerator(new ExternalQueryBuilderTupleSourceGenerator(), library)
                .Results.SelectMany(r => r.GeneratedSources));

            string types = TypeList(HighArity);
            string consumerSource = $@"
using EntJoy.ECS;
{DeclareTypes(HighArity)}
public static class HighBuilderConsumer
{{
    public static void Run()
    {{
        var builder = new QueryBuilder();
        builder.WithAll<{types}>();
    }}
}}";
            var consumer = CreateConsumerCompilation(consumerSource);
            Assert.Empty(RunGenerator(new InternalQueryBuilderTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources));
            var source = Assert.Single(RunGenerator(new ExternalQueryBuilderTupleSourceGenerator(), consumer)
                .Results.SelectMany(r => r.GeneratedSources));
            Assert.Equal($"QueryBuilderWithAll_{HighArity}.g.cs", source.HintName);
            string text = source.SourceText.ToString();
            Assert.Contains($"internal static class QueryBuilderWithAllExtensions{HighArity}", text);
            Assert.Contains("public static QueryBuilder WithAll<T0, T1,", text);
            Assert.Contains("this ref QueryBuilder builder", text);
            CompileConsumer(consumer, new IIncrementalGenerator[] { new ExternalQueryBuilderTupleSourceGenerator() });
        }

        private static CSharpCompilation CreateLibraryCompilation(string declaration)
        {
            var tree = CSharpSyntaxTree.ParseText(
                "namespace EntJoy.ECS { " + declaration + " }",
                new CSharpParseOptions(LanguageVersion.Preview));
            return CSharpCompilation.Create("EntJoy.ECS", new[] { tree },
                ReferencePaths().Where(path => !Path.GetFileName(path).StartsWith("EntJoy.", StringComparison.OrdinalIgnoreCase))
                    .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        }

        private static CSharpCompilation CreateConsumerCompilation(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
            var references = ReferencePaths().Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            references.Add(MetadataReference.CreateFromFile(typeof(EntityManager).Assembly.Location));
            return CSharpCompilation.Create("QueryTupleConsumer", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        }

        private static void CompileConsumer(CSharpCompilation compilation, IIncrementalGenerator[] generators)
        {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                generators.Select(generator => generator.AsSourceGenerator()),
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
            Assert.DoesNotContain(generatorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        }

        private static GeneratorDriverRunResult RunGenerator(IIncrementalGenerator generator, CSharpCompilation compilation)
        {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { generator.AsSourceGenerator() },
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
            driver = driver.RunGenerators(compilation);
            return driver.GetRunResult();
        }

        private static string TypeList(int count)
            => string.Join(", ", Enumerable.Range(0, count).Select(i => $"SplitT{i}"));

        private static string DeclareTypes(int count)
            => string.Join(" ", Enumerable.Range(0, count).Select(i => $"public struct SplitT{i} {{ public int X; }}"));

        private static string[] ReferencePaths()
            => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator).Where(File.Exists).ToArray();
    }
}
