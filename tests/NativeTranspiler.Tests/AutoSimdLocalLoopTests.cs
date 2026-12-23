using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdLocalLoopTests
{
    private static EmitResult Emit(string body) => GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct LocalLoopJob : IJob {
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Count;
    public void Execute() {
        " + body + @"
    }
}");

    [Fact]
    public void LocalLoopBetweenScalarStatementsVectorizes()
    {
        var result = Emit(@"Output[0] = Input[0];
        for (int i = 1; i < Count; i++) Output[i] = Input[i] * 2 + 1;
        Output[Count - 1] += 5;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simdBegin", result.Cpp);
        Assert.Contains("vectorEnd", result.Cpp);
        Assert.Contains("simd_value<", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[0] = __ej_view_Input.Data[0];", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[Count - 1]", result.Cpp);
    }

    [Fact]
    public void MultipleTopLevelLoopsEachVectorizeInOwnScope()
    {
        var result = Emit(@"for (int i = 0; i < Count; i++) Output[i] = Input[i] + 1;
        for (int j = 0; j < Count; j++) Output[j] += Input[j];");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("simdBegin", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ScalarLocalFromPrefixFeedsLocalLoop()
    {
        var result = Emit(@"float scale = Input[0] + 2f;
        for (int i = 1; i < Count; i++) Output[i] = Input[i] * scale;
        Output[Count - 1] = scale;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<", result.Cpp);
        Assert.Contains("float scale =", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void NestedBlockAndConditionalLoopsVectorize()
    {
        var result = Emit(@"int offset = 1;
        {
            for (int i = 0; i < Count; i++) Output[i] = Input[i] + offset;
        }
        if (Count > 0)
        {
            for (int j = 0; j < Count; j++) Output[j] += Input[j];
        }
        else
        {
            Output[0] = 0;
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("if (Count > 0)", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ConditionalDependentLoopStaysScalar()
    {
        var result = Emit(@"if (Count > 0)
        {
            Output[0] = Input[0];
            for (int i = 1; i < Count; i++) Output[i] = Output[i - 1] + Input[i];
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("vectorEnd", result.Cpp);
        Assert.Contains("if (Count > 0)", result.Cpp);
    }

    [Fact]
    public void LocalLoopInsideScalarOuterLoopVectorizes()
    {
        var result = Emit(@"for (int r = 0; r < Count; r++)
        {
            for (int c = 0; c < Count; c++) Output[c] = Input[c] + r;
        }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(1, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("for (int r = 0;", result.Cpp);
        Assert.Contains("simd_value<int>", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void LocalLoopsInsideWhileAndDoBodiesVectorize()
    {
        var result = Emit(@"int rounds = 0;
        while (rounds < Count)
        {
            for (int c = 0; c < Count; c++) Output[c] += Input[c];
            rounds++;
        }
        int k = 0;
        do
        {
            for (int j = 0; j < Count; j++) Output[j] += 1f;
            k++;
        } while (k < Count);");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("while (rounds < Count)", result.Cpp);
        Assert.Contains("while (k < Count);", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void StaticMethodMultiStatementLocalLoopsVectorize()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections;
public static class StaticLocalLoopProbe {
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void FillAfterSetup(NativeArray<float> output, NativeArray<float> input, int count) {
        float bias = 2f;
        {
            for (int i = 0; i < count; i++) output[i] = input[i] + bias;
        }
        if (count > 0) {
            for (int j = 0; j < count; j++) output[j] += bias;
        }
        output[0] += bias;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, result.Cpp.Split("// AutoSIMD: vectorized").Length - 1);
        Assert.Contains("if (count > 0)", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void LocalDependentLoopRemainsScalar()
    {
        var result = Emit(@"Output[0] = Input[0];
        for (int i = 1; i < Count; i++) Output[i] = Output[i - 1] + Input[i];
        Output[Count - 1] += 5;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("vectorEnd", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[i - 1]", result.Cpp);
    }
}
