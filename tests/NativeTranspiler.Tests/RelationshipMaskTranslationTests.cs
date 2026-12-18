using Microsoft.CodeAnalysis;
using System.Linq;
using System.IO;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class RelationshipMaskTranslationTests
    {
        [Fact]
        public void ValidatorDiagnostics_UseDistinctIds()
        {
            var duplicates = typeof(NativeTranspiler.Analyzer.NativeTranspileValidator)
                .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Select(field => field.GetValue(null)).OfType<DiagnosticDescriptor>()
                .GroupBy(descriptor => descriptor.Id).Where(group => group.Count() > 1).Select(group => group.Key);
            Assert.Empty(duplicates);
        }

        private static EmitResult Chunk(string backend, string condition, string simd = "Disabled") => GeneratorHarness.EmitFor(@"
using EntJoy.ECS; using NativeTranspiler;
public struct Value { public int Count; }
[NativeTranspile(Target = BackendTarget." + backend + @", AutoSIMD = AutoSIMD." + simd + @")]
public struct Filtered : IJobChunk {
 public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
  var values = chunk.GetComponentDataSpan<Value>();
  for (int i = 0; i < chunk.Count; i++) {
   if (" + condition + @") continue;
   values[i].Count += 1;
  }
 }
}");

        [Theory]
        [InlineData("Cpp")]
        [InlineData("Ispc")]
        public void MaskLengthAndIndex_AreNativeIntrinsics(string backend)
        {
            var emitted = Chunk(backend, "mask.Length != 0 && !mask.IsEnabled(i)");
            Assert.DoesNotContain(emitted.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", emitted.Cpp);
            Assert.Contains("EntityMatchMask __queryMask", emitted.Cpp);
            Assert.Contains(backend == "Cpp" ? "__queryMask.IsEnabled(i)" : "__query_bits[(i) >> 6]", emitted.Cpp);
        }

        [Fact]
        public void ManualSimd_ReportsItsExplicitMaskLimitation()
            => Assert.True(Chunk("Cpp", "mask.Length != 0 && !mask.IsEnabled(i)", "Enabled").HasDiagnostic("NT031"));

        [Theory]
        [InlineData("Cpp")]
        [InlineData("Ispc")]
        public void EntityLoops_ApplyTheQueryMaskWithoutRelationshipParameters(string backend)
        {
            var emitted = GeneratorHarness.EmitFor(@"
using EntJoy.ECS; using NativeTranspiler;
public struct Value { public int Count; }
[NativeTranspile(Target = BackendTarget." + backend + @")]
public struct SelectedEntity : IJobEntity { public void Execute(ref Value value) { value.Count++; } }");
            Assert.DoesNotContain(emitted.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", emitted.Cpp);
            Assert.Contains(backend == "Cpp" ? "__queryMask.TryGetNextRange" : "__query_bits[__entity_index >> 6]", emitted.Cpp);
            Assert.Contains("NativeTranspiled_GetAbiVersion()", emitted.Cpp);
        }

        [Fact]
        public void CppEntityLoop_UsesOneBodyForMatchedRanges()
        {
            var emitted = GeneratorHarness.EmitFor(@"
using EntJoy.ECS; using NativeTranspiler;
public struct Value { public int Count; }
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct SelectedEntity : IJobEntity { public void Execute(ref Value value) { value.Count++; } }");
            Assert.DoesNotContain(emitted.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            const string rangeLoop = "for (int __entity_index = __first; __entity_index < __end; ++__entity_index)";
            Assert.Equal(2, emitted.Cpp.Split(new[] { rangeLoop }, System.StringSplitOptions.None).Length);
            Assert.Contains("while (__queryMask.TryGetNextRange(__next, __first, __end))", emitted.Cpp);
            Assert.DoesNotContain("__mask_words", emitted.Cpp);
        }

        [Fact]
        public void CppEntityRange_ChecksMaskBeforeMarkingAndPassesItToTheLoop()
        {
            var emitted = GeneratorHarness.EmitForJob(@"
using EntJoy.ECS; using NativeTranspiler;
public struct Value { public int Count; }
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct SelectedEntity : IJobEntity { public void Execute(ref Value value) { value.Count++; } }");
            Assert.DoesNotContain(emitted.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            var source = File.ReadAllText(Assert.Single(Directory.GetFiles(
                emitted.OutputDir, "*SelectedEntity*_Execute.cpp", SearchOption.AllDirectories)));
            int adapterStart = source.LastIndexOf("_Execute(", System.StringComparison.Ordinal);
            Assert.True(adapterStart > 0, "RangeAdapter 未生成");
            var adapters = source.Substring(adapterStart);
            const string mask = "EntityMatchMask __queryMask";
            Assert.Equal(1, adapters.Split(new[] { mask }, System.StringSplitOptions.None).Length - 1);
            int guard = adapters.IndexOf("if (!__queryMask.HasMatches()) continue;", System.StringComparison.Ordinal);
            int mark = adapters.IndexOf("changedColumnMask", System.StringComparison.Ordinal);
            int lite = adapters.IndexOf("ChunkData __chunkDataLite", System.StringComparison.Ordinal);
            int body = adapters.IndexOf("for (int __entity_index", System.StringComparison.Ordinal);
            Assert.True(guard >= 0 && guard < mark && mark < lite && lite < body);
        }
    }
}
