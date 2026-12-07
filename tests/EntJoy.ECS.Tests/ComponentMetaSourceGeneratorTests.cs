using System.Linq;
using EntJoy.ECS;
using EntJoy.ECS.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class ComponentMetaSourceGeneratorTests
    {
        [Fact]
        public void PartialComponentDeclarations_GenerateMetaOnlyOnce()
        {
            const string source = @"
using EntJoy.ECS;
[ECSComponent] public partial struct SplitComponent { public int A; }
[ECSComponent] public partial struct SplitComponent { public int B; }
";
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "ComponentMetaGeneratorTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(ECSComponentAttribute).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ComponentMetaSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);
            var run = driver.GetRunResult();

            Assert.Null(run.Results[0].Exception);
            var sources = run.Results
                .SelectMany(r => r.GeneratedSources)
                .Where(s => s.HintName.Contains("SplitComponent"))
                .ToList();
            Assert.Single(sources);
        }
    }
}
