using Xunit;

namespace NativeTranspiler.Tests;

public class CppSimdTranslationTests
{
    [Fact]
    public void MathPrecisionIsBoundAtEachCallInUnitySources()
    {
        var result = GeneratorHarness.EmitFor(@"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct FastestJob : IJobParallelFor {
    public NativeArray<float> Input, Output;
    public void Execute(int index) { Output[index] = MathF.Exp(Input[index]); }
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.High)]
public struct HighJob : IJobParallelFor {
    public NativeArray<float> Input, Output;
    public void Execute(int index) { Output[index] = MathF.Exp(Input[index]); }
}
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.IEEE)]
public struct IeeeJob : IJobParallelFor {
    public NativeArray<float> Input, Output;
    public void Execute(int index) { Output[index] = MathF.Exp(Input[index]); }
}");
        foreach (var (file, kernel) in new[] { ("FastestJob", "Fastest"), ("HighJob", "High"), ("IeeeJob", "IEEE") })
        {
            string cpp = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir, $"SharpNative_Job_g_{file}_Execute.cpp"));
            Assert.Contains($"EntJoy::Mathematics::Simd::{kernel}::exp(", cpp);
            Assert.DoesNotContain("#define SIMD_MATH_PRECISION", cpp);
        }
    }

    [Fact]
    public void DefaultCppAndAutoSimdUsePreciseCompilation()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.ECS; using EntJoy.JobSystem;
public struct Value { public float X; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct PreciseChunk : IJobChunk {
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<Value>();
        for (int i = 0; i < values.Length; i++) { var value = values[i]; value.X += 1f; values[i] = value; }
    }
}
[NativeTranspile]
public struct DefaultJob : IJob { public void Execute() { } }
[NativeTranspile(CppMathLib = CppMathLib.fast)]
public struct FastJob : IJob { public void Execute() { } }");
        string cmake = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir, "CMakeLists.txt"));
        var precise = System.Text.RegularExpressions.Regex.Match(cmake, @"set\(PRECISE_CPP_SOURCES([\s\S]*?)\)").Groups[1].Value;
        // 适配函数与实现同 TU：精确编译单元里只有这一个 job 文件，没有独立 adapter。
        Assert.Contains("PreciseChunk_Execute.cpp", precise);
        Assert.DoesNotContain("PreciseChunk_Execute_Adapter", precise);
        Assert.Contains("add_library(NativeTranspiledPrecise OBJECT", cmake);
        Assert.Contains("DefaultJob_Execute.cpp", precise);
        Assert.Contains("FastJob_Execute.cpp", cmake);
        Assert.DoesNotContain("FastJob_Execute.cpp", precise);
    }

    [Fact]
    public void DeterministicFloatingPointOptionMovesFastJobsToPreciseAndDropsFastMathFlags()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem;
