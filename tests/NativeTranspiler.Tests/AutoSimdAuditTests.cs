using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdAuditTests
{
    private static EmitResult EmitLocalLoop(string body) => GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditLocalLoopJob : IJob {
    public NativeArray<int> Output;
    public int Count;
    public void Execute() {
        " + body + @"
    }
}");

    private static EmitResult EmitParallel(string fields, string body) => GeneratorHarness.EmitFor(
        "using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;\n"
        + "[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]\n"
        + "public struct AuditParallelJob : IJobParallelFor {\n" + fields + "\n"
        + "public void Execute(int index) {\n" + body + "\n}\n}");

    [Fact]
    public void DefaultLiteralInLocalLoopEmitsValidSimdValue()
    {
        var result = EmitLocalLoop("for (int i = 0; i < Count; i++) Output[i] = default;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("= default", result.Cpp);
        Assert.DoesNotContain("n_set1_epi32(default)", result.Cpp);
        Assert.Contains("n_set1_epi32(int{})", result.Cpp);
    }

    [Fact]
    public void UnsupportedSimdExpressionFallsBackToScalar()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public struct AuditValue { public int Number; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditUnsupportedJob : IJob {
    public NativeArray<AuditValue> Output;
    public int Count;
    public void Execute() {
        for (int i = 0; i < Count; i++) Output[i] = default;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[i] = AuditValue{};", result.Cpp);
    }

    [Fact]
    public void ChunkUnsupportedSimdExpressionFallsBackToScalarBody()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.ECS;
public struct AuditChunkValue { public float Value; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditChunkJob : IJobChunk {
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<AuditChunkValue>();
        for (int index = 0; index < values.Length; index++) {
            values[index] = default;
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("simd_value<", result.Cpp);
    }

    [Fact]
    public void TwoArgumentRoundWithDigitsUsesDigitsHelper()
    {
        var result = EmitParallel("public NativeArray<float> Input, Output;",
            "Output[index] = MathF.Round(Input[index], 2);");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("roundDigits(", result.Cpp);
        Assert.DoesNotContain("roundMode(", result.Cpp);
    }

    [Fact]
    public void FloatMathCallUsesResolvedDoubleResultType()
    {
        var result = EmitParallel("public NativeArray<float> Input; public NativeArray<double> Output;",
            "Output[index] = Math.Exp(Input[index]);");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("n_exp_pd", result.Cpp);
        Assert.Contains("simd_value<double>::from_float", result.Cpp);
    }

    [Fact]
    public void DeclaredFloatLocalRoundsLiteralBeforeCast()
    {
        var result = EmitParallel("public NativeArray<int> Output;",
            "float f = 16777217; Output[index] = (int)(f + index * 0);");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("float f = 16777217.0f", result.Cpp);
        Assert.DoesNotContain("int f = 16777217", result.Cpp);
    }

    [Fact]
    public void MaskedIntegerDivisionUsesMaskedGatherAndSafeDivisor()
    {
        var result = EmitParallel("public NativeArray<int> Input, Output;",
            "if (Input[index] != 0) Output[index] = 100 / Input[index];");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("simd_value<int>::gather(__ej_view_Input.Data, index,", result.Cpp);
        Assert.Contains("simd_value<int>::broadcast(1)", result.Cpp);
    }

    [Fact]
    public void MaskedIfElseLocalUpdateKeepsInactiveLanes()
    {
        var result = EmitParallel("public NativeArray<float> Gate, Output;",
            "float acc = 0f; for (int k = 0; k < 4; k++) { "
            + "if (Gate[index] < 0f) continue; if (Gate[index] > 0f) acc += 1f; else acc += 2f; } "
            + "Output[index] = acc;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.Contains("simd_mask", result.Cpp);
    }

    [Fact]
    public void DirectReferenceAdapterDeclaresPointerField()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile]
public unsafe struct AuditPointerFieldJob : IJob {
    public int* Data;
    public NativeArray<int> Output;
    public void Execute() { for (int index = 0; index < Output.Length; index++) Output[index] = Data[index]; }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("auto* Data_ptr = __ctx.Data;", result.Cpp);
    }

    [Fact]
    public void IspcWrapperDeclaresScalarAndArrayFields()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct AuditIspcJob : IJobParallelFor {
    public NativeArray<float> Input, Output;
    public float Scale;
    public void Execute(int index) { Output[index] = Input[index] * Scale; }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Input_ptr = __ctx.Input;", result.Cpp);
        Assert.Contains("Input_length = __ctx.Input_length;", result.Cpp);
        Assert.Contains("Scale_ptr = &__ctx.Scale;", result.Cpp);
    }

    [Fact]
    public void BatchFallbackRejectsJobFieldStateWrites()
    {
        var result = EmitParallel("public NativeArray<int> Output; public int Counter;",
            "Counter++; Output[index] = Counter;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("Counter", result.Cpp);
    }

    [Fact]
    public void OuterScalarLoopDerivedBiasStaysUniform()
    {
        var result = EmitLocalLoop(
            "for (int r = 0; r < 2; r++) { int bias = r + 1; "
            + "for (int c = 0; c < Count; c++) Output[c] = c + bias; }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("v_bias", result.Cpp);
        Assert.Contains("int bias = r + 1;", result.Cpp);
    }

    [Fact]
    public void UniformSwitchFoldsConstantLabels()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditSwitchJob : IJob {
    const int Fast = 1;
    public NativeArray<int> Output;
    public int Count, Mode;
    public void Execute() {
        for (int i = 0; i < Count; i++) {
            switch (Mode) { case Fast: Output[i] = 1; break; default: Output[i] = 0; break; }
        }
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("case 1:", result.Cpp);
        Assert.DoesNotContain("case Fast:", result.Cpp);
    }

    [Fact]
    public void GeneratedViewPrefixAvoidsSourceIdentifierCollision()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditViewCollisionJob : IJob {
    public NativeArray<int> Input, Output;
    public int Count;
    public void Execute() {
        int __ej_view_Input = 1;
        for (int i = 0; i < Count; i++) Output[i] = Input[i] + __ej_view_Input;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("__ej_view__Input", result.Cpp);
        Assert.Contains("__ej_view_Input", result.Cpp);
    }

    [Fact]
    public void GeneratedContextNameAvoidsSourceIdentifierCollision()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditContextCollisionJob : IJob {
    public NativeArray<int> Input, Output;
    public int Count;
    public void Execute() {
        int __ctx = 1;
        for (int i = 0; i < Count; i++) Output[i] = Input[i] + __ctx;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("__ej_view__ctx", result.Cpp);
        Assert.Contains("__ej_view__Output", result.Cpp);
    }

    [Fact]
    public void WholeArrayDefaultAssignmentUsesViewValue()
    {
        var result = EmitParallel("public NativeArray<int> Input, Output;", "Output = default;");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("__ej_view_Output = {};", result.Cpp);
        Assert.DoesNotContain("__ej_view_Output = EntJoy::Collections::NativeArray<int>{}", result.Cpp);
    }

    [Fact]
    public void HelperCallWithNativeArrayFieldUsesViewDataAndLength()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditHelperArrayJob : IJobParallelFor {
    public NativeArray<int> Input, Output;
    public static int Sum(NativeArray<int> values) { return values.Length; }
    public void Execute(int index) { Output[index] = Sum(Input); }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(".Ptr", result.Cpp);
        Assert.Contains("Sum(__ej_view_Input.Data, __ej_view_Input.Length)", result.Cpp);
    }
}
