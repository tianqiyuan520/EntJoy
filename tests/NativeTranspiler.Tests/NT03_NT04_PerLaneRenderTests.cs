using System;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// AutoSIMD.Enabled 的 IJobParallelFor 中，StraightLine 未覆盖的提前返回形态回退为按 index 的标量 lambda，
    /// `return` 只结束当前索引；IJob 没有 lane 循环，整段只执行一次标量体。
    /// </summary>
    public class NT03_NT04_PerLaneRenderTests
    {
        private readonly ITestOutputHelper _out;
        public NT03_NT04_PerLaneRenderTests(ITestOutputHelper output) => _out = output;

        // 标量回退：提前返回由逐 index lambda 包裹，只退出当前 index。
        private const string PerLaneEarlyExitJob = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PerLaneReturnJob : IJobParallelFor
{
    public NativeArray<float> Out;
    public float Bias;
    public void Execute(int index)
    {
        if (Out[index] < 0) return;
        for (int k = 0; k < index; k = k + 1) { Bias = Bias + 1.0f; }
        Out[index] = Bias;
    }
}
";

        [Fact]
        public void PerLaneFallback_EarlyReturn_UsesPerIndexScalarLambda()
        {
            var result = GeneratorHarness.EmitFor(PerLaneEarlyExitJob);
            _out.WriteLine(result.DiagnosticSummary);
            _out.WriteLine(result.Cpp);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("SharpNative_Job_g_PerLaneReturnJob_Execute", result.Cpp);
            string text = result.Cpp.Replace("\r\n", "\n");
            Assert.DoesNotContain("__ej_lane", text);
            Assert.Contains("for (int index = __startIndex; index < __startIndex + __count; ++index)", text);
            Assert.Matches(new Regex(@"\[&\]\(\)\s*\{[\s\S]*?if \(__ej_view_Out.Data\[index\] < 0\)\s*return;[\s\S]*?\}\(\);"), text);
        }

        // ─── NT-04：IJob（无索引形参）不得生成 lane 循环 ───
        private const string SingleJob = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SingleScalarJob : IJob
{
    public NativeArray<float> Out;
    public void Execute()
    {
        for (int i = 0; i < Out.Length; i++)
        {
            Out[i] = Out[i] + 1.0f;
        }
    }
}
";

        [Fact]
        public void SingleJobWithoutIndex_EmitsScalarBody_NoLaneLoop()
        {
            var result = GeneratorHarness.EmitFor(SingleJob);
            _out.WriteLine(result.DiagnosticSummary);
            _out.WriteLine(result.Cpp);

            string text = result.Cpp.Replace("\r\n", "\n");
            int fn = text.IndexOf("SingleScalarJob_Execute(", StringComparison.Ordinal);
            Assert.True(fn >= 0, GeneratorHarness.Fail(result, "产物里找不到 SingleScalarJob_Execute"));
            string region = text.Substring(fn);

            // 缺陷点：整段 body 被 lane 循环跑了 g_simdWidthInt 次（死 lane 变量）
            Assert.DoesNotContain("__ej_lane", region);
            Assert.DoesNotContain("g_simdWidthInt", region);

            // 标量翻译仍然要在（注释承诺的"整段走标量翻译"）
            Assert.Contains("for (int i = 0; i < __ej_view_Out.Length;", region);
            Assert.Contains("__ej_view_Out.Data[i] = __ej_view_Out.Data[i] + 1.0f;", region);
        }
    }
}
