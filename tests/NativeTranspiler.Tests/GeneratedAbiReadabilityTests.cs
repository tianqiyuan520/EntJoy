using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class GeneratedAbiReadabilityTests
{
    [Fact]
    public void JobContextAbiIsInPrivateInlWithUniqueNamespace()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ReadableAbiJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Input[i] + 1;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var cppPath = Directory.GetFiles(result.OutputDir, "*ReadableAbiJob*.cpp", SearchOption.AllDirectories)
            .Single(path => !path.Contains("_wrapper."));
        var baseName = Path.GetFileNameWithoutExtension(cppPath);
        var cpp = File.ReadAllText(cppPath);
        var abiPath = Path.Combine(Path.GetDirectoryName(cppPath)!, baseName + ".abi.inl");

        Assert.True(File.Exists(abiPath), abiPath);
        Assert.Contains($"#include \"{baseName}.abi.inl\"", cpp);
        Assert.Contains("using __Ctx_ReadableAbiJob_", cpp);
        Assert.DoesNotContain("struct __Ctx_", cpp);
        Assert.DoesNotContain("static_assert(sizeof(__Ctx_", cpp);

        var abi = File.ReadAllText(abiPath);
        Assert.StartsWith("#pragma once", abi);
        Assert.Contains("namespace entjoy_generated::job_ReadableAbiJob_", abi);
        Assert.Contains("struct Context", abi);
        Assert.Contains("static_assert(sizeof(Context)", abi);
        Assert.Contains("offsetof(Context, Input)", abi);
        Assert.Contains("EntJoy::Collections::NativeArrayView<int> Input;", abi);
        Assert.Contains("offsetof(decltype(Context::Input), Length)", abi);
    }

    [Fact]
    public void SameSimpleNameJobsGetDifferentAbiNamespaces()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
namespace First { [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)] public struct SharedNameJob : IJob {
    public NativeArray<int> Output;
    public void Execute() { for (int i = 0; i < Output.Length; i++) Output[i] = 1; }
} }
namespace Second { [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)] public struct SharedNameJob : IJob {
    public NativeArray<int> Output;
    public void Execute() { for (int i = 0; i < Output.Length; i++) Output[i] = 2; }
} }");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var abiPaths = Directory.GetFiles(result.OutputDir, "*SharedNameJob*.abi.inl", SearchOption.AllDirectories)
            .OrderBy(path => path).ToArray();
        Assert.Equal(2, abiPaths.Length);
        var first = File.ReadAllText(abiPaths[0]);
        var second = File.ReadAllText(abiPaths[1]);
        Assert.NotEqual(
            first.Split('\n').Single(line => line.StartsWith("namespace entjoy_generated::job_")),
            second.Split('\n').Single(line => line.StartsWith("namespace entjoy_generated::job_")));
    }

    [Fact]
    public void GeneratedVectorLoopUsesReadableGuardAndTemporaryNames()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ReadableVectorLoopJob : IJob
{
    public NativeArray<float> Input;
    public NativeArray<float> Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Input[i] * 2f + 1f;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("EntJoy::Simd::AutoSimd::ranges_disjoint_or_same_view(__ej_view_Input.Data, __ej_view_Input.Length, __ej_view_Output.Data, __ej_view_Output.Length)", result.Cpp);
        Assert.Contains("const bool arraysDisjoint =", result.Cpp);
        Assert.Contains("const int simdBegin =", result.Cpp);
        Assert.Contains("const int simdEnd =", result.Cpp);
        Assert.Contains("const int vectorEnd =", result.Cpp);
        Assert.Contains("const auto laneBase =", result.Cpp);
        Assert.Contains("for (int simdOffset = simdBegin; simdOffset < vectorEnd; simdOffset += NSIMD_WIDTH)", result.Cpp);
        Assert.Contains("simd_value<int> simdIndex = laneBase + simdOffset;", result.Cpp);
        Assert.DoesNotContain("((uint64_t)__ej_view_Input.Data)", result.Cpp);
    }

    [Fact]
    public void OrdinaryJobUsesTypedArrayPointerWithoutRedundantCast()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.Collections; using EntJoy.JobSystem;
[NativeTranspile]
public unsafe struct ReadableOrdinaryJob : IJobParallelFor
{
    public NativeArray<int> Counts;
    public void Execute(int index)
    {
        int* raw = (int*)Counts.GetUnsafePtr();
        UnsafeUtility.ArrayElementAsRef<int>(raw, index) = 1;
        int* other = (int*)Counts.GetUnsafePtr();
        UnsafeUtility.ArrayElementAsRef<int>(index > 0 ? raw : other, index) = 1;
        UnsafeUtility.ArrayElementAsRef<int>(Counts.GetUnsafePtr(), index) = 1;
    }
}");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("raw[index] = 1;", result.Cpp);
        Assert.Contains("(index > 0 ? raw : other)[index] = 1;", result.Cpp);
        Assert.Contains("__ej_view_Counts.Data[index] = 1;", result.Cpp);
        Assert.DoesNotContain("((int*)__ej_view_Counts.Data)", result.Cpp);
        Assert.DoesNotContain("((int*)raw)", result.Cpp);
        Assert.DoesNotContain("int& __ej_view_Counts.Length", result.Cpp);
    }
}
