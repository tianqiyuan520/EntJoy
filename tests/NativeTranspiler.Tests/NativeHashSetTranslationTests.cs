using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeHashSetTranslationTests
    {
        [Fact]
        public void JobReadsNativeHashSetThroughReadOnlyView()
        {
            var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashSetReadJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;
    public void Execute()
    {
        Output[0] = Set.Contains(2) ? 1 : 0;
        Output[1] = Set.Count;
        Output[2] = Set.Capacity;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("NativeHashSetView<int> Set;", result.Cpp);
            Assert.Contains("sizeof(Context) == 48", result.Cpp);
            Assert.Contains("offsetof(Context, Set) == 0", result.Cpp);
            Assert.Contains("offsetof(Context, Output) == 32", result.Cpp);
            Assert.Contains("Set.Contains(2)", result.Cpp);
            Assert.Contains("Set.Count", result.Cpp);
            Assert.Contains("Set.Capacity", result.Cpp);
            Assert.Contains("GetUnsafeEntriesPtr()", result.Bindings);
            Assert.Contains("RegisterJobFieldWriter", result.Bindings);
        }

        [Theory]
        [InlineData("Set.Add(1);", "Add")]
        [InlineData("Set.Remove(1);", "Remove")]
        [InlineData("Set.Clear();", "Clear")]
        public void MutatingOperationsAreRejectedDuringGeneration(string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashSetWriteJob : IJob
{{
    public NativeHashSet<int> Set;
    public void Execute() {{ {statement} }}
}}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT045"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation));
        }

        [Fact]
        public void IsCreatedPropertyIsRejectedDuringGeneration()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashSetStateJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Set.IsCreated ? 1 : 0; }
}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT045"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains("IsCreated"));
        }

        [Fact]
        public void IspcNativeHashSetUsesReadOnlyHelpers()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetIspcJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;
    public void Execute()
    {
        Output[0] = Set.Count + Set.Capacity;
        Output[1] = Set.Contains(17) ? 1 : 0;
        Output[2] = Set.Contains(1) ? 1 : 0;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("_count(Set_handle)", result.Cpp);
            Assert.Contains("auto* Set_handle = reinterpret_cast<int32_t*>(Set_ptr);", result.Cpp);
            Assert.Contains("NativeHashSetView<int> Set;", result.Cpp);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_NativeHashSetIspcJob_Execute.ispc"));
            Assert.Contains("uniform int32* uniform Set_handle", ispc);
            Assert.Contains("_count(Set_handle)", ispc);
            Assert.Contains("_capacity(Set_handle)", ispc);
            Assert.Contains("_contains(Set_handle, 17)", ispc);
            Assert.Contains("_contains(Set_handle, 1)", ispc);
        }

        [Theory]
        [InlineData("Set.Add(1);", "Add")]
        [InlineData("Set.Remove(1);", "Remove")]
        [InlineData("Set.Clear();", "Clear")]
        public void IspcNativeHashSetMutationsAreRejectedDuringGeneration(string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetIspcWriteJob : IJob
{{
    public NativeHashSet<int> Set;
    public void Execute() {{ {statement} }}
}}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT045"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation));
        }

        [Fact]
        public void IspcNativeHashSetVaryingKeysUseLaneWrappers()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashSetIspcVaryingJob : IJobFor
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Keys;
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = Set.Contains(Keys[index]) ? 1 : 0; }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_NativeHashSetIspcVaryingJob_Execute.ispc"));
            Assert.Contains("inline int32 __ej_ispc_", ispc);
            Assert.Contains("_contains_varying(uniform int32* uniform handle, int item)", ispc);
            Assert.Contains("_contains_varying(Set_handle, (Keys_ptr + __startIndex)[__batchRel])", ispc);
        }

        [Fact]
        public void AutoSimdEnabledNativeHashSetFallsBackToScalarCpp()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NativeHashSetAutoSimdJob : IJob
{
    public NativeHashSet<int> Set;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Set.Count; }
}");
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("Set.Count", result.Cpp);
        }
    }
}
