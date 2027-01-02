using Xunit;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// Regression set for fail-closed AutoSIMD semantics. These cases previously either
    /// emitted lane-0-only vector code or accepted cross-lane writes without a guard.
    /// </summary>
    public class AutoSimdCorrectnessRegressionTests
    {
        private static string Batch(string fields, string body) => @"
using System;
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RegressionJob : IJobParallelFor
{
    " + fields + @"
    public void Execute(int index)
    {
        " + body + @"
    }
}";

        private static EmitResult Emit(string fields, string body) => GeneratorHarness.EmitFor(Batch(fields, body));

        private static EmitResult EmitChunk(string fields, string body) => GeneratorHarness.EmitFor(@"
using System;
using NativeTranspiler;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;

public struct RegressionChunkValue : IComponentData { " + fields + @" }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct RegressionChunkJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<RegressionChunkValue>();
        " + body + @"
    }
}");

        [Fact]
        public void LocalArrayAliasFallsBackInsteadOfVectorizingLaneZero()
        {
            var result = Emit("public NativeArray<int> Output;", "var o = Output; o[index] += 1;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain(".lane(0)", result.Cpp);
        }

        [Fact]
        public void UnsignedRightShiftUsesLogicalShiftInBothVectorAndScalarPaths()
        {
            var result = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index] = Input[index] >>> 1;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("logical_right_shift(", result.Cpp);
            Assert.Contains("EntJoy::Mathematics::unsignedRightShift(", result.Cpp);
            Assert.DoesNotContain(">>>", result.Cpp);
        }

        [Fact]
        public void OverlappingWritesAreRejected()
        {
            var result = Emit("public NativeArray<int> Output;",
                "Output[index] = index; Output[index + 1] = 1000 + index;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void ReadAgainstEveryLaterWriteIsChecked()
        {
            var result = Emit("public NativeArray<int> Output; public NativeArray<int> Other;",
                "Other[index] = Output[index]; Output[index] = 1; Output[index + 1] = 1000 + index;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void UniformIndexVaryingStoreIsRejected()
        {
            var result = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[0] = Input[index];");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
        }

        [Fact]
        public void DifferentIndexFieldAliasGetsStrictRuntimeGuard()
        {
            var result = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index + 1] = Input[index];");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("__autosimd_aliases_ok", result.Cpp);
            Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint(", result.Cpp);
            Assert.DoesNotContain("ranges_disjoint_or_same_view(", result.Cpp);
        }

        [Fact]
        public void SameIndexFieldAliasUsesSameViewGuard()
        {
            var result = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index] = Input[index] + 1;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(", result.Cpp);
        }

        [Fact]
        public void EntryMathGuardIsRejectedWhenTheScannedArrayIsWrittenInTheLoop()
        {
            var result = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Input[index] = int.MinValue; Output[index] = Math.Abs(Input[index]);");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.DoesNotContain("__autosimd_no_abs_overflow", result.Cpp);
            Assert.Contains("absSigned<int>", result.Cpp);
        }

        [Fact]
        public void UnsignedIntegerToFloatUsesUnsignedConversion()
        {
            var result = Emit("public NativeArray<uint> Input; public NativeArray<float> Output;",
                "Output[index] = Input[index] * 0.5f;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("simd_convert_u32_to_float(", result.Cpp);
        }

        [Fact]
        public void MixedUnsignedSignedComparisonFallsBackToScalarLongSemantics()
        {
            var result = Emit(
                "public NativeArray<uint> Input; public NativeArray<int> Other; public NativeArray<int> Output;",
                "Output[index] = Input[index] == Other[index] ? 1 : 0;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("(long long)(unsigned int)", result.Cpp);
        }

        [Fact]
        public void MaskedUintStoreUsesTheIntRegisterRepresentation()
        {
            var result = Emit("public NativeArray<uint> Flags; public NativeArray<uint> Output;",
                "if (Flags[index] != 0) Output[index] = 7u;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("simd_value<int>", result.Cpp);
            Assert.DoesNotContain("simd_value<unsigned int>", result.Cpp);
        }

        [Fact]
        public void CustomIndexParameterNameSurvivesLocalShadowing()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ShadowJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int slot)
    {
        int index = slot + 1;
        Output[slot] = Input[index];
    }
}");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("simd_value<int> slot = autosimdLaneBase + autosimdOffset;", result.Cpp);
            Assert.DoesNotContain("simd_value<int> index = (index + 1)", result.Cpp);
        }

        [Fact]
        public void FloatRemainderUsesVectorFmodSemantics()
        {
            var result = Emit(
                "public NativeArray<float> Input; public NativeArray<float> Divisor; public NativeArray<float> Output;",
                "Output[index] = Input[index] % Divisor[index];");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("std::fmod(", result.Cpp);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        }

        [Fact]
        public void UintVariableRightShiftUsesLogicalShift()
        {
            var result = Emit(
                "public NativeArray<uint> Input; public NativeArray<int> Shift; public NativeArray<uint> Output;",
                "Output[index] = Input[index] >> Shift[index];");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("logical_right_shift(", result.Cpp);
            Assert.DoesNotContain("simd_shr_u32(", result.Cpp);
        }

        [Fact]
        public void UniformLeftRemainderAndShiftBroadcastTheLeftOperand()
        {
            var remainder = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index] = 100 % Input[index];");
            var shift = Emit("public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index] = 1 << Input[index];");

            Assert.Contains("// AutoSIMD: scalar fallback:", remainder.Cpp);
            Assert.Contains("EntJoy::Arithmetic::Remainder<int>", remainder.Cpp);
            Assert.Contains("// AutoSIMD: vectorized", shift.Cpp);
            Assert.Contains("simd_value<int>::broadcast(1)", shift.Cpp);
        }

        [Theory]
        [InlineData("Output[index] = (int)(Input[index] + Other[index]);")]
        [InlineData("Output[index] = (int)(Input[index] / Other[index]);")]
        [InlineData("Output[index] = (int)(Input[index] % Other[index]);")]
        public void MixedUnsignedSignedArithmeticFallsBackToScalarLongSemantics(string body)
        {
            var result = Emit(
                "public NativeArray<int> Input; public NativeArray<uint> Other; public NativeArray<int> Output;",
                body);

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.True(result.Cpp.Contains("(long long)")
                || result.Cpp.Contains("EntJoy::Arithmetic::Divide<long long>")
                || result.Cpp.Contains("EntJoy::Arithmetic::Remainder<long long>"));
        }

        [Fact]
        public void LongCompoundDivisionFallsBackToScalar()
        {
            var result = Emit(
                "public NativeArray<int> Input; public NativeArray<int> Output;",
                "long value = Input[index]; value /= 2; Output[index] = (int)value;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("entjoy_div_assign(value, 2)", result.Cpp);
        }

        [Fact]
        public void LongLocalsArraysAndCastsFallBackToScalar()
        {
            var local = Emit(
                "public NativeArray<int> Input; public NativeArray<long> Output;",
                "long value = Input[index]; value = value * 3L + 5L; Output[index] = value;");
            var array = Emit(
                "public NativeArray<long> Input; public NativeArray<long> Output;",
                "Output[index] = Input[index];");
            var cast = Emit(
                "public NativeArray<int> Input; public NativeArray<int> Output;",
                "Output[index] = (int)((long)Input[index] * 3L);");

            Assert.Contains("// AutoSIMD: scalar fallback:", local.Cpp);
            Assert.Contains("long long value", local.Cpp);
            Assert.Contains("// AutoSIMD: scalar fallback:", array.Cpp);
            Assert.Contains("// AutoSIMD: scalar fallback:", cast.Cpp);
        }

        [Fact]
        public void LongFieldWithVaryingInputFallsBackToScalar()
        {
            var result = Emit(
                "public long Limit; public NativeArray<int> Input; public NativeArray<long> Output;",
                "Output[index] = Limit + Input[index];");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("Limit + __ej_view_Input.Data[index]", result.Cpp);
        }

        [Fact]
        public void UnsupportedVaryingIntegerTypeFallsBackToScalar()
        {
            var result = Emit(
                "public NativeArray<int> Input; public NativeArray<int> Output;",
                "nint value = Input[index]; value += 1; Output[index] = (int)value;");
            var array = Emit(
                "public NativeArray<nint> Input; public NativeArray<nint> Output;",
                "Output[index] = Input[index];");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("intptr_t value", result.Cpp);
            Assert.Contains("// AutoSIMD: scalar fallback:", array.Cpp);
        }

        [Fact]
        public void MaskedEmptyGatherUsesMaskedLoad()
        {
            var result = Emit(
                "public NativeArray<int> Input; public NativeArray<int> Gate; public NativeArray<int> Output;",
                "Output[index] = Gate[index] != 0 ? Input[index % 3] : 0;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("simd_value<int>::gather(__ej_view_Input.Data, (", result.Cpp);
            Assert.DoesNotContain("simd_value<int>::gather(__ej_view_Input.Data, simd_min", result.Cpp);
        }

        [Fact]
        public void ChunkMaskedTernaryDivisionWithRuntimeDivisorUsesGuardedScalarPath()
        {
            var result = EmitChunk(
                "public int Divisor; public int Result;",
                "for (int i = 0; i < values.Length; i++) values[i].Result = values[i].Divisor != 0 ? 100 / values[i].Divisor : 0;");

            Assert.Contains("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("EntJoy::Arithmetic::Divide<int>", result.Cpp);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        }

        [Fact]
        public void UniformMixedComparisonUsesLongSemanticsEvenInsideVectorLoop()
        {
            var result = Emit("public uint U; public int I; public NativeArray<int> Output;",
                "if (U == I) Output[index] = 1;");

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("((long long)((unsigned int)(U)) == (long long)(I))", result.Cpp);
        }

        [Fact]
        public void ChunkAbsGuardArrayWrittenBeforeReadFallsBackToScalar()
        {
            var result = EmitChunk("public int Value; public int Result;",
                "for (int i = 0; i < values.Length; i++) { values[i].Value = int.MinValue; values[i].Result = Math.Abs(values[i].Value); }");

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.DoesNotContain("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("__autosimd_no_abs_overflow", result.Cpp);
        }
    }
}
