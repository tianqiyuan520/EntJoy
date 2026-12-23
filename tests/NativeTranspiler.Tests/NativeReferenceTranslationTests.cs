using Microsoft.CodeAnalysis;
using NativeTranspiler;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeReferenceTranslationTests
    {
        [Fact]
        public void JobReadsNativeReferenceValueThroughNativeArrayView()
        {
            var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeReferenceReadJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Reference.Value + 1; }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("NativeArrayView<int> Reference;", result.Cpp);
            Assert.Contains("sizeof(Context) == 48", result.Cpp);
            Assert.Contains("offsetof(Context, Output) == 32", result.Cpp);
            Assert.Contains("__ej_view_Output.Data[0] = __ej_view_Reference.Data[0] + 1;", result.Cpp);
        }

        [Fact]
        public void IspcNativeReferenceReadsValueThroughElementPointer()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeReferenceIspcJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Reference.Value + 1; }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("Reference_ptr[0] + 1", result.Cpp);
            Assert.Contains("NativeReferenceIspcJob", result.Bindings);
        }

        [Fact]
        public void AutoSimdEnabledNativeReferenceFallsBackToScalarCpp()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NativeReferenceAutoSimdJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Reference.Value + 1; }
}");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("__ej_view_Reference.Data[0] + 1", result.Cpp);
        }

        [Theory]
        [InlineData("")]
        [InlineData("Target = BackendTarget.Ispc")]
        [InlineData("AutoSIMD = AutoSIMD.Enabled")]
        public void NativeReferenceValueWriteIsRejected(string attributeArgument)
        {
            string attribute = attributeArgument.Length == 0 ? "" : $"({attributeArgument})";
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile{attribute}]
public struct NativeReferenceWriteJob : IJob
{{
    public NativeReference<int> Reference;
    public void Execute() {{ Reference.Value = 42; }}
}}");
            Assert.Contains(result.Diagnostics, d => d.Id == "NT041" && d.Severity == DiagnosticSeverity.Error);
        }
    }
}
