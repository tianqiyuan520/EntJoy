using Microsoft.CodeAnalysis;
using Xunit;

namespace NativeTranspiler.Tests;

public class AutoSimdLoopSwitchTests
{
    [Fact]
    public void VectorLoopCanContainUniformSwitchWithTerminalBreaks()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct LoopSwitchJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            switch (Mode)
            {
                case 0:
                    Output[i] = Input[i] + 1;
                    break;
                default:
                    Output[i] = Input[i] + 2;
                    break;
            }
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("switch (Mode)", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchWithTerminalBreaks()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1: result = value + 3; break;
            case 2: result = -value; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchWithMixedDefaultAndCaseSection()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingMixedDefaultSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1:
            default: result = value + 7; break;
            case 2: result = -value; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchWithRelationalPatternCases()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingRelationalPatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case < 2: result = value + 7; break;
            case >= 2: result = -value; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchWithCompositePatternCases()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingCompositePatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 7)
        {
            case >= 0 and < 2: result = value + 7; break;
            case >= 2 and < 6: result = value * 2; break;
            case not 6: result = value - 3; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchWithWhenGuard()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingWhenGuardSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case >= 2 when value > 0: result = value + 10; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopPromotesConstantAssignedLocalInVaryingSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingConstantSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value & 3)
        {
            case 0: result = 11; break;
            case 1: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int> v_result", result.Cpp);
        Assert.Contains("blend(v_result", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchOnEnumSelector()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public enum SwitchKind { Zero = 0, One = 1, Two = 2 }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingEnumSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        SwitchKind value = (SwitchKind)Input[index];
        int result;
        switch (value)
        {
            case SwitchKind.Zero: result = 11; break;
            case SwitchKind.One: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchOnBoolSelector()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingBoolSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int value = Input[index];
        int result;
        switch (value > 0)
        {
            case true: result = 11; break;
            case false: result = 22; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingSwitchOnByteSelector()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingByteSwitchJob : IJobParallelFor
{
    public NativeArray<byte> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int result;
        switch (Input[index])
        {
            case 0: result = 11; break;
            case 1: result = 22; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUniformSwitchWithPatternCases()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformPatternSwitchJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case < 2: result = Input[i] + 1; break;
                case >= 2 and < 6: result = Input[i] * 2; break;
                default: result = Input[i] - 3; break;
            }
            Output[i] = result;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_uniform_switch_selector_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUniformSelectorWithVaryingGuardPattern()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformSelectorVaryingGuardSwitchJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case < 2 when Input[i] > 0: result = Input[i] + 1; break;
                case < 2: result = Input[i] - 1; break;
                default: result = Input[i] * 2; break;
            }
            Output[i] = result;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.Contains("__switch_matched_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainTypePatternInUniformAndVaryingSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct TypePatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Mode;
    public void Execute(int index)
    {
        int uniformResult;
        switch (Mode)
        {
            case int and < 2: uniformResult = 11; break;
            default: uniformResult = 22; break;
        }
        int varyingResult;
        switch (Input[index])
        {
            case int and < 0: varyingResult = 33; break;
            case int and >= 0: varyingResult = 44; break;
            default: varyingResult = 55; break;
        }
        Output[index] = uniformResult + varyingResult;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_uniform_switch_selector_", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUniformDeclarationPatternSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformDeclarationPatternSwitchJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case int x when x > 2: result = Input[i] + x; break;
                case int y when y <= 2: result = Input[i] - y; break;
                default: result = 7; break;
            }
            Output[i] = result;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("int x = ", result.Cpp);
        Assert.Contains("int y = ", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUniformCompositeDeclarationPatternSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformCompositeDeclarationPatternSwitchJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            int result;
            switch (Mode)
            {
                case int x and int y and > 2: result = Input[i] + x + y; break;
                case int x and int y and <= 2: result = Input[i] - x - y; break;
                default: result = 7; break;
            }
            Output[i] = result;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("int x = ", result.Cpp);
        Assert.Contains(", y = ", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingDeclarationPatternSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingDeclarationPatternSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        int result;
        switch (Input[index] & 3)
        {
            case int x and int y when y > 1: result = Input[index] + x + y; break;
            case int x and int y when y <= 1: result = Input[index] - x - y; break;
            default: result = 99; break;
        }
        Output[index] = result;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_switch_selector_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void ScalarPatternSwitchWithMultipleDeclarationsEmitsBindings()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public static class ScalarPatternSwitchProbe
{
    [NativeTranspile]
    public static void Probe(NativeArray<int> a, int n, int mode)
    {
        switch (mode)
        {
            case int x and int y and > 0: a[0] = x + y; break;
            case int x and int y and <= 0: a[1] = x - y; break;
        }
        switch (n)
        {
            case int p and int q and >= 0: a[2] = p + q; break;
            default: a[3] = 1; break;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("__ej_switch_value_", result.Cpp);
        Assert.Contains(", y = ", result.Cpp);
        Assert.Contains(", q = ", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainConditionalSwitchBreak()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct ConditionalSwitchBreakJob : IJob
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public int Count;
    public int Mode;
    public void Execute()
    {
        for (int i = 0; i < Count; i++)
        {
            switch (Mode)
            {
                case 0:
                    if (Input[i] > 0) break;
                    Output[i] = 11;
                    break;
                case 1:
                    Output[i] = 22;
                    break;
                Output[i] = 99;
            }
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__switch_break_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainVaryingConditionalSwitchBreak()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct VaryingConditionalSwitchBreakJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        switch (Input[index] & 1)
        {
            case 0:
                if (Input[index] > 0) break;
                Output[index] = 11;
                break;
            case 1:
                Output[index] = 22;
                break;
            default:
                Output[index] = 33;
                break;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__switch_break_lanes_", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUintSelectorSwitchWithUnsignedRelationalPattern()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UintSelectorSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        uint value = (uint)Input[index];
        switch (value)
        {
            case 0u: Output[index] = 10; break;
            case 1u: Output[index] = 20; break;
            case > 100u: Output[index] = 30; break;
            default: Output[index] = 40; break;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_gt_u32", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

    [Fact]
    public void VectorLoopCanContainUintBackedEnumSelectorSwitch()
    {
        var result = GeneratorHarness.EmitFor(@"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public enum UintSwitchKind : uint { Zero = 0u, One = 1u, High = 0x80000000u }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UintEnumSelectorSwitchJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        UintSwitchKind value = (UintSwitchKind)(uint)Input[index];
        switch (value)
        {
            case UintSwitchKind.Zero: Output[index] = 10; break;
            case UintSwitchKind.One: Output[index] = 20; break;
            case UintSwitchKind.High: Output[index] = 30; break;
            default: Output[index] = 40; break;
        }
    }
}");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", result.Cpp);
    }

}
