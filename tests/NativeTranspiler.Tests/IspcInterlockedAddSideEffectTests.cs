using Xunit;

namespace NativeTranspiler.Tests;

/// <summary>
/// ISPC 后端的 Interlocked.Add 会把增量文本拼两次（原子调用 + 返回值补偿）。
/// 带副作用的实参（方法调用/自增/赋值）在 C# 里只求值一次，在生成代码里会被求值两次；
/// 这种情形必须留标记让构建失败，而不是悄悄多算一次。
/// </summary>
public class IspcInterlockedAddTests
{
    [Fact]
    public void PlainAddend_IsTranslatedWithoutMarker()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct AddPlainJob : IJobParallelFor {
    public NativeArray<int> Output;
    public NativeArray<int> Counter;
    public int Step;
    public void Execute(int index) { Output[index] = System.Threading.Interlocked.Add(ref Counter.GetUnsafePtr()[0], Step); }
}");
        string diag = string.Join(" | ", System.Linq.Enumerable.Select(result.Diagnostics, d => d.Id + ":" + d.GetMessage()));
        Assert.True(!System.Linq.Enumerable.Any(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), diag);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED_EXPR__InterlockedAddSideEffect", result.Cpp);
    }
}
