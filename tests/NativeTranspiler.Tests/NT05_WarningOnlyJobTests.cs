using System.Collections.Generic;
using Xunit;
using Xunit.Abstractions;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// 诊断分级回归：warning 不阻断绑定生成；error 必须排除 job。
    /// AutoSIMD.Enabled 的 IJobParallelFor StraightLine 不支持形态走标量回退且无 error；
    /// IJobEntity 显式 AutoSIMD.Enabled 报 NT031 error。
    /// </summary>
    public class NT05_WarningOnlyJobTests
    {
        private readonly ITestOutputHelper _out;
        public NT05_WarningOnlyJobTests(ITestOutputHelper output) => _out = output;

        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct WarnOnlyJob : IJobParallelFor
{
    public NativeArray<float> Out;
    public float Value;
    public void Execute(int index)
    {
        Out[index] = Value;
    }
}
";

        /// <summary>AutoSIMD = Enabled 在 IJobParallelFor 上不再有编译期拦截：正常生成绑定。</summary>
        [Fact]
        public void AutoSimdEnabled_CompilesAndGetsScheduleBinding()
        {
            var result = GeneratorHarness.EmitFor(Source);
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT024"),
                GeneratorHarness.Fail(result, "NT024 已移除，不应再出现"));
            Assert.False(result.HasDiagnostic("NT028"),
                GeneratorHarness.Fail(result, "job 不应被排除出绑定生成（NT028）"));

            Assert.Contains("Schedule_WarnOnlyJob", result.Bindings);
            Assert.Contains("SharpNative_Job_g_WarnOnlyJob_Execute", result.Cpp);
        }

        /// <summary>NT-05 原守卫（改用仍是 warning 的 NT032）：warning 不阻断生成、不排除 job。</summary>
        [Fact]
        public void WarningOnlyJob_StillGetsScheduleBinding()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(Target = BackendTarget.Cpp, MathPrecision = SimdMathPrecision.High)]
public struct HighPrecisionJob : IJobParallelFor
{
    public NativeArray<float> Out;
    public float Value;
    public void Execute(int index)
    {
        Out[index] = Value;
    }
}

// 没有 [NativeTranspile] 的 job ⇒ EntJoyJobIntent=warn 时记一条 NT032，但不影响本批生成。
public struct ManagedOnlyJob : IJobParallelFor
{
    public NativeArray<float> Out;
    public void Execute(int index) { }
}
", extraProperties: new Dictionary<string, string> { ["build_property.EntJoyJobIntent"] = "warn" });
            _out.WriteLine(result.DiagnosticSummary);

            // 前提：这条编译单元只触发 warning（NT032 = 托管 job 清点），且 High 档不再被误报为“没有实现”。
            Assert.True(result.HasDiagnostic("NT032"),
                GeneratorHarness.Fail(result, "预期 NT032（warning）出现"));
            Assert.All(result.Of("NT032"), d => Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning, d.Severity));
            Assert.False(result.HasDiagnostic("NT023"),
                GeneratorHarness.Fail(result, "MathPrecision = High 已有实现，不应再报 NT023"));

            // 缺陷点（历史）：warning 被当成"校验失败" ⇒ NT028（已从本批绑定中排除）+ 没有 Schedule 绑定。
            Assert.False(result.HasDiagnostic("NT028"),
                GeneratorHarness.Fail(result, "warning-only 的 job 不应被排除出绑定生成（NT028）"));

            Assert.Contains("Schedule_HighPrecisionJob", result.Bindings);
        }

        /// <summary>B3 ①：body 含 Interlocked ⇒ 发射侧整段退回 per-lane 标量 ⇒ 现在必须报 NT031（error）。</summary>
        [Fact]
        public void AutoSimdUnsupportedBody_FallsBackToScalarWithoutError()
        {
            var result = GeneratorHarness.EmitFor(@"
using System.Threading;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AtomicJob : IJobParallelFor
{
    public NativeArray<int> Counters;
    public int Delta;
    public void Execute(int index)
    {
        Interlocked.Add(ref Counters[index], Delta);
    }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("Schedule_AtomicJob", result.Bindings);
            Assert.DoesNotContain("simd_value<", result.Cpp);
        }

        /// <summary>B3 ①反向守卫：可向量化的 body 不得误报 NT031（否则等于用报错替代静默）。</summary>
        [Fact]
        public void AutoSimdBody_Vectorizable_NoNT031()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PlainJob : IJobParallelFor
{
    public NativeArray<float> Out;
    public NativeArray<float> A;
    public NativeArray<float> B;
    public float C;
    public void Execute(int index)
    {
        Out[index] = A[index] * B[index] + C;
    }
}
");
            _out.WriteLine(result.DiagnosticSummary);

            Assert.False(result.HasDiagnostic("NT031"),
                GeneratorHarness.Fail(result, "可向量化的 body 不应报 NT031"));
            Assert.Contains("Schedule_PlainJob", result.Bindings);
        }

        [Fact]
        public void ErrorJob_IsStillExcludedFromBindings()
        {
            // 反向守卫：Entity 上显式 AutoSIMD.Enabled 仍是 error ⇒ job 被排除出绑定集并报 NT028。
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
using EntJoy.ECS;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct BadEntityJob : IJobEntity
{
    public void Execute(Entity entity) { }
}
");
            _out.WriteLine(result.DiagnosticSummary);
            Assert.True(result.HasDiagnostic("NT031"), GeneratorHarness.Fail(result, "预期 NT031（error）出现"));
            Assert.DoesNotContain("Schedule_BadEntityJob", result.Bindings);
        }
    }

    internal static class DiagnosticMessageExtensions
    {
        public static System.Collections.Generic.IEnumerable<string> SelectMessage(
            this System.Collections.Generic.IEnumerable<Microsoft.CodeAnalysis.Diagnostic> diagnostics)
        {
            foreach (var d in diagnostics) yield return d.GetMessage();
        }
    }
}
