using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EntJoy.ECS;
using EntJoy.ECS.SourceGenerator;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class AuditFixEcsSourceGenTests
    {
        [Fact]
        public void ManagedListRelationshipExecuteParameterReportsEJ2026()
        {
            const string source = @"
using EntJoy.ECS;
public struct AuditPos { public int X; }
[RelationshipComponent(Multiple = true)]
public partial struct AuditListLinks : IRelationComponent { public RelationSlot Target; }
public struct BadListJob : IJobEntity
{
    public void Execute(in AuditListLinks links) { }
}";
            var result = RunGenerator(source);
            var diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "EJ2026");
            Assert.Contains("links", diagnostic.GetMessage());
            Assert.Contains("BadListJob", diagnostic.GetMessage());
            Assert.DoesNotContain(result.Results, r => r.GeneratedSources.Any(s => s.HintName.Contains("BadListJob")));
        }

        [Fact]
        public void FixedSlotMultiRelationshipExecuteParameterStillGenerates()
        {
            const string source = @"
using EntJoy.ECS;
public struct AuditPos { public int X; }
[RelationshipComponent(MaxTargets = 2)]
public partial struct AuditFixedLinks : IRelationComponent { public RelationSlot Target; }
public struct GoodFixedJob : IJobEntity
{
    public void Execute(in AuditFixedLinks links) { }
}";
            var result = RunGenerator(source);
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains(result.Results, r => r.GeneratedSources.Any(s => s.HintName.Contains("GoodFixedJob")));
        }

        [Fact]
        public void ComponentWithResourceFieldWithoutLifecycleReportsEJ2036()
        {
            const string source = @"
using System;
using EntJoy.ECS;
public struct AuditResource : IDisposable { public int Value; public void Dispose() { } }
public struct AuditLeakyComponent : IComponentData { public AuditResource Resource; }";
            var result = RunMetaGenerator(source);
            var diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "EJ2036");
            Assert.Contains("AuditLeakyComponent", diagnostic.GetMessage());
            Assert.Contains("Resource", diagnostic.GetMessage());
        }

        [Fact]
        public void ComponentImplementingDisposableIsNotReportedAsEJ2036()
        {
            const string source = @"
using System;
using EntJoy.ECS;
public struct AuditResource2 : IDisposable { public int Value; public void Dispose() { } }
public struct AuditOwnedComponent : IComponentData, IDisposable
{
    public AuditResource2 Resource;
    public void Dispose() { Resource.Dispose(); }
}";
            var result = RunMetaGenerator(source);
            Assert.DoesNotContain(result.Diagnostics, d => d.Id == "EJ2036");
        }

        private static GeneratorDriverRunResult RunGenerator(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
            string assemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
            var references = assemblies.Split(Path.PathSeparator).Where(File.Exists)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            if (!references.Any(r => r.Display == typeof(IJobEntity).Assembly.Location))
                references.Add(MetadataReference.CreateFromFile(typeof(IJobEntity).Assembly.Location));
            var compilation = CSharpCompilation.Create("AuditFixEcsSourceGen", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new IJobEntitySourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
            return driver.GetRunResult();
        }

        private static GeneratorDriverRunResult RunMetaGenerator(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
            string assemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
            var references = assemblies.Split(Path.PathSeparator).Where(File.Exists)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            if (!references.Any(r => r.Display == typeof(IJobEntity).Assembly.Location))
                references.Add(MetadataReference.CreateFromFile(typeof(IJobEntity).Assembly.Location));
            var compilation = CSharpCompilation.Create("AuditFixEcsMetaSourceGen", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ComponentMetaSourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
            return driver.GetRunResult();
        }
    }
}
