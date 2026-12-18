using Xunit;

namespace NativeTranspiler.Tests
{
    public class ChunkEntryUnificationTests
    {
        [Theory]
        [InlineData("Cpp")]
        [InlineData("Ispc")]
        public void ChunkJobHasSingleSchedulingEntry(string backend)
        {
            string target = backend == "Ispc" ? "BackendTarget.Ispc" : "BackendTarget.Cpp";
            var result = GeneratorHarness.EmitForJob($@"
using NativeTranspiler;
using EntJoy.ECS;

public struct UnifiedChunkValue {{ public int Count; }}

[NativeTranspile(Target = {target})]
public struct UnifiedChunkJob : IJobChunk
{{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask enabledMask)
    {{
        var values = chunk.GetComponentDataSpan<UnifiedChunkValue>();
        for (int i = 0; i < values.Length; i++) values[i].Count++;
    }}
}}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("UnifiedChunkJob_Execute", result.Cpp);
            Assert.DoesNotContain("UnifiedChunkJob_Execute_Adapter", result.Cpp);
            Assert.DoesNotContain("UnifiedChunkJob_Execute_Matched", result.Cpp);
            Assert.DoesNotContain("_EntityBatchAdapter", result.Cpp);
            Assert.Contains("SharpNative_Job_g_UnifiedChunkJob_Execute(void* context, const ChunkJobData* __chunks", result.Cpp);
            Assert.Contains("ChunkRangeFuncPtr", result.Bindings);
            Assert.DoesNotContain("ChunkFuncPtr", result.Bindings);
        }

        [Theory]
        [InlineData("Cpp")]
        [InlineData("Ispc")]
        public void EntityJobHasSingleSchedulingEntry(string backend)
        {
            string target = backend == "Ispc" ? "BackendTarget.Ispc" : "BackendTarget.Cpp";
            var result = GeneratorHarness.EmitForJob($@"
using NativeTranspiler;
using EntJoy.ECS;

public struct UnifiedEntityValue {{ public int Count; }}

[NativeTranspile(Target = {target})]
public struct UnifiedEntityJob : IJobEntity
{{
    public void Execute(ref UnifiedEntityValue value)
    {{
        value.Count++;
    }}
}}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("UnifiedEntityJob_Execute", result.Cpp);
            Assert.DoesNotContain("UnifiedEntityJob_Execute_Adapter", result.Cpp);
            Assert.DoesNotContain("UnifiedEntityJob_Execute_Matched", result.Cpp);
            Assert.Contains("SharpNative_Job_g_UnifiedEntityJob_Execute(void* context, const ChunkJobData* __chunks", result.Cpp);
            Assert.Contains("ChunkRangeFuncPtr", result.Bindings);
            Assert.DoesNotContain("ChunkFuncPtr", result.Bindings);
        }
    }
}
