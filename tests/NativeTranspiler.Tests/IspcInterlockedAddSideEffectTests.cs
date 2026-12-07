using Xunit;

namespace NativeTranspiler.Tests;

public class IspcInterlockedAddTests
{
    [Fact]
    public void NamedArguments_AreEvaluatedOnceInSourceOrder()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public unsafe struct AtomicAddJob : IJobParallelFor {
    public NativeArray<int> Output;
    public NativeArray<int> Counter;
    public void Execute(int index) {
        int cursor = index;
        Output[index] = System.Threading.Interlocked.Add(value: cursor++, location1: ref ((int*)Counter.GetUnsafePtr())[cursor]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__ej_atomic_arg_0 = (cursor++), __ej_atomic_arg_1 =", result.Cpp);
        Assert.Contains("entjoy_atomic_add(__ej_atomic_arg_1, __ej_atomic_arg_0)", result.Cpp);
    }
}
