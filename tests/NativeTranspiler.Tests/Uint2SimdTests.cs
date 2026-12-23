using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

/// <summary>
/// uint2 在 IJobParallelFor 走 StraightLine：向量体用 int2 寄存器承载 bit pattern，分量无符号运算走 helper，余量保持标量语义。
/// </summary>
public class Uint2SimdTests
{
    [Fact]
    public void ParallelForPairArray_UsesStraightLinePairRegistersAndScalarRemainder()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct Uint2ParallelJob : IJobParallelFor {
    public NativeArray<uint2> Input;
    public NativeArray<int> Output;
    public void Execute(int index) {
        uint2 a = Input[index];
        uint2 b = a * 2u;
        Output[index] = (int)(b.x + (a.y / 3u));
    }
}");

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
        Assert.DoesNotContain("n_extract_lane_epi32(__gi_", result.Cpp);
        Assert.Contains("simd_value<EntJoy::Mathematics::int2> a = simd_value<EntJoy::Mathematics::int2>::gather(reinterpret_cast<const EntJoy::Mathematics::int2*>(__ej_view_Input.Data), index);", result.Cpp);
        Assert.Contains("simd_div_u32(a.y, 3u)", result.Cpp);
        Assert.DoesNotContain("simd_value<EntJoy::Mathematics::uint2>", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::uint2 a = __ej_view_Input.Data[index];", result.Cpp);
        Assert.Contains("EntJoy::Mathematics::uint2 b = a * 2u;", result.Cpp);
        Assert.Contains("__ej_view_Output.Data[index] = (int)(b.x + (a.y / 3u));", result.Cpp);
    }
}
