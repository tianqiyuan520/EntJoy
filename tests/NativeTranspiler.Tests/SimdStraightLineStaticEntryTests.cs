using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineStaticEntryTests
    {
        private const string Source = @"
using NativeTranspiler;
using EntJoy.Collections;

public static class StaticLoopProbe
{
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Fill(NativeArray<int> values, int count)
    {
        for (int i = 0; i < count; i++) values[i] = i + 7;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void ReversedFill(NativeArray<int> values, int count)
    {
        for (int i = 0; count > i; i++) values[i] = i + 7;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyAndAdd(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = input[i] + 1;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void StridedFill(NativeArray<int> values, int count)
    {
        for (int i = 1; i <= count; i += 2) values[i] = i + 7;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static int SumWithOffset(NativeArray<int> values, int count)
    {
        int sum = 3;
        for (int i = 0; i < count; i++) sum += values[i];
        return sum * 2;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void RowMinimum(NativeArray<float> input, NativeArray<float> output, int rows)
    {
        for (int h = 0; h < rows; h++)
        {
            float best = float.MaxValue;
            for (int column = 0; column < 17; column++)
                if (input[h * 17 + column] < best) best = input[h * 17 + column];
            output[h] = best;
        }
    }
}
";

        [Fact]
        public void SingleWriteFillLowersToStraightLineStaticLoopWithTail()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticLoopProbe"));
            var model = compilation.GetSemanticModel(tree);
            var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            var method = type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Fill");
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
            bool ok = SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out var code, out var reason);
            Assert.True(ok, reason);
            Assert.Contains("// AutoSIMD: vectorized", code);
            Assert.Contains("int __startIndex = 0;", code);
            Assert.Contains("int __count = count;", code);
            Assert.Contains("simd_value<int> __autosimd_store_value_0 = (index + 7);", code);
            Assert.Contains("values_ptr[index.lane(__l)] = __autosimd_store_value_0.lane(__l);", code);
        Assert.Contains("for (int index = autosimdVectorEnd;", code);
        }

        [Fact]
        public void ReversedRelationalBoundNormalizesThroughRangeFacts()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticLoopProbe"));
            var model = compilation.GetSemanticModel(tree);
            var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            var method = type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "ReversedFill");
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;

            bool ok = SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out var code, out var reason);

            Assert.True(ok, reason);
            Assert.Contains("// AutoSIMD: vectorized", code);
        }

        [Fact]
        public void MultiArrayStaticLoopUsesRuntimeDisjointGuardAndScalarFallback()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticLoopProbe"));
            var model = compilation.GetSemanticModel(tree);
            var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            var method = type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "CopyAndAdd");
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
            Assert.False(SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out _, out var reason));
            Assert.Contains("scalar fallback translator", reason);
            var translator = new NativeTranspiler.Analyzer.CppPointerStatementTranslator(model, symbol, useFastMath: false);
            bool ok = SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out var code, out reason, translator);
            Assert.True(ok, reason);
            Assert.Contains("// AutoSIMD: vectorized", code);
            Assert.Contains("ranges_disjoint", code);
            Assert.Contains("else", code);
        }

        [Fact]
        public void StridedFillLowersToStraightLineStaticLoopWithAffineStrideIndex()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticLoopProbe"));
            var model = compilation.GetSemanticModel(tree);
            var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            var method = type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "StridedFill");
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
            bool ok = SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out var code, out var reason);
            Assert.True(ok, reason);
            Assert.Contains("// AutoSIMD: vectorized", code);
            Assert.Contains("int __count = count >= 1 ? (count - 1) / 2 + 1 : 0;", code);
            Assert.Contains("((index * 2) + 1)", code);
        }

        [Fact]
        public void GeneratedStaticFillTakesTheStraightLinePath()
        {
            var result = GeneratorHarness.EmitFor(Source);
            string path = Directory.GetFiles(result.OutputDir, "*StaticLoopProbe_Fill.cpp", SearchOption.AllDirectories).Single();
            string text = File.ReadAllText(path);

            Assert.Contains("// AutoSIMD: vectorized", text);
            Assert.Contains("int __count = count;", text);
            Assert.DoesNotContain("simdBegin", text);
        }

        [Fact]
        public void GeneratedStaticMultiArrayLoopUsesStraightLineWithDisjointGuard()
        {
            var result = GeneratorHarness.EmitFor(Source);
            string path = Directory.GetFiles(result.OutputDir, "*StaticLoopProbe_CopyAndAdd.cpp", SearchOption.AllDirectories).Single();
            string text = File.ReadAllText(path);

            Assert.Contains("// AutoSIMD: vectorized", text);
            Assert.Contains("ranges_disjoint", text);
            Assert.Contains("ranges_disjoint_or_same_view", text);
            Assert.Contains("else", text);
            Assert.DoesNotContain("simdBegin", text);
            Assert.Contains("simd_value<int>", text);
        }

        [Fact]
        public void StaticIntSumReductionUsesVectorAccumulationAndHorizontalSum()
        {
            var result = GeneratorHarness.EmitFor(Source);
            string path = Directory.GetFiles(result.OutputDir, "*StaticLoopProbe_SumWithOffset.cpp", SearchOption.AllDirectories).Single();
            string text = File.ReadAllText(path);

            Assert.Contains("// AutoSIMD: vectorized (integer sum reduction)", text);
            Assert.Contains("int sum = 3;", text);
            Assert.Contains("simd_value<int> __entjoy_sum_vec = simd_value<int>::broadcast(0);", text);
            Assert.Contains("simd_value<int>::load(values_ptr + __entjoy_sum_offset)", text);
            Assert.Contains("sum = 3 + hsum(__entjoy_sum_vec);", text);
            Assert.Contains("return ", text);
            Assert.DoesNotContain("__ENTJOY_UNSUPPORTED", text);
        }

        [Fact]
        public void RowMinimumStaticLoopLowersThroughStraightLineWithDisjointFallback()
        {
            var compilation = GeneratorHarness.CreateCompilation(Source, out _);
            var tree = compilation.SyntaxTrees.Single(s => s.ToString().Contains("StaticLoopProbe"));
            var model = compilation.GetSemanticModel(tree);
            var type = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
            var method = type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "RowMinimum");
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
            var translator = new NativeTranspiler.Analyzer.CppPointerStatementTranslator(model, symbol, useFastMath: false);
            bool ok = SimdStraightLineStaticLoopGenerator.TryGenerate(method, compilation, symbol,
                NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.Fastest, out var code, out var reason, translator);
            Assert.True(ok, reason);
            Assert.Contains("// AutoSIMD: vectorized", code);
            Assert.Contains("ranges_disjoint", code);
        }
    }
}
