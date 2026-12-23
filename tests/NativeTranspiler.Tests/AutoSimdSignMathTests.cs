using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdSignMathTests
{
    [Fact]
    public void IntegerMathSignVectorizesWithBlend()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SignJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Sign(Input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("blend(", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void FloatMathSignVectorizesWithNaNGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct FloatSignJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Sign(Input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::sign(", result.Cpp);
        Assert.Contains("sign<float>", result.Cpp);
    }

    [Fact]
    public void LongMathSignStaysScalarAndUsesNativeHelper()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct LongSignJob : IJob
{
    public NativeArray<long> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Math.Sign(Input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("sign<", result.Cpp);
    }

    [Fact]
    public void StaticFloatMathSignVectorizesWithNaNGuard()
    {
        var compilation = GeneratorHarness.CreateCompilation(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticFloatSignProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ApplySignF(NativeArray<float> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Sign(input[i]);
    }
}", out _);
        var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticFloatSignProbe"));
        var model = compilation.GetSemanticModel(tree);
        var type = tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        var method = type.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
        var fallback = new NativeTranspiler.Analyzer.CppPointerStatementTranslator(model, symbol, false);
        bool ok = NativeTranspiler.Analyzer.Simd.StraightLine.SimdStraightLineStaticLoopGenerator.TryGenerate(
            method, compilation, symbol, NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest,
            out var code, out var reason, fallback);
        Assert.True(ok, reason);
        Assert.Contains("// AutoSIMD: vectorized", code);
        Assert.Contains("EntJoy::Mathematics::sign(", code);
        Assert.Contains("__autosimd_no_nan", code);
        Assert.Contains("std::isnan(input_ptr[", code);
    }

    [Fact]
    public void StaticFloatMathSignVectorizesThroughGenerator()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections; using EntJoy.Mathematics;
public static class StaticFloatSignProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ApplySignF(NativeArray<float> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Sign(input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
    }

    [Fact]
    public void BatchFloatMathSignVectorizesWithNaNGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct BatchFloatSignProbeJob : IJobParallelFor
{
    public NativeArray<float> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        Output[index] = Math.Sign(Input[index]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("std::isnan(__ej_view_Input.Data[", result.Cpp);
    }

    [Fact]
    public void IJobFloatMathSignVectorizesWithNaNGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct IJobFloatSignProbeJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Sign(Input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("std::isnan(__ej_view_Input.Data[", result.Cpp);
    }

    [Fact]
    public void IJobDoubleMathSignVectorizesWithNaNGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct IJobDoubleSignProbeJob : IJob
{
    public NativeArray<double> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
            Output[i] = Math.Sign(Input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::sign(", result.Cpp);
    }

    [Fact]
    public void StaticDoubleMathSignVectorizesThroughGenerator()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.Collections;
public static class StaticDoubleSignProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ApplySignD(NativeArray<double> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = Math.Sign(input[i]);
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_no_nan", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::sign(", result.Cpp);
    }
}
