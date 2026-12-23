using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EntJoy.ECS.SourceGenerator;
using Xunit;

namespace EntJoy.ECS.Tests
{
    /// <summary>
    /// IJobEntity 适配器生成物只做三件事：取列、按实体循环、执行用户体。
    /// 断言这个形态，防止位图批处理 / 独立 body 方法这类优化重新渗进生成物。
    /// </summary>
    public class JobEntityAdapterShapeTests
    {
        [Fact]
        public void AdapterEnumeratesMatchingRangesWithOneBodyCopy()
        {
            const string source = @"
using EntJoy.ECS;

public struct AdapterShapePos { public float Value; }
public struct AdapterShapeVel { public float Value; }

public struct AdapterShapeJob : IJobEntity
{
    public float DeltaTime;
    public void Execute(ref AdapterShapePos position, in AdapterShapeVel velocity)
    {
        position.Value += velocity.Value * DeltaTime;
    }
}";
            string adapter = GenerateAdapter(source, "AdapterShapeJob");
            Assert.Contains("for (int __ejIdx = __ejFirst; __ejIdx < __ejEnd; __ejIdx++)", adapter);
            Assert.Contains("__ejEnabledMask.TryGetNextRange(ref __ejNext", adapter);
            // 体只出现一次：参数被改写成逐实体局部 ref/值。
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(adapter, @"\+=").Cast<System.Text.RegularExpressions.Match>());
            Assert.Contains("__ejLocal0.Value", adapter);
            Assert.DoesNotContain("__EntJoyBody", adapter);
            Assert.DoesNotContain("TrailingZeroCount", adapter);
            Assert.DoesNotContain("MethodImpl", adapter);
        }

        [Fact]
        public void AdapterPreservesExecuteReturnAndResolvesNamesBySymbol()
        {
            const string source = @"
using EntJoy.ECS;

public struct AdapterControlJob : IJobEntity
{
    public int Value;

    public void Execute(ref AdapterControlComponent component)
    {
        for (int i = 0; i < 2; i++)
        {
            if (i == 0) return;
        }

        {
            int Value = 10;
            component.Value = Value;
        }

        this.Value++;
    }
}

public struct AdapterControlComponent { public int Value; }";

            string adapter = GenerateAdapter(source, "AdapterControlJob");

            Assert.Contains("goto __ejEntityEnd", adapter);
            Assert.Contains("__ejEntityEnd:;", adapter);
            Assert.Contains("__ejLocal0.Value = Value", adapter);
            Assert.Contains("Job.Value++", adapter);
            Assert.DoesNotContain("continue;", adapter);
        }

        [Fact]
        public void OverloadedExecute_PrefersEntityComponentSignature()
        {
            const string source = @"
using EntJoy.ECS;

public struct OverloadPos { public int Value; }

public struct OverloadJob : IJobEntity
{
    public void Execute(int helper) { }
    public void Execute(ref OverloadPos position) { position.Value = 1; }
}";
            string adapter = GenerateAdapter(source, "OverloadJob");
            Assert.Contains("OverloadPos", adapter);
            Assert.DoesNotContain("GetComponentReadOnlyDataSpan<int>", adapter);
        }

        [Fact]
        public void AliasedIJobEntityInterface_IsRecognized()
        {
            const string source = @"
using JE = EntJoy.ECS.IJobEntity;

public struct AliasedJobComponent { public int Value; }

public struct AliasedJob : JE
{
    public void Execute(ref AliasedJobComponent component) { component.Value = 1; }
}";
            string adapter = GenerateAdapter(source, "AliasedJob");
            Assert.Contains("AliasedJobComponent", adapter);
        }

        [Fact]
        public void AmbiguousComponentExecuteOverloads_ReportEJ2024()
        {
            const string source = @"
using EntJoy.ECS;

public struct AmbiguousFirst { public int Value; }
public struct AmbiguousSecond { public int Value; }

public struct AmbiguousJob : IJobEntity
{
    public void Execute(ref AmbiguousFirst first) { }
    public void Execute(ref AmbiguousSecond second) { }
}";
            var run = RunGenerator(source);
            Assert.Contains(run.Diagnostics, d => d.Id == "EJ2024" && d.Severity == DiagnosticSeverity.Error);
        }

        [Fact]
        public void PartialIJobEntity_GeneratesSingleAdapterWithoutAddSourceFailure()
        {
            const string source = @"
using System;
using EntJoy.ECS;
public partial struct PartialAdapterJob : IJobEntity
{
    public void Execute(ref PartialAdapterPos p) { p.Value++; }
}
public partial struct PartialAdapterJob : IDisposable
{
    public void Dispose() { }
}
public struct PartialAdapterPos { public int Value; }";
            var run = RunGenerator(source);
            Assert.All(run.Results, r => Assert.Null(r.Exception));
            Assert.Single(run.Results.SelectMany(r => r.GeneratedSources)
                .Where(s => s.HintName.Contains("PartialAdapterJob")));
        }

