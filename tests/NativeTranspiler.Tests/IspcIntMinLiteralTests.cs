using Xunit;

namespace NativeTranspiler.Tests;

/// <summary>
/// ISPC 后端的整数极值字面量：负值必须自带括号，否则在乘法/取模上下文里重结合。
/// C++ 后端发的是 std::numeric_limits&lt;int&gt;::min()，不受影响。
/// </summary>
public class IspcIntMinLiteralTests
{
    [Fact]
    public void IntMinValue_IsParenthesized()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct MinLiteralJob : IJobParallelFor {
    public NativeArray<int> Output;
    public void Execute(int index) { Output[index] = index % int.MinValue; }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        // 裸 `-2147483647 - 1` 会让 `a % b` 变成 `(a % -2147483647) - 1`
        Assert.DoesNotContain("% -2147483647 - 1", result.Cpp);
        Assert.Contains("(-2147483647 - 1)", result.Cpp);
    }
}
