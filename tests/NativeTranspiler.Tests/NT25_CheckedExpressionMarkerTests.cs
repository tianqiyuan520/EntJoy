using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// `checked(expr)` 的"溢出即抛"在 C++ 里表达不了：必须发标记让构建失败，
    /// 不能静默翻译成环绕算术；`unchecked` 本来就是环绕语义，照旧翻译。
    /// </summary>
    public class NT25_CheckedExpressionMarkerTests
    {
        private static string Emit(string body) =>
            GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile]
public struct CheckedProbeJob : IJobParallelFor {
    public NativeArray<int> Data;
    public void Execute(int i) {
        " + body + @"
    }
}").Cpp;

        [Fact]
        public void CheckedExpressionEmitsUnsupportedMarker()
        {
            string cpp = Emit("int a = Data[i]; Data[i] = checked(a * 3);");

            Assert.Contains("__ENTJOY_UNSUPPORTED_EXPR__CheckedExpression", cpp);
        }

        [Fact]
        public void UncheckedExpressionStaysTranslatable()
        {
            string cpp = Emit("int a = Data[i]; Data[i] = unchecked(a * 3);");

            Assert.Contains("CheckedProbeJob", cpp);              // 确认确实产出了翻译单元
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", cpp);   // unchecked 不应触发标记
        }
    }
}
