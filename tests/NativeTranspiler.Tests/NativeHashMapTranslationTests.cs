using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeHashMapTranslationTests
    {
        [Fact]
        public void JobReadsNativeHashMapThroughReadOnlyView()
        {
            var result = GeneratorHarness.EmitForJob(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashMapReadJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;
    public void Execute()
    {
        int found = 0;
        if (Map.TryGetValue(2, out found)) Output[0] = found + Map.Count;
        Output[1] = Map.ContainsKey(3) ? 1 : 0;
        Output[2] = Map.Capacity;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("NativeHashMapView<int, int> Map;", result.Cpp);
            Assert.Contains("sizeof(Context) == 48", result.Cpp);
            Assert.Contains("offsetof(Context, Map) == 0", result.Cpp);
            Assert.Contains("offsetof(Context, Output) == 32", result.Cpp);
            Assert.Contains("Map.TryGetValue(2, found)", result.Cpp);
            Assert.Contains("Map.ContainsKey(3)", result.Cpp);
            Assert.Contains("Map.Count", result.Cpp);
            Assert.Contains("Map.Capacity", result.Cpp);
            Assert.Contains("GetUnsafeEntriesPtr()", result.Bindings);
            Assert.Contains("RegisterJobFieldWriter", result.Bindings);
        }

        [Theory]
        [InlineData("Map.TryAdd(1, 2);", "TryAdd")]
        [InlineData("Map.TrySetValue(1, 2);", "TrySetValue")]
        [InlineData("Map.Remove(1);", "Remove")]
        [InlineData("Map.Clear();", "Clear")]
        public void MutatingOperationsAreRejectedDuringGeneration(string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashMapWriteJob : IJob
{{
    public NativeHashMap<int, int> Map;
    public void Execute() {{ {statement} }}
}}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT043"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation));
        }

        [Fact]
        public void InlineOutDeclarationIsRejectedDuringGeneration()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile]
public struct NativeHashMapInlineOutJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;
    public void Execute()
    {
        if (Map.TryGetValue(1, out int found)) Output[0] = found;
    }
}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT043"
                && diagnostic.Severity == DiagnosticSeverity.Error);
        }

        [Fact]
        public void IspcNativeHashMapUsesReadOnlyHelpers()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapIspcJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;
    public void Execute()
    {
        Output[0] = Map.Count + Map.Capacity;
        Output[1] = Map.ContainsKey(3) ? 1 : 0;
        int found = 0;
        Output[2] = Map.TryGetValue(2, out found) ? found : -1;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("_count(Map_handle)", result.Cpp);
            Assert.Contains("auto* Map_handle = reinterpret_cast<int32_t*>(Map_ptr);", result.Cpp);
            Assert.Contains("NativeHashMapView<int, int> Map;", result.Cpp);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_NativeHashMapIspcJob_Execute.ispc"));
            Assert.Contains("uniform int32* uniform Map_handle", ispc);
            Assert.Contains("_count(Map_handle)", ispc);
            Assert.Contains("_capacity(Map_handle)", ispc);
            Assert.Contains("_contains_key(Map_handle, 3)", ispc);
            Assert.Contains("_tryget_value(Map_handle, 2)", ispc);
            Assert.Contains("_tryget_success(Map_handle, 2)", ispc);
        }

        [Theory]
        [InlineData("Map.TryAdd(1, 2);", "TryAdd")]
        [InlineData("Map.TrySetValue(1, 2);", "TrySetValue")]
        [InlineData("Map.Remove(1);", "Remove")]
        [InlineData("Map.Clear();", "Clear")]
        public void IspcNativeHashMapMutationsAreRejectedDuringGeneration(string statement, string operation)
        {
            var result = GeneratorHarness.EmitFor($@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapIspcWriteJob : IJob
{{
    public NativeHashMap<int, int> Map;
    public void Execute() {{ {statement} }}
}}");

            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "NT043"
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.GetMessage().Contains(operation));
        }

        [Fact]
        public void IspcNativeHashMapVaryingKeysUseLaneWrappers()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.ECS;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeHashMapIspcVaryingJob : IJobFor
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Keys;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int key = Keys[index];
        int found = 0;
        Output[index * 2] = Map.ContainsKey(key) ? 1 : 0;
        Output[index * 2 + 1] = Map.TryGetValue(key, out found) ? found : -1;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            string ispc = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir,
                "SharpNative_Job_g_NativeHashMapIspcVaryingJob_Execute.ispc"));
            Assert.Contains("inline int32 __ej_ispc_", ispc);
            Assert.Contains("_contains_key_varying(uniform int32* uniform handle, int key)", ispc);
            Assert.Contains("_contains_key_varying(Map_handle, key)", ispc);
            Assert.Contains("_tryget_success_varying(Map_handle, key)", ispc);
            Assert.Contains("_tryget_value_varying(Map_handle, key)", ispc);
        }

        [Fact]
        public void AutoSimdEnabledNativeHashMapFallsBackToScalarCpp()
        {
            var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NativeHashMapAutoSimdJob : IJob
{
    public NativeHashMap<int, int> Map;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Map.Count; }
}");
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Contains("Map.Count", result.Cpp);
        }
    }
}
