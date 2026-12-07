using System.Linq;
using EntJoy.ECS;
using EntJoy.ECS.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class ECSComponentSourceGeneratorTests
    {
        [Fact]
        public void HintNames_DistinguishPunctuationFromUnderscore()
        {
            Assert.NotEqual(
                HintNames.Sanitize("global::Ns.A_B.C"),
                HintNames.Sanitize("global::Ns.A.B.C"));
        }

        [Fact]
        public void FullyQualifiedAttributeWithSuffix_IsRecognized()
        {
            const string source = @"
using EntJoy.ECS;
[global::EntJoy.ECS.ECSComponentAttribute]
public partial struct FullyQualifiedComponent { public int Value; }
";
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "ECSComponentSourceGeneratorTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(ECSComponentAttribute).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ECSComponentSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);

            var generated = driver.GetRunResult().Results
                .SelectMany(r => r.GeneratedSources)
                .FirstOrDefault(s => s.HintName.Contains("FullyQualifiedComponent"));
            Assert.True(generated.HintName != null, "全限定 [ECSComponentAttribute] 未被识别，生成物缺失");
            string text = generated.SourceText.ToString();
            Assert.Contains("partial struct FullyQualifiedComponent", text);
            Assert.Contains("IComponentData", text);
        }

        [Fact]
        public void AttributeOnBothPartialDeclarations_GeneratesSourceOnce()
        {
            const string source = @"
using EntJoy.ECS;
[ECSComponent] public partial struct SplitEcsComponent { public int A; }
[ECSComponent] public partial struct SplitEcsComponent { public int B; }
";
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "ECSComponentPartialTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(ECSComponentAttribute).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ECSComponentSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);
            var run = driver.GetRunResult();

            Assert.Null(run.Results[0].Exception);
            var sources = run.Results
                .SelectMany(r => r.GeneratedSources)
                .Where(s => s.HintName.Contains("SplitEcsComponent"))
                .ToList();
            Assert.Single(sources);
        }

        [Fact]
        public void AliasedAttribute_IsRecognized()
        {
            const string source = @"
using EC = EntJoy.ECS.ECSComponentAttribute;
[EC]
public partial struct AliasedEcsComponent { public int Value; }
";
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var compilation = CSharpCompilation.Create(
                "ECSComponentAliasTest",
                new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
                    MetadataReference.CreateFromFile(typeof(ECSComponentAttribute).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new ECSComponentSourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);

            var generated = driver.GetRunResult().Results
                .SelectMany(r => r.GeneratedSources)
                .FirstOrDefault(s => s.HintName.Contains("AliasedEcsComponent"));
            Assert.True(generated.HintName != null, "别名 [EC] 未被识别，生成物缺失");
        }
    }
}
