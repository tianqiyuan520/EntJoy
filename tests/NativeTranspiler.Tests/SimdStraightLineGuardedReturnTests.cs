using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineGuardedReturnTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GuardedScatterProbeJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;
    public int Limit;
    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        int found = 0;
        int baseIndex = index * Limit;
        for (int i = start; i < end; i++)
        {
            int value = Values[i];
            if (value > 0)
            {
                Output[baseIndex + found] = value;
                found++;
                if (found == Limit) return;
            }
        }
    }
}
";

        [Fact]
        public void MultiStatementMaskIfUpdatesScatterAndRetiresReturnedLanes()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct GuardedScatterProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("& ~__autosimd_finished_lanes;", printed);
            Assert.Contains("simd_mask __autosimd_guard_0 = (value > 0);", printed);
            Assert.Contains("__autosimd_lanes & ~__autosimd_skipped", printed);
            Assert.Contains("& __autosimd_guard_0", printed);
            Assert.Contains("__ej_view_Output.Data[(baseIndex + found).lane(__l)] = value.lane(__l);", printed);
            Assert.Contains("found = blend(found, (found + 1),", printed);
            Assert.Contains("__autosimd_finished_lanes = __autosimd_finished_lanes |", printed);
            Assert.Contains("__autosimd_active = (__autosimd_active & ~", printed);
            Assert.Contains("__autosimd_lanes = (__autosimd_lanes & ~", printed);
        }

        [Fact]
        public void NestedLoopAndElseIfReturnsUseUnifiedLaneRetirement()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NestedReturnFlowJob : IJobParallelFor
{
    public NativeArray<int> Starts, Ends, Values, Output;
    public int Limit;
    public void Execute(int index)
    {
        int start = Starts[index];
        int end = Ends[index];
        int found = 0;
        int baseIndex = index * Limit;
        for (int i = start; i < end; i++)
        {
            int value = Values[i];
            for (int k = 0; k < 3; k++)
            {
                if (value == k + 2) return;
            }
            if (value > 0)
            {
                found++;
                if (found == Limit)
                {
                    Output[baseIndex + found - 1] = value;
                    return;
                }
                Output[baseIndex + found - 1] = value * 2;
            }
            else if (value < -3)
            {
                return;
            }
        }
        Output[baseIndex + Limit - 1] = -777;
    }
}
");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("__autosimd_finished_lanes = __autosimd_finished_lanes |", result.Cpp);
            Assert.DoesNotContain("[&]() {", result.Cpp);
        }

        [Fact]
        public void EmptyStatementsAndTopLevelReturnUseLaneRetirement()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct EmptyReturnJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public void Execute(int index)
    {
        ;
        if (Output[index] < 0) return;
        ;;
        Output[index] = Output[index] * 2; ;
    }
}
");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("__autosimd_finished_lanes = __autosimd_finished_lanes |", result.Cpp);
            Assert.DoesNotContain("[&]() {", result.Cpp);
        }

        [Fact]
        public void UniformBranchReturnUsesSameLaneRetirement()
        {
            var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct UniformBranchReturnJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public int Mode;
    public void Execute(int index)
    {
        if (Mode > 0)
        {
            Output[index * 3] = 123;
            return;
        }
        else
        {
            Output[index * 3 + 1] = 456;
        }
        Output[index * 3 + 2] = 789;
    }
}
");
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.Contains("if (Mode > 0)", result.Cpp);
            Assert.Contains("__autosimd_finished_lanes = __autosimd_finished_lanes |", result.Cpp);
            Assert.DoesNotContain("[&]() {", result.Cpp);
        }

        [Fact]
        public void MultiStatementElseBranchesInsideMaskedLoopUseGenericGuardScope()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GuardedSideEffectProbeJob : IJobParallelFor
{
    public NativeArray<int> Limits, Input, Output;
    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int count = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < limit; i++)
        {
            int value = Input[i];
            if ((value & 1) == 0)
            {
                Output[baseIndex + i] = value;
                total += value;
                count++;
            }
            else
            {
                Output[baseIndex + i] = -value;
                total -= value;
                count += 2;
            }
        }
        Output[baseIndex + 7] = total + count;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct GuardedSideEffectProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("__autosimd_guard_0", printed);
            Assert.Contains("total = blend(total,", printed);
            Assert.Contains("count = blend(count,", printed);
            Assert.Contains("(total - value)", printed);
            Assert.Contains("(count + 2)", printed);
        }

        [Fact]
        public void NestedSingleArmInsideMaskedLoopUsesGenericGuardScope()
        {
            const string source = @"using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GuardedNestedProbeJob : IJobParallelFor
{
    public NativeArray<int> Limits, Input, Output;
    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int count = 0;
        int baseIndex = index * 8;
        for (int i = 0; i < limit; i++)
        {
            int value = Input[i];
            if ((value & 2) == 0)
            {
                if (value > 0)
                {
                    Output[baseIndex + i] = value;
                    total += value;
                    count++;
                }
            }
        }
        Output[baseIndex + 7] = total + count;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct GuardedNestedProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("__autosimd_guard_0", printed);
            Assert.Contains("__autosimd_guard_1", printed);
            Assert.Contains("total = blend(total,", printed);
            Assert.Contains("count = blend(count,", printed);
        }
    }
}
