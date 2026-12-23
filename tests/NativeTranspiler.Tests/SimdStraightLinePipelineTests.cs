using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLinePipelineTests
    {
        private static SimdStraightLineMethod PipelineFor(string body, out string? rejection)
        {
            const string prefix = "using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;\n[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]\npublic struct StraightLineProbeJob : IJobParallelFor {\n    public NativeArray<int> Output;\n    public void Execute(int index) { ";
            string source = prefix + body + " }\n}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var semanticModel = compilation.GetSemanticModel(tree);
            var lowered = pipeline.TryLower(method, semanticModel);
            rejection = pipeline.RejectionReason;
            Assert.NotNull(lowered);
            return lowered!;
        }

        [Fact]
        public void StraightLinePrintsVectorLocalAndFullWidthStore()
        {
            var method = PipelineFor("int x = index * 3 + 1; Output[index] = x;", out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_value<int> x = ((index * 3) + 1);", text);
        Assert.Contains("x.store(__ej_view_Output.Data + autosimdOffset);", text);
            Assert.DoesNotContain("for (int __l = 0; __l < g_simdWidthInt; ++__l)", text);
        }

        [Fact]
        public void EmptyExecuteLowersToAnEmptyStraightLineBody()
        {
            var pipeline = PipelineFor("", out var rejection);
            Assert.Null(rejection);
            Assert.NotNull(pipeline);
        }

        [Fact]
        public void StraightLineLowersIntLocalAndIndexedStore()
        {
            var pipeline = PipelineFor("int x = index * 3 + 1; Output[index] = x;", out var rejection);
            Assert.NotNull(pipeline);
            Assert.Null(rejection);
        }

        [Fact]
        public void StraightLineLowersBooleanMaskChain()
        {
            var method = PipelineFor(
                "bool Active = (index & 1) == 0; bool other = index < 3; Active = !Active; " +
                "bool result = Active && other; bool selected = other ? Active : !Active; " +
                "Output[index] = (result || selected) && (Active == other) ? 11 : 22;",
                out var rejection);
            Assert.Null(rejection);
            Assert.NotNull(method);
        }

        [Fact]
        public void StraightLineLowersMultiDeclaratorLocalsInSourceOrder()
        {
            var method = PipelineFor("int a = index + 1, b = a * 2; Output[index] = b;", out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_value<int> a = (index + 1);", text);
            Assert.Contains("simd_value<int> b = (a * 2);", text);
        }

        [Fact]
        public void StraightLinePromotesScalarDeclaredInMultiDeclaratorStatement()
        {
            var method = PipelineFor(
                "int best = 0, value = index + 1; if (value > best) best = value; Output[index] = best;",
                out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_value<int> best = simd_value<int>::broadcast(0);", text);
        }

        [Fact]
        public void StraightLineRejectsStoreReadingScalarBeforeLaterPromotion()
        {
            const string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLinePromotionRejectJob : IJobParallelFor {
    public NativeArray<int> Output;
    public void Execute(int index) {
        int sum = 0;
        int limit = (Output[index] & 3) + 1;
        for (int i = 0; i < limit; i++) {
            Output[index + i] = sum;
            sum += i;
        }
        Output[index] = sum;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLinePromotionRejectJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.Null(lowered);
            Assert.Contains("scalar local is read before its later vector promotion", pipeline.RejectionReason);
        }

        [Fact]
        public void StraightLineKeepsPromotionAcrossSequentialUniformBranches()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLinePromotionBranchJob : IJobParallelFor {
    public NativeArray<int> Output;
    public int Mode;
    public void Execute(int index) {
        int best = int.MaxValue;
        int end = 4;
        if (Mode == 0) {
            for (int k = 0; k < end; k++) {
                int candidate = index - k;
                if (candidate < best) best = candidate;
            }
        } else if (Mode == 1) {
            for (int k = 0; k < end; k++) {
                int candidate = index - k;
                if (candidate < best) best = candidate;
            }
        } else {
            best = index;
        }
        Output[index] = best;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StraightLinePromotionBranchJob"));
            var model = compilation.GetSemanticModel(tree);
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, model);

            Assert.True(lowered != null, pipeline.RejectionReason);
            string text = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("simd_value<int> best = simd_value<int>::broadcast(2147483647);", text);
            Assert.DoesNotContain("broadcast(simd_value", text);
        }

        [Fact]
        public void StraightLineUnrollsFixedLoopWithLaneBreak()
        {
            var method = PipelineFor(
                "int sum = index; for (int k = 0; k < 4; k++) { if (k == index % 4) { sum += 100; break; } sum += k + 1; } Output[index] = sum;",
                out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_mask __autosimd_break_lanes_0 = simd_mask::from_bool(false);", text);
            Assert.Contains("__autosimd_guard_", text);
            Assert.Contains("(index % 4)", text);
            Assert.Contains("__autosimd_break_lanes_0 = __autosimd_break_lanes_0 | __autosimd_guard_", text);
        }

        [Fact]
        public void StraightLineUnrollsFixedLoopWithLaneContinue()
        {
            var method = PipelineFor(
                "int sum = index; for (int k = 0; k < 4; k++) { if (k == index % 4) { sum += 100; continue; } sum += k + 1; } Output[index] = sum;",
                out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_mask __autosimd_guard_0 = (k == (index % 4));", text);
            Assert.Contains("sum = blend(sum, (sum + 100), __autosimd_guard_0);", text);
            Assert.Contains("sum = blend(sum, (sum + (k + 1)), ~__autosimd_guard_0);", text);
            Assert.DoesNotContain("__autosimd_break_lanes", text);
        }

        [Fact]
        public void StraightLineLowersUniformThisFieldIfElse()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineBoolShadowJob : IJobParallelFor {
    public NativeArray<int> Output;
    public bool Active;
    public void Execute(int index) {
        if (this.Active) {
            bool Active = (index & 1) == 0;
            Active = !Active;
            bool other = index % 3 == 0;
            bool result = Active && other;
            bool selected = other ? Active : !Active;
            Output[index] = (result || selected) && (Active == other) ? 11 : 22;
        } else Output[index] = -1;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineBoolShadowJob"));
            var model = compilation.GetSemanticModel(tree);
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, model);
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed;
            try { printed = new SimdStraightLineCppPrinter().Print(lowered!); }
            catch (System.Exception exception) { Assert.Fail("Printer threw: " + exception); return; }
            Assert.Contains("if (Active)", printed);
        }

        [Fact]
        public void StraightLineLowersMaskedStoreShape()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineMaskedStoreJob : IJobParallelFor {
    public NativeArray<int> Input, Output, Visits;
    public void Execute(int index) {
        int choice = index;
        Output[index] = -1;
        if ((index & 1) == 0) Output[index] = Input[choice];
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineMaskedStoreJob"));
            var model = compilation.GetSemanticModel(tree);
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, model);
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);
            Assert.Contains("__ej_view_Output.Data[index.lane(__l)] = __ej_view_Input.Data[choice.lane(__l)];", printed);
        }

        [Fact]
        public void StraightLineLowersNumericCastsAndUnsuffixedDoubleLiterals()
        {
            var method = PipelineFor(
                "double d = (double)index * 0.5; float f = (float)d; int back = (int)f; Output[index] = back;",
                out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_value<double> d = (simd_value<double>::from_int<int>(index) * 0.5);", text);
            Assert.Contains("simd_value<float> f = d.to_float();", text);
            Assert.Contains("simd_value<int> back = simd_value<int>::convert(f);", text);
        }

        [Fact]
        public void StraightLineMasksGathersInsideConditionalAndShortCircuitBranches()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineGuardedGatherJob : IJobParallelFor {
    public NativeArray<int> Input, Output;
    public void Execute(int index) {
        int source = Input[index];
        int value = source < 0 ? -1 : Input[source];
        if (source < 2 && Input[source] > 0) value += 5;
        Output[index] = value;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineGuardedGatherJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);

            Assert.Contains("simd_value<int>::gather(__ej_view_Input.Data, source, ~(source < 0))", printed);
            Assert.Contains("simd_value<int>::gather(__ej_view_Input.Data, source, (source < 2))", printed);
        }

        [Fact]
        public void StraightLineLowersGeneralMaskedLoopWithContinueBreakAndUnchecked()
        {
            var method = PipelineFor(
                "int value = index; int result = value; int limit = (value & 7) + 1; " +
                "for (int k = 0; k < limit; k++) { if (k == 2 && (value & 1) == 0) continue; " +
                "result = unchecked(result * 33 + value + k); if (k > 3 && (value & 2) != 0) break; } " +
                "Output[index] = ~result;",
                out var rejection);
            Assert.Null(rejection);
            string text = new SimdStraightLineCppPrinter().Print(method);

            Assert.Contains("simd_value<int> simd_k = simd_value<int>::broadcast(0);", text);
            Assert.Contains("simd_mask __autosimd_guard_", text);
            Assert.Contains("__autosimd_skipped = __autosimd_skipped | __autosimd_control_", text);
            Assert.Contains("__autosimd_lanes = __autosimd_lanes & ~__autosimd_control_", text);
            Assert.Contains("__autosimd_active = __autosimd_active & ~__autosimd_control_", text);
            Assert.Contains("(result ^ simd_value<int>::broadcast(-1))", text);
        }

        [Fact]
        public void StraightLineGathersStructFieldWordsForPairsAndScalars()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
public struct StraightLinePairField { public uint2 Value; public uint Tag; }
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineStructFieldGatherJob : IJobParallelFor {
    public NativeArray<StraightLinePairField> Items;
    public NativeArray<int> Output;
    public void Execute(int index) {
        StraightLinePairField item = Items[index];
        uint2 v = item.Value;
        uint combined = (v.x ^ v.y) + item.Tag;
        if ((combined & 1u) == 0) combined += v.x / 7u;
        Output[index] = (int)combined;
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineStructFieldGatherJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);

            Assert.Contains("simd_value<int>::gather(reinterpret_cast<const int*>(__ej_view_Items.Data), (index * 3))", printed);
            Assert.Contains("simd_value<int>::gather(reinterpret_cast<const int*>(__ej_view_Items.Data), ((index * 3) + 1))", printed);
            Assert.Contains("simd_value<int>::gather(reinterpret_cast<const int*>(__ej_view_Items.Data), ((index * 3) + 2))", printed);
            Assert.Contains("((combined & 1u) == 0)", printed);
        }

        [Fact]
        public void StraightLineLowersPointerAliasDoubleMathAndNamedArguments()
        {
            string source = @"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public unsafe struct StraightLineDoublePointerMathJob : IJobParallelFor {
    public NativeArray<double> Input, Output;
    public NativeArray<int> Integral;
    public void Execute(int index) {
        double* source = (double*)Input.GetUnsafePtr();
        double a = source[index], b = source[index + 1];
        double value = a > b ? a + index : b - (float)index;
        if (a != b && !double.IsNaN(a))
            value = Math.Sqrt(Math.Abs(a)) + Math.Log(newBase: 2.0, a: Math.Abs(b));
        else
            value = -a;
        Output[index] = value;
        Integral[index] = double.IsNaN(a) ? 0 : (int)Math.Clamp(a, -2147483648.0, 2147483647.0);
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public unsafe struct StraightLineDoublePointerMathJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);

        Assert.Contains("simd_value<double> a = simd_value<double>::load(__ej_view_Input.Data + autosimdOffset);", printed);
            Assert.Contains("simd_value<double>::gather(__ej_view_Input.Data, (index + 1), simd_mask::all_true())", printed);
            Assert.Contains("simd_value<double>::from_int<int>(index)", printed);
            Assert.Contains("simd_value<double>::from_float(simd_value<float>(index))", printed);
            Assert.Contains("EntJoy::Mathematics::abs(a)", printed);
            Assert.Contains("EntJoy::Mathematics::isNaN(a)", printed);
            Assert.Contains("EntJoy::Mathematics::clampOrdered<double>(a,", printed);
            Assert.Contains("EntJoy::Mathematics::logBase(", printed);
        }

        [Fact]
        public void StraightLineLowersPairMathRoundingModesAndOrderedIncrementArguments()
        {
            string source = @"using System; using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections; using EntJoy.Mathematics;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLinePairMathAndIncrementJob : IJobParallelFor {
    public NativeArray<float2> Input, Output;
    public NativeArray<int2> IntegralInput, IntegralOutput;
    public void Execute(int index) {
        float2 a = Input[index];
        int2 pair = IntegralInput[index];
        float2 normalized = math.normalize(a);
        float2 bounded = math.min(a, normalized);
        float total = math.length(a) + math.dot(a, normalized);
        float rounded = MathF.Round(digits: 2, x: a.x, mode: MidpointRounding.AwayFromZero)
            + MathF.Round(-a.y, MidpointRounding.ToNegativeInfinity) + MathF.Round(a.x);
        int cursor = index;
        int highest = Math.Max(val2: cursor++, val1: cursor);
        int clamped = math.clamp(pair.y, 5, -5);
        IntegralOutput[index] = new int2(math.abs(pair).x, clamped + (highest - index));
        Output[index] = new float2(total + rounded, bounded.x);
    }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLinePairMathAndIncrementJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var lowered = pipeline.TryLower(method, compilation.GetSemanticModel(tree));
            Assert.True(lowered != null, pipeline.RejectionReason);
            string printed = new SimdStraightLineCppPrinter().Print(lowered!);

            Assert.Contains("EntJoy::Mathematics::normalize(a)", printed);
            Assert.Contains("EntJoy::Mathematics::min(a, normalized)", printed);
            Assert.Contains("EntJoy::Mathematics::length(a)", printed);
            Assert.Contains("EntJoy::Mathematics::dot(a, normalized)", printed);
            Assert.Contains("EntJoy::Mathematics::roundDigitsMode(a.x, 2, 1)", printed);
            Assert.Contains("EntJoy::Mathematics::roundMode(-a.y, 3)", printed);
            Assert.Contains("EntJoy::Mathematics::abs(pair)", printed);
            Assert.Contains("simd_value<int> __autosimd_expr_temp_0 = cursor;", printed);
            Assert.Contains("cursor = (cursor + 1);", printed);
            Assert.Contains("simd_max(__autosimd_expr_temp_0, cursor)", printed);
            Assert.Contains("EntJoy::Mathematics::clamp(pair.y, simd_value<int>::broadcast(5), simd_value<int>::broadcast(-5))", printed);
        }

        [Fact]
        public void UnsupportedStatementReturnsNullWithReason()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineProbeJob : IJobParallelFor {
    public NativeArray<int> Input, Output;
    public void Execute(int index) { while (true) { } }
}";
            var compilation = GeneratorHarness.CreateCompilation(source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("public struct StraightLineProbeJob"));
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "Execute");
            var pipeline = new SimdStraightLinePipeline();
            var semanticModel = compilation.GetSemanticModel(tree);
            var lowered = pipeline.TryLower(method, semanticModel);
            Assert.Null(lowered);
            Assert.Contains("statement WhileStatement is not supported", pipeline.RejectionReason ?? "");
        }

        [Fact]
        public void StraightLineRejectedBatchJobUsesControlFlowFallback()
        {
            string source = @"using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct StraightLineRejectedMarkerJob : IJobParallelFor {
    public NativeArray<int> Output;
    public void Execute(int index) { while (true) { } }
}";
            var result = GeneratorHarness.EmitFor(source);

            Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
            Assert.DoesNotContain("// AutoSIMD: scalar fallback:", result.Cpp);
            Assert.Contains("simd_value<", result.Cpp);
        }
    }
}