[NativeTranspile]
public struct DefaultJob : IJob { public void Execute() { } }
[NativeTranspile(CppMathLib = CppMathLib.fast)]
public struct FastJob : IJob { public void Execute() { } }",
            extraProperties: new System.Collections.Generic.Dictionary<string, string>
            {
                ["build_property.EntJoyDeterministicFloatingPoint"] = "1"
            });

        string cmake = System.IO.File.ReadAllText(System.IO.Path.Combine(result.OutputDir, "CMakeLists.txt"));
        var precise = System.Text.RegularExpressions.Regex.Match(cmake, @"set\(PRECISE_CPP_SOURCES([\s\S]*?)\)").Groups[1].Value;
        Assert.Contains("DefaultJob_Execute.cpp", precise);
        Assert.Contains("FastJob_Execute.cpp", precise);
        Assert.DoesNotContain("/fp:fast", cmake);
        Assert.DoesNotContain("-ffast-math", cmake);
        Assert.Contains("/fp:precise", cmake);
        Assert.Contains("-ffp-contract=off", cmake);
    }

    [Theory]
    [InlineData("Cpp", "Disabled", false)]
    [InlineData("Cpp", "Enabled", false)]
    [InlineData("Ispc", "Disabled", false)]
    [InlineData("Ispc", "Disabled", true)]
        public void BooleanFieldsShareOneExecuteEntry(string backend, string simd, bool tasks)
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(Target = BackendTarget." + backend + ", AutoSIMD = AutoSIMD." + simd
            + ", UseISPC_MT = " + (tasks ? "true" : "false") + @")]
public struct VariantJob : IJobParallelFor {
    public NativeArray<int> Output; public bool First, Second;
    public void Execute(int index) {
        int value = index;
        for (int k = 0; k < 4; k++)
        {
            if (First) value += 1;
            if (Second) value += 2;
        }
        Output[index] = value;
    }
}");
        string entry = tasks ? "VariantJob_Execute_mt" : "VariantJob_Execute";
        Assert.Contains(entry + "(void* __job, int __startIndex, int __count)", result.Cpp);
        if (tasks) Assert.Contains(entry, result.Bindings);
        Assert.DoesNotContain("VariantJob_Execute_false", result.Cpp);
        Assert.DoesNotContain("VariantJob_Execute_true", result.Cpp);
        Assert.DoesNotContain("VariantJob_Execute_Batch", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void BooleanFieldOutsideLoop_DoesNotVariant()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile]
public struct OutsideLoopVariantJob : IJobParallelFor {
    public NativeArray<int> Output; public bool Flag;
    public void Execute(int index) {
        int value = index;
        if (Flag) value += 1;
        Output[index] = value;
    }");
        Assert.DoesNotContain("OutsideLoopVariantJob_Execute_", result.Cpp);
    }
    [Theory]
    [InlineData("end--;")]
    [InlineData("if (i == 2) break;")]
    [InlineData("if (i == 2) return;")]
    public void VaryingReductionWithMutableBoundOrExitUsesMaskLoop(string body)
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct Reduction : IJobParallelFor {
    public NativeArray<int> Starts, Ends, Values, Output;
    public void Execute(int index) {
        int end = Ends[index]; int best = int.MaxValue;
        for (int i = Starts[index]; i < end; i++) {
            int candidate = Values[index] - i;
            if (candidate < best) best = candidate;
            " + body + @"
        }
        Output[index] = best;
    }
}");
        Assert.Contains("SIMD mask-loop", result.Cpp);
        Assert.DoesNotContain("maxIter", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void PointerLocalShadowRetainsLocalSymbol()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile] public unsafe struct Shadow : IJobParallelFor {
    public int* Data; public NativeArray<int> Output;
    public void Execute(int index) { int Data = index + 7; Output[index] = Data; }
}");
        Assert.Contains("__ej_view_Output.Data[index] = Data;", result.Cpp);
        Assert.DoesNotContain("__ej_view_Output.Data[index] = __ej_view_Data.Data;", result.Cpp);
    }

    [Fact]
    public void BoolValuesAndLogicalOperatorsUseTypedMasks()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)] public struct BooleanValues : IJobParallelFor {
    public NativeArray<int> Output; public bool Active;
    public void Execute(int index) {
        bool Active = (index & 1) == 0;
        bool other = index < 3;
        Active = !Active;
        bool result = Active && other;
        bool selected = other ? Active : !Active;
        Output[index] = (result || selected) && (Active == other) ? 11 : 22;
    }
}");
        Assert.DoesNotContain("v_Active.m", result.Cpp);
        Assert.DoesNotContain("v_other.m", result.Cpp);
        Assert.DoesNotContain("broadcast(v_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.Contains("simd_mask Active = ((index & 1) == 0);", result.Cpp);
        Assert.Contains("simd_mask result = (Active & other);", result.Cpp);
        Assert.Contains("simd_mask selected = (((other & Active) | (~(other) & ~Active)));", result.Cpp);
        Assert.Contains(".store(__ej_view_Output.Data + autosimdOffset);", result.Cpp);
    }
}
