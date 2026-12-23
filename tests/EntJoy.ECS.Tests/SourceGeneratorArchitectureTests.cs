using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class SourceGeneratorArchitectureTests
    {
        [Fact]
        public void GeneratorSourcesStayInResponsibilityDirectories()
        {
            string root = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "EntJoy.ECS.SourceGenerator");
            root = Path.GetFullPath(root);
            string[] actual = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(path => !path.StartsWith("bin/", StringComparison.Ordinal) && !path.StartsWith("obj/", StringComparison.Ordinal))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            string[] expected =
            {
                "Components/ComponentLifecycleSourceGenerator.Discovery.cs",
                "Components/ComponentLifecycleSourceGenerator.Emission.cs",
                "Components/ComponentLifecycleSourceGenerator.cs",
                "Components/ComponentMetaSourceGenerator.Discovery.cs",
                "Components/ComponentMetaSourceGenerator.Emission.cs",
                "Components/ComponentMetaSourceGenerator.FieldAnalysis.cs",
                "Components/ComponentMetaSourceGenerator.LayoutManifest.cs",
                "Components/ComponentMetaSourceGenerator.cs",
                "Components/DisposableRegistrationSourceGenerator.cs",
                "Components/ECSComponentSourceGenerator.Discovery.cs",
                "Components/ECSComponentSourceGenerator.Emission.cs",
                "Components/ECSComponentSourceGenerator.cs",
                "Components/RelationshipSlotSourceGenerator.cs",
                "Core/ArityScan.cs",
                "Core/Config.cs",
                "Core/ECSSourceGenerator.cs",
                "Core/GeneratedCode.cs",
                "Core/GeneratorTypeFacts.cs",
                "Core/TupleQuerySyntax.cs",
                "Jobs/IJobEntitySourceGenerator.Discovery.cs",
                "Jobs/IJobEntitySourceGenerator.Emission.cs",
                "Jobs/IJobEntitySourceGenerator.InlineBodyRewriter.cs",
                "Jobs/IJobEntitySourceGenerator.Overloads.cs",
                "Jobs/IJobEntitySourceGenerator.Validation.cs",
                "Jobs/IJobEntitySourceGenerator.cs",
                "Jobs/JobQueryFilters.cs",
                "QueryTuples/ChunkQueryTupleTemplates.cs",
                "QueryTuples/ExternalChunkQueryTupleSourceGenerator.cs",
                "QueryTuples/ExternalQueryBuilderTupleSourceGenerator.cs",
                "QueryTuples/ExternalQueryTupleSourceGenerator.cs",
                "QueryTuples/InternalChunkQueryTupleSourceGenerator.cs",
                "QueryTuples/InternalQueryBuilderTupleSourceGenerator.cs",
                "QueryTuples/InternalQueryTupleSourceGenerator.cs",
                "QueryTuples/QueryBuilderTupleTemplates.cs",
                "QueryTuples/QueryTupleTemplates.cs",
                "Systems/ReactiveSystemSourceGenerator.Discovery.cs",
                "Systems/ReactiveSystemSourceGenerator.Emission.cs",
                "Systems/ReactiveSystemSourceGenerator.cs",
                "Systems/SystemRegistrationSourceGenerator.cs",
                "TupleBatches/ExternalMultiComponentTupleSourceGenerator.cs",
                "TupleBatches/InternalMultiComponentTupleSourceGenerator.cs",
                "TupleBatches/MultiComponentTupleTemplates.cs",
            };
            Assert.Equal(expected, actual);
            Assert.Empty(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
        }

        [Fact]
        public void CompositeEntryRegistersPairedInternalAndExternalGenerators()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "EntJoy.ECS.SourceGenerator"));
            string entry = File.ReadAllText(Path.Combine(root, "Core", "ECSSourceGenerator.cs"));
            foreach (string family in new[]
            {
                "MultiComponentTuple", "QueryTuple", "ChunkQueryTuple", "QueryBuilderTuple"
            })
            {
                Assert.Contains($"new Internal{family}SourceGenerator().Initialize(context);", entry);
                Assert.Contains($"new External{family}SourceGenerator().Initialize(context);", entry);
            }
        }

        [Fact]
        public void EcsPackageRetainsOnlySourceGeneratorTooling()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", ".."));
            string project = File.ReadAllText(Path.Combine(root, "src", "EntJoy.ECS", "EntJoy.ECS.csproj"));
            Assert.Contains(@"..\EntJoy.ECS.SourceGenerator\EntJoy.ECS.SourceGenerator.csproj", project);
            Assert.Contains(@"..\EntJoy.ECS.SourceGenerator\bin\$(Configuration)\netstandard2.0\EntJoy.ECS.SourceGenerator.dll", project);
            string solution = File.ReadAllText(Path.Combine(root, "EntJoy.sln"));
            foreach (string retired in new[] { "EntJoy.ECS.Analyzer", "EntJoy.ECS.CodeFixes", "EntJoy.ECS.Templates" })
            {
                Assert.DoesNotContain(retired, project);
                Assert.DoesNotContain(retired, solution);
            }
            Assert.False(Directory.Exists(Path.Combine(root, "src", "EntJoy.ECS.Analyzer")));
            Assert.False(Directory.Exists(Path.Combine(root, "src", "EntJoy.ECS.CodeFixes")));
            Assert.False(Directory.Exists(Path.Combine(root, "templates")));
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