        [Fact]
        public void InlinedBody_QualifiesJobMembersAndGeneratedParameterNames()
        {
            const string source = @"
using EntJoy.ECS;
public struct AdapterMemberPos { public int Value; }
public struct AdapterMemberJob : IJobEntity
{
    public const int K = 2;
    public int D { get; set; }
    public int Helper() => 3;
    public void Execute(ref AdapterMemberPos @event)
    {
        @event.Value = K + D + Helper();
    }
}";
            string adapter = GenerateAdapter(source, "AdapterMemberJob");
            Assert.Contains("global::AdapterMemberJob.@K", adapter);
            Assert.Contains("Job.@D", adapter);
            Assert.Contains("Job.@Helper()", adapter);
            Assert.Contains("__ejSpan0", adapter);
            Assert.DoesNotContain("var event", adapter);
        }

        [Fact]
        public void ForeignInterfaceExplicitExecute_DoesNotHijackJobExecute()
        {
            const string source = @"
using EntJoy.ECS;
public interface ForeignContract { void Execute(); }
public struct ForeignContractPos { public int Value; }
public struct ForeignContractJob : IJobEntity, ForeignContract
{
    void ForeignContract.Execute() { }
    public void Execute(ref ForeignContractPos p) { p.Value = 1; }
}";
            string adapter = GenerateAdapter(source, "ForeignContractJob");
            Assert.Contains("ForeignContractPos", adapter);
            Assert.DoesNotContain("GetComponentDataSpan<int>", adapter);
        }

        [Fact]
        public void RecordStructIJobEntity_IsRecognized()
        {
            const string source = @"
using EntJoy.ECS;
public struct RecordAdapterPos { public int Value; }
public record struct RecordAdapterJob : IJobEntity
{
    public void Execute(ref RecordAdapterPos p) { p.Value = 1; }
}";
            string adapter = GenerateAdapter(source, "RecordAdapterJob");
            Assert.Contains("RecordAdapterPos", adapter);
        }

        [Fact]
        public void InlinedBody_PreservesInitializerMemberNamesAndAvoidsLocalCollisions()
        {
            const string source = @"
using EntJoy.ECS;
public struct CollisionPos { public int Value; }
public record struct CollisionJob : IJobEntity
{
    public int D { get; set; }
    public void Execute(ref CollisionPos p, Entity e)
    {
        int __next = 1;
        int __ejSpan0 = 2;
        int __ejEntity0 = 3;
        int __first = 4;
        int __end = 5;
        var other = new CollisionJob { D = 5 };
        var copy = this with { D = other.D };
        p.Value += __next + __ejSpan0 + __ejEntity0 + __first + __end + copy.D
            + nameof(e).Length + nameof(p).Length;
    }
}";
            var (run, output, _) = RunGeneratorAndUpdateCompilation(source);
            Assert.All(run.Results, r => Assert.Null(r.Exception));
            var errors = output.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToArray();
            Assert.True(errors.Length == 0, string.Join("\n", errors.Select(d => d.ToString())));
            string adapter = run.Results.SelectMany(r => r.GeneratedSources)
                .First(s => s.HintName.Contains("CollisionJob")).SourceText.ToString();
            Assert.DoesNotContain("Job.@D = 5", adapter);
            Assert.DoesNotContain("nameof(__ej", adapter);
        }

        private static string GenerateAdapter(string source, string jobName)
        {
            var result = RunGenerator(source);
            var generated = result.Results
                .SelectMany(r => r.GeneratedSources)
                .FirstOrDefault(s => s.HintName.Contains(jobName));
            Assert.True(generated.HintName != null,
                "没有生成适配器 ⇒ 断言是空跑：" + string.Join(", ",
                    result.Results.SelectMany(r => r.GeneratedSources).Select(s => s.HintName)));
            return generated.SourceText.ToString().Replace("\r\n", "\n");
        }

        private static GeneratorDriverRunResult RunGenerator(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
            var references = new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IJobEntity).Assembly.Location),
            };
            var compilation = CSharpCompilation.Create(
                "JobEntityAdapterShape",
                new[] { tree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new IJobEntitySourceGenerator().AsSourceGenerator() },
                parseOptions: parseOptions);
            driver = driver.RunGenerators(compilation);
            return driver.GetRunResult();
        }

        private static (GeneratorDriverRunResult Run, Compilation Output, System.Collections.Immutable.ImmutableArray<Diagnostic> Diagnostics)
            RunGeneratorAndUpdateCompilation(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator)
                .Where(File.Exists)
                .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic)
                    .Select(a => a.Location).Where(File.Exists))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var references = paths.Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create(
                "JobEntityAdapterCompile",
                new[] { tree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                new[] { new IJobEntitySourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
            return (driver.GetRunResult(), output, diagnostics);
        }
    }
}
