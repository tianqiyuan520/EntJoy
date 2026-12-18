using Xunit;

namespace NativeTranspiler.Tests
{
    public class RangeEntryUnificationTests
    {
        [Theory]
        [InlineData("Cpp")]
        [InlineData("Ispc")]
        public void RangeJobWithBoolFieldHasSingleExecuteEntry(string backend)
        {
            string target = backend == "Ispc" ? "BackendTarget.Ispc" : "BackendTarget.Cpp";
            var result = GeneratorHarness.EmitForJob($@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(Target = {target})]
public struct UnifiedRangeBoolJob : IJobParallelFor
{{
    public NativeArray<int> Values;
    public bool Even;

    public void Execute(int index)
    {{
        for (int i = 0; i < 2; i++)
            if (Even) Values[index] += 1;
            else Values[index] -= 1;
    }}
}}");

            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("UnifiedRangeBoolJob_Execute(void* ", result.Cpp);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_Adapter", result.Cpp);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_false", result.Cpp);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_true", result.Cpp);
            Assert.Contains("UnifiedRangeBoolJob_Execute", result.Bindings);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_Adapter", result.Bindings);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_false", result.Bindings);
            Assert.DoesNotContain("UnifiedRangeBoolJob_Execute_true", result.Bindings);
        }
    }
}
