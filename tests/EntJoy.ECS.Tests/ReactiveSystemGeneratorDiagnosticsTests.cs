using System.Linq;
using EntJoy.ECS;
using EntJoy.ECS.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class ReactiveSystemGeneratorDiagnosticsTests
    {
        [Theory]
        [InlineData("in ReadOnlySpan<Entity> entities, in ReadOnlySpan<ManagedComp> values")]
        [InlineData("ref ReadOnlySpan<Entity> entities, in ReadOnlySpan<UnmanagedComp> values")]
        public void InvalidReactiveExecuteSignature_ReportsEJ2012(string parameters)
        {
            var source = @"
using System;
using EntJoy.ECS;

public struct ManagedComp { public string Name; }
public struct UnmanagedComp { public int Value; }

[Reactive(ObserverEvents.Added)]
public struct InvalidReactiveHandler
{
    public static void Execute(PARAMETERS) { }
}
".Replace("PARAMETERS", parameters);
            var run = RunGenerator(source);

            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2012");
        }

        [Fact]
        public void FullyQualifiedReactiveAttributeWithSuffix_IsRegistered()
        {
            var source = @"
using System;
using EntJoy.ECS;

public struct ReactiveComp { public int Value; }

[EntJoy.ECS.ReactiveAttribute(ObserverEvents.Added)]
public struct FullyQualifiedReactiveHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<ReactiveComp> values) { }
}
";
            var run = RunGenerator(source);

            Assert.Contains("FullyQualifiedReactiveHandler", GeneratedText(run));
        }

        [Fact]
        public void AliasedReactiveAttribute_IsRegistered()
        {
            var source = @"
using System;
using EntJoy.ECS;
using R = EntJoy.ECS.ReactiveAttribute;

public struct AliasedReactiveComp { public int Value; }

[R(ObserverEvents.Added)]
public struct AliasedReactiveHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<AliasedReactiveComp> values) { }
}
";
            var run = RunGenerator(source);

            Assert.Contains("AliasedReactiveHandler", GeneratedText(run));
        }

        [Fact]
        public void InaccessibleReactiveExecute_ReportsEJ2013()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct PrivateExecuteComp { public int Value; }
[Reactive(ObserverEvents.Added)]
struct PrivateExecuteHandler
{
    static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<PrivateExecuteComp> values) { }
}";
            var run = RunGenerator(source);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2013");
            Assert.DoesNotContain("PrivateExecuteHandler", GeneratedText(run));
        }

        [Fact]
        public void InvalidReactiveObserverBits_ReportsEJ2014()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct InvalidBitsComp { public int Value; }
[Reactive((ObserverEvents)16)]
public struct InvalidBitsHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<InvalidBitsComp> values) { }
}";
            var run = RunGenerator(source);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2014");
        }

        [Fact]
        public void ReactiveNoneEvents_ReportsEJ2014()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct NoneBitsComp { public int Value; }
[Reactive(ObserverEvents.None)]
public struct NoneBitsHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<NoneBitsComp> values) { }
}";
            Assert.Contains(RunGenerator(source).Diagnostics, d => d.Id == "EJ2014");
        }

        [Fact]
        public void FileLocalReactiveHandler_ReportsEJ2013()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct FileLocalComp { public int Value; }
[Reactive(ObserverEvents.Added)]
file struct FileLocalReactiveHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<FileLocalComp> values) { }
}";
            var run = RunGenerator(source);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2013");
            Assert.DoesNotContain("FileLocalReactiveHandler", GeneratedText(run));
        }

        [Fact]
        public void PartialReactiveHandler_RegistersOnce()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct PartialReactiveComp { public int Value; }
[Reactive(ObserverEvents.Added)]
public partial struct PartialReactiveHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<PartialReactiveComp> values) { }
}
[Obsolete]
public partial struct PartialReactiveHandler { }";
            string generated = GeneratedText(RunGenerator(source));
            Assert.Equal(1, Count(generated, "world.AddObserver<"));
        }

        [Fact]
        public void RecordStructReactiveHandler_IsRegistered()
        {
            var source = @"
using System;
using EntJoy.ECS;
public struct RecordReactiveComp { public int Value; }
[Reactive(ObserverEvents.Added)]
public record struct RecordReactiveHandler
{
    public static void Execute(in ReadOnlySpan<Entity> entities, in ReadOnlySpan<RecordReactiveComp> values) { }
}";
            string generated = GeneratedText(RunGenerator(source));
            Assert.Contains("RecordReactiveHandler", generated);
        }

        private static int Count(string text, string value)
        {
            int count = 0, index = 0;
            while ((index = text.IndexOf(value, index, System.StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
        }

        private static GeneratorDriverRunResult RunGenerator(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "ReactiveGeneratorTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
                    MetadataReference.CreateFromFile(typeof(Entity).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ReactiveSystemSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            return driver.RunGenerators(compilation).GetRunResult();
        }

        private static string GeneratedText(GeneratorDriverRunResult run)
        {
            return string.Join("\n", run.Results.SelectMany(r => r.GeneratedSources)
                .Select(s => s.SourceText.ToString()));
        }
    }
}
