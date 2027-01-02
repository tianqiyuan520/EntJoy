using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>Fail-closed regressions for the full-framework AutoSIMD audit findings.</summary>
    public class AutoSimdAuditFixTests
    {
        private static string BatchJob(string fields, string body) => @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AuditJob : IJobParallelFor
{
    " + fields + @"
    public void Execute(int index)
    {
        " + body + @"
    }
}";

        private static EmitResult Emit(string fields, string body)
            => GeneratorHarness.EmitFor(BatchJob(fields, body));

        [Theory]
        [InlineData("Output[index / 2] += 1;")]
        [InlineData("int j = index / 2; Output[j] += 1;")]
        [InlineData("Output[index >> 1] = Output[index >> 1] + 1;")]
        public void NonInjectiveReadModifyWriteFallsBackToScalar(string body)
        {
            var result = Emit("public NativeArray<int> Output;", body);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain(".lane(0)", result.Cpp);
        }

        [Fact]
        public void AffineInjectiveReadModifyWriteStillVectorizes()
        {
            var result = Emit("public NativeArray<int> Output;", "Output[index * 2] += 1;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void NonAffineUnconditionalWriteWriteFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Output;",
                "Output[index] = 1; Output[index + (index & 1) + 1] = 2;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void StructLocalCrossIndexWriteBackFallsBackToScalar()
        {
            var result = GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
public struct CountedValue { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StructLocalProbeJob : IJobParallelFor
{
    public NativeArray<CountedValue> A;
    public void Execute(int index)
    {
        CountedValue value = A[index];
        value.Count++;
        A[index + 1] = value;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void StructLocalSameIndexWriteBackStillVectorizes()
        {
            var result = GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
public struct CountedValue { public int Count; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StructLocalSameIndexJob : IJobParallelFor
{
    public NativeArray<CountedValue> A;
    public void Execute(int index)
    {
        CountedValue value = A[index];
        value.Count++;
        A[index] = value;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        }

        [Fact]
        public void PointerAliasCrossIndexDependencyFallsBackInsteadOfSilentMiscompile()
        {
            var result = Emit("public NativeArray<int> Output;",
                "int* p = (int*)Output.GetUnsafePtr(); Output[index + 1] = p[index];");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void PointerLocalWriteUsesSourceViewAndNoUndefinedPtrSymbol()
        {
            var result = Emit("public NativeArray<int> Output;",
                "int* p = (int*)Output.GetUnsafePtr(); p[index] = p[index] + 1;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("p_ptr", result.Cpp);
        }

        [Fact]
        public void PointerAliasAcrossFieldsStillGetsRuntimeAliasGuard()
        {
            var result = Emit("public NativeArray<int> Input, Output;",
                "int* input = (int*)Input.GetUnsafePtr(); int* output = (int*)Output.GetUnsafePtr(); output[index + 1] = input[index];");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("__autosimd_aliases_ok", result.Cpp);
            Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(", result.Cpp);
        }

        [Fact]
        public void StaticAbsGuardArrayWrittenInLoopFallsBackToScalar()
        {
            var result = GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.Collections;
public static class StaticAbsWriteProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Run(NativeArray<int> a, NativeArray<int> c, int n)
    {
        for (int i = 0; i < n; i++)
        {
            a[i] = int.MinValue;
            c[i] = Math.Abs(a[i]);
        }
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("__autosimd_no_abs_overflow", result.Cpp);
        }

        [Fact]
        public void BatchAbsGuardWithAnotherWrittenFieldUsesStrictDisjointGuard()
        {
            var result = Emit("public NativeArray<int> Input, Other, Output;",
                "Other[index] = int.MinValue; Output[index] = Math.Abs(Input[index]);");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("__autosimd_aliases_ok", result.Cpp);
            Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(", result.Cpp);
        }

        [Fact]
        public void BatchNativeListAliasGetsRuntimeGuard()
        {
            var result = Emit("public NativeList<int> A, B;", "B[index + 1] = A[index];");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("__autosimd_aliases_ok", result.Cpp);
            Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(", result.Cpp);
            Assert.Contains("A.Ptr", result.Cpp);
            Assert.Contains("B.Ptr", result.Cpp);
        }

        [Fact]
        public void BatchHelperCallWithoutVaryingArgFallsBackInsteadOfRunningOncePerBlock()
        {
            var result = GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
public static class AuditHelper
{
    public static int Calls;
    public static void Bump() { Calls++; }
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct HelperCallProbeJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        AuditHelper.Bump();
        Output[index] = index;
    }
}");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UnsuffixedDecimalUintLiteralGetsUSuffix()
        {
            var result = Emit("public uint U; public NativeArray<int> Output;",
                "Output[index] = (int)(U * 2147483648);");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("2147483648u", result.Cpp);
        }

        [Theory]
        [InlineData("int")]
        [InlineData("double")]
        public void NegativeIntMinLiteralVectorizesWithSignedValue(string elementType)
        {
            var result = Emit($"public NativeArray<{elementType}> Output;",
                "Output[index] = -2147483648;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("-2147483648u", result.Cpp);
            Assert.Contains("-2147483647 - 1", result.Cpp);
        }

        [Fact]
        public void NegativeIntMinLiteralInControlFlowPathUsesSignedConstant()
        {
            var result = Emit("public int Gate; public NativeArray<int> Output;",
                "int k = 0; int value = 0; while (k < Gate) { value = -2147483648; k++; } Output[index] = value;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("-2147483648u", result.Cpp);
            Assert.Contains("-2147483647 - 1", result.Cpp);
        }

        [Fact]
        public void NegativeIntMinLiteralWithLongDestinationFallsBackToSignedScalarCast()
        {
            var result = Emit("public NativeArray<long> Output;",
                "Output[index] = -2147483648;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("-2147483648u", result.Cpp);
            Assert.Contains("-(long long)(2147483648u)", result.Cpp);
        }

        [Theory]
        [InlineData("for (int j = 0; j < Counts[index]; j++) Output[j] += 1;")]
        [InlineData("for (int j = index / 2; j < Counts[index]; j++) Output[j] += 1;")]
        [InlineData("for (int j = index & ~1; j < Counts[index]; j++) Output[j] += 1;")]
        public void MaskLoopWithNonInjectiveStartFallsBackToScalar(string body)
        {
            var result = Emit("public NativeArray<int> Counts, Output;", body);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain(".lane(0)", result.Cpp);
        }

        [Fact]
        public void MaskLoopWithIndexStartStillVectorizes()
        {
            var result = Emit("public NativeArray<int> Output;",
                "for (int j = index; j <= index; j++) Output[j] += 1;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: scalar fallback:", result.Cpp);
        }

        [Fact]
        public void MaskLoopNonInjectiveCounterMultiWriteFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Counts, Output;",
                "for (int i = 0; i < Counts[index]; i++) { Output[index + i] = i; Output[index] = 100 + i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void SiblingMaskLoopsWithSameCounterNameFallBackInsteadOfMasking()
        {
            var result = Emit("public NativeArray<int> Counts, Output, Other;",
                "for (int i = 0; i < Counts[index]; i++) Output[i] += 1; " +
                "for (int i = index * 8; i < Counts[index]; i++) Other[i] = 0;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UniformLoopWithNonZeroStartFallsBackToScalarForCounterIndexedWrites()
        {
            var result = Emit("public NativeArray<int> Output;",
                "for (int i = 3; i < 10; i++) { Output[index * 8 + i] = i; Output[index * 8 + i + 5] = i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void GuardedNonAffineWritePairFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Gate, Output;",
                "if (Gate[index] != 0) Output[index + (index & 1) + 1] = index; Output[index + 2] = 9;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void IntegerDivisionByVariableDivisor_UsesGuardedScalarPath()
        {
            // Contract: integer / and % can throw in C# (zero divisor, signed minimum / -1).
            // Vector lowering has no exception path, so an unproven divisor stays on the guarded scalar path.
            var result = Emit("public NativeArray<int> Input, Output, Mod;",
                "Output[index] = 100 / Input[index]; Mod[index] = 100 % Input[index];");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("EntJoy::Arithmetic::Divide<int>", result.Cpp);
            Assert.Contains("EntJoy::Arithmetic::Remainder<int>", result.Cpp);
        }

        [Fact]
        public void IntegerDivisionByNonzeroConstantStillVectorizes()
        {
            var result = Emit("public NativeArray<int> Input, Output, Mod;",
                "Output[index] = Input[index] / 2; Mod[index] = Input[index] % 2;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void MaskLoopFiniteTripCountAllowsCounterOffsetScatter()
        {
            var result = Emit("public NativeArray<int> Output;",
                "for (int i = index; i < index + 8; i++) Output[index * 8 + i] = i;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("// SIMD mask-loop:", result.Cpp);
        }

        [Fact]
        public void MaskLoopUnknownTripCountRejectsCounterOffsetScatter()
        {
            var result = Emit("public NativeArray<int> Counts, Output;",
                "for (int i = 0; i < Counts[index]; i++) Output[index * 8 + i] = i;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void MaskLoopUnboundedDisjointIterationStrideStillVectorizes()
        {
            var result = Emit("public NativeArray<int> Counts, Output;",
                "for (int i = 0; i < Counts[index]; i++) Output[index + i * 8] = i;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("// SIMD mask-loop:", result.Cpp);
        }

        [Fact]
        public void MaskLoopCounterIndexWithUnknownTripCountFallsBack()
        {
            var result = Emit("public NativeArray<int> Counts, Output;",
                "for (int i = index; i < Counts[index]; i++) Output[i] = 1;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void BatchControlFlowRuntimeTripScatterFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Starts, Output;",
                "int limit = Starts[index]; for (int i = 0; i < limit; i++) { if (i == 2) continue; Output[index * 8 + i] = i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void BatchControlFlowRuntimeStrideWriteFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Output; public int Stride;",
                "int stride = Stride; for (int i = 0; i < 4; i++) { if (i == 1) continue; Output[index * stride + i] = i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UncheckedRuntimeStrideScatterFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Output; public int Stride;",
                "int stride = Stride; for (int i = 0; i < 4; i++) { if (i == 1) continue; Output[unchecked(index * stride + i)] = i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void ArrayLookupWriteIndexInLoopFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Counts, Lookup, Output;",
                "for (int i = 0; i < Counts[index]; i++) Output[Lookup[i]] = i;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UniformFieldWriteIndexFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Output; public int Stride;",
                "Output[Stride] = index;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UniformArrayLookupWriteIndexFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Slots, Output;",
                "Output[Slots[0]] = index;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void NonAffineSelectWriteIndexFallsBackToScalar()
        {
            var result = Emit("public NativeArray<int> Output; public int Gate;",
                "int slot = Gate > 0 ? index : 0; Output[slot] = 1;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void MaskLoopFiniteTripCountOverlappingWritePairFallsBack()
        {
            var result = Emit("public NativeArray<int> Output;",
                "for (int i = index; i < index + 8; i++) { Output[index * 8 + i] = i; Output[index * 8 + i + 9] = i; }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void SiblingSafeMaskLoopsWithSameCounterNameBothVectorize()
        {
            var result = Emit("public NativeArray<int> Counts, Output, Other;",
                "for (int i = 0; i < Counts[index]; i++) Output[index + i * 8] = i; " +
                "for (int i = 0; i < Counts[index]; i++) Other[index + i * 8] = i;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("// SIMD mask-loop:", result.Cpp);
        }

        [Fact]
        public void UintLiteralArithmeticAndBitwiseComparisonUseVectorOperators()
        {
            var result = Emit(
                "public NativeArray<uint> Input;\n    public NativeArray<uint> Output;",
                "uint x = Input[index]; uint a = unchecked(x * 13u + 215u); " +
                "uint b = unchecked((x ^ 4700u) + (a & 134u)); " +
                "uint d = ((b & 184u) != 0u) ? unchecked(b + x) : unchecked(b - x); " +
                "Output[index] = d;");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("n_cmp_ne_epi32", result.Cpp);
        }

    }
}
