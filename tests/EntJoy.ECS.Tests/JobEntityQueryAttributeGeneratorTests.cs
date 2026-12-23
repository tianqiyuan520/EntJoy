using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EntJoy.ECS.SourceGenerator;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class JobEntityQueryAttributeGeneratorTests
    {
        [Theory]
        [InlineData("[QueryAll]", "requires at least one")]
        [InlineData("[QueryAll(typeof(Generic<>))]", "closed unmanaged")]
        [InlineData("[QueryAdded(typeof(SharedValue))]", "ordinary non-shared")]
        [InlineData("[QueryDisabled(typeof(Pos))]", "require IEnableableComponent")]
        [InlineData("[QueryAll(typeof(Pos))][QueryNone(typeof(Pos))]", "require and exclude")]
        [InlineData("[QueryRemoved(typeof(Pos))]", "require and exclude")]
        public void InvalidAttributesReportEJ2025(string attributes, string message)
        {
            string source = @"
using System;
using EntJoy.ECS;
public struct Generic<T> {}
public struct Pos { public int X; }
public struct SharedValue : ISharedComponentData {}
" + attributes + @"
public struct BadJob : IJobEntity { public void Execute(ref Pos p) {} }";
            var result = RunGenerator(source);
            var diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "EJ2025");
            Assert.Contains(message, diagnostic.GetMessage());
            Assert.DoesNotContain(result.Results, r => r.GeneratedSources.Any());
        }

        [Fact]
        public void AttributesGenerateManagedOverloadsWithoutReplacingExplicitQueryBuilder()
        {
            const string source = @"
using EntJoy.ECS;
public struct Pos { public int X; }
public struct Gate : IEnableableComponent { public int Value; }
[QueryAll(typeof(Pos))]
[QueryDisabled(typeof(Gate))]
public struct GoodJob : IJobEntity { public void Execute(ref Pos p) { p.X++; } }";
            var result = RunGenerator(source);
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            string generated = result.Results.SelectMany(r => r.GeneratedSources)
                .Single(s => s.HintName.Contains("GoodJob")).SourceText.ToString();
            Assert.Contains("public static JobHandle Schedule(this global::GoodJob job, World world = null, JobHandle dependsOn = default)", generated);
            Assert.Contains("public static JobHandle Schedule(this global::GoodJob job, QueryBuilder query", generated);
            Assert.Contains("var query = new QueryBuilder().WithAll<global::Pos>().WithDisabled<global::Gate>();", generated);
            Assert.Contains("ChunkJobExtensions.ScheduleWithWorkerCap(new __EntJoy_IJobEntityAdapter_", generated);
            Assert.Contains("ChunkJobExtensions.Run(new __EntJoy_IJobEntityAdapter_", generated);
        }

        [Fact]
        public void NativeTranspiledStructuralAttributesKeepNativeAndManagedDeclarativeOverloads()
        {
            const string source = @"
using System;
using EntJoy.ECS;
namespace NativeTranspiler { [AttributeUsage(AttributeTargets.Struct)] public sealed class NativeTranspileAttribute : Attribute {} }
public struct Pos { public int X; }
public struct Marker { public int X; }
[NativeTranspiler.NativeTranspile]
[QueryAll(typeof(Marker))]
[QueryAdded(typeof(Pos))]
public struct NativeFilteredJob : IJobEntity { public void Execute(ref Pos p) { p.X++; } }";
            var result = RunGenerator(source);
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            string generated = result.Results.SelectMany(r => r.GeneratedSources)
                .Single(s => s.HintName.Contains("NativeFilteredJob")).SourceText.ToString();
            Assert.Contains("var query = new QueryBuilder().WithAll<global::Pos>().WithAll<global::Marker>().WithAdded<global::Pos>();", generated);
            Assert.Contains("public static JobHandle Schedule(this global::NativeFilteredJob job, World world = null, JobHandle dependsOn = default)", generated);
            Assert.Contains("return NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCap_", generated);
            Assert.Contains("NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCapAndRangeSize_", generated);
            Assert.Contains("NativeTranspiler.Bindings.NativeExports.RunImmediate_", generated);
            Assert.Contains("public static JobHandle ScheduleManaged(this global::NativeFilteredJob job, World world = null", generated);
            Assert.Contains("ChunkJobExtensions.Schedule(new __EntJoy_IJobEntityAdapter_", generated);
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
            var compilation = CSharpCompilation.Create("JobQueryAttributeGenerator", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new IJobEntitySourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
            return driver.GetRunResult();
        }
    }
}
