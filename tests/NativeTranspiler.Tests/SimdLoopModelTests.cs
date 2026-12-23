using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using Xunit;

namespace NativeTranspiler.Tests;

public class SimdLoopModelTests
{
    private const string Header = @"using EntJoy.Collections;
public struct ModelProbe {
    public NativeArray<int> A;
    public NativeArray<int> B;
    public NativeArray<int> Output;
    public int Count;
";

    private static (SimdLoopModel model, ForStatementSyntax loop, SemanticModel semanticModel) Analyze(
        string body, bool requireSameIndex = false)
    {
        var compilation = GeneratorHarness.CreateCompilation(Header + body + "\n}", out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var loop = tree.GetRoot().DescendantNodes().OfType<ForStatementSyntax>().Single();
        var semanticModel = compilation.GetSemanticModel(tree);
        var model = SimdLoopModel.Analyze(loop, semanticModel, requireSameIndex);
        Assert.NotNull(model);
        return (model, loop, semanticModel);
    }

    [Fact]
    public void RecordsStorageReadsAndOnlyPairsThatNeedGuards()
    {
        var (model, _, _) = Analyze(@"
    public void Execute() {
        for (int i = 0; i < Count; i++) Output[i] = A[i] + B[i];
    }");

        Assert.Equal(3, model.Buffers.Count);
        var output = model.Buffers.Single(buffer => buffer.Name == "Output");
        Assert.True(output.IsWritten);
        Assert.Single(output.Accesses);
        Assert.True(output.Accesses[0].IsWritten);
        Assert.False(output.Accesses[0].IsRead);
        var input = Assert.Single(model.Buffers.Single(buffer => buffer.Name == "A").Accesses);
        Assert.True(input.IsRead);
        Assert.False(input.IsWritten);
        Assert.False(model.Buffers.Single(buffer => buffer.Name == "B").IsWritten);
        Assert.Equal(2, model.AliasGuards.Count);
        Assert.All(model.AliasGuards, guard => Assert.True(guard.SameViewSafe));
        Assert.DoesNotContain(model.AliasGuards, guard =>
            guard.Left.Name == "A" && guard.Right.Name == "B" || guard.Left.Name == "B" && guard.Right.Name == "A");
    }

    [Fact]
    public void RecordsAccessOrderInsideOneStorage()
    {
        var (model, _, _) = Analyze(@"
    public void Execute() {
        for (int i = 0; i < Count; i++) A[i] = A[i] + 1;
    }");

        var a = model.Buffers.Single(buffer => buffer.Name == "A");
        Assert.Equal(2, a.Accesses.Count);
        Assert.True(a.Accesses[0].IsWritten);
        Assert.False(a.Accesses[0].IsRead);
        Assert.False(a.Accesses[1].IsWritten);
        Assert.True(a.Accesses[1].IsRead);
        Assert.Empty(model.AliasGuards);
    }

    [Fact]
    public void CompoundAssignmentIsBothReadAndWrite()
    {
        var (model, _, _) = Analyze(@"
    public void Execute() {
        for (int i = 0; i < Count; i++) A[i] += 1;
    }");

        var access = Assert.Single(Assert.Single(model.Buffers).Accesses);
        Assert.True(access.IsRead);
        Assert.True(access.IsWritten);
    }

    [Fact]
    public void DifferentInjectiveIndexRequiresStrictDisjointGuard()
    {
        var (model, _, _) = Analyze(@"
    public void Execute() {
        for (int i = 0; i < Count; i++) Output[i] = A[i + 1];
    }");

        var guard = Assert.Single(model.AliasGuards);
        Assert.False(guard.SameViewSafe);
        Assert.Equal("i + 1", model.Buffers.Single(buffer => buffer.Name == "A").IndexText);
    }

    [Fact]
    public void RejectsInconsistentSelfIndexAsCarriedDependency()
    {
        var compilation = GeneratorHarness.CreateCompilation(Header + @"
    public void Execute() {
        for (int i = 1; i < Count; i++) A[i] = A[i - 1] + 1;
    }
}", out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var loop = tree.GetRoot().DescendantNodes().OfType<ForStatementSyntax>().Single();
        var semanticModel = compilation.GetSemanticModel(tree);

        Assert.Null(SimdLoopModel.Analyze(loop, semanticModel));
    }

    [Fact]
    public void StaticStridedSameIndexSharesStorageIdentityAndGuardObligation()
    {
        var compilation = GeneratorHarness.CreateCompilation(@"using EntJoy.Collections;
public struct StaticModelProbe {
    public static void Copy(NativeArray<int> input, NativeArray<int> output, int count) {
        for (int i = 0; i < count; i += 2) output[i] = input[i];
    }
}", out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var semanticModel = compilation.GetSemanticModel(tree);
        var methodSymbol = (IMethodSymbol)semanticModel.GetDeclaredSymbol(method);
        var loop = method.DescendantNodes().OfType<ForStatementSyntax>().Single();
        var counter = semanticModel.GetDeclaredSymbol(loop.Declaration.Variables[0]);
        var arrays = methodSymbol.Parameters
            .Where(parameter => parameter.Name is "input" or "output")
            .Cast<ISymbol>()
            .ToArray();

        Assert.Null(SimdLoopModel.Analyze(loop, semanticModel));
        Assert.NotNull(counter);
        var guard = Assert.Single(SimdLoopModel.AnalyzeStaticAliases(loop, counter, semanticModel, arrays));
        Assert.True(guard.SameViewSafe);
    }

    [Fact]
    public void JobStateWriteFactDoesNotTreatLocalsAsJobState()
    {
        var compilation = GeneratorHarness.CreateCompilation(Header + @"
    public void Execute() {
        int local = 0;
        local++;
        Count = local;
    }
}", out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var semanticModel = compilation.GetSemanticModel(tree);
        var methodSymbol = semanticModel.GetDeclaredSymbol(method);

        Assert.True(SimdSourceFacts.WritesJobState(method.Body, semanticModel, methodSymbol.ContainingType));
        Assert.False(SimdSourceFacts.WritesJobState(
            method.Body.Statements[0], semanticModel, methodSymbol.ContainingType));
    }

    [Fact]
    public void CandidateFactsAdmitReturnsAndRecordJobStateWrites()
    {
        var compilation = GeneratorHarness.CreateCompilation(Header + @"
    public void Execute() {
        if (Count > 0) return;
        Count = 1;
    }
}", out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var semanticModel = compilation.GetSemanticModel(tree);
        var methodSymbol = (IMethodSymbol)semanticModel.GetDeclaredSymbol(method);

        var facts = SimdSourceFacts.Analyze(method.Body, semanticModel, methodSymbol.ContainingType);
        Assert.False(facts.HasUnsupportedTransfer);
        Assert.True(facts.WritesJobState);
    }

    [Fact]
    public void GeneralSimdBatchReturnRetiresVectorLanesAndEndsOnlyCurrentScalarIndex()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralReturnBatchJob : IJobParallelFor
{
    public NativeArray<int> Starts, Output;
    public void Execute(int index)
    {
        int sum = 0;
        int limit = Starts[index];
        int baseIndex = index * 6;
        for (int i = 0; i < limit; i++)
        {
            Output[baseIndex + i] = sum;
            sum += i;
            if (sum > 4) return;
        }
        Output[baseIndex + 5] = -777;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("= __finished_lanes_", result.Cpp);
        Assert.Contains("__autosimd_scalar_returned_index: ;", result.Cpp);
        Assert.DoesNotContain("[&]() {", result.Cpp);
    }

    [Fact]
    public void GeneralSimdPromotesAccumulatorAcrossVaryingLoopAndDefinesUnrolledReturnExit()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralUniformOuterReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output;
    public int Stride;
    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int baseIndex = index * Stride;
        for (int i = 0; i < 3; i++)
        {
            for (int k = 0; k < limit; k++)
            {
                Output[baseIndex + total] = total;
                total++;
                if (total == 5) return;
            }
        }
        Output[baseIndex + Stride - 1] = -777;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int> v_total = 0;", result.Cpp);
        Assert.Contains("__simd_exit: ;", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.DoesNotContain("[&]() {", result.Cpp);
    }

    [Fact]
    public void GeneralSimdWhileReturnPromotesLoopStateAndFiltersAfterLoop()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralWhileReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output;
    public int Stride;
    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int k = 0;
        int baseIndex = index * Stride;
        while (k < limit)
        {
            Output[baseIndex + total] = total;
            total++;
            k++;
            if (total == 5) return;
        }
        Output[baseIndex + Stride - 1] = -777;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int> v_k = 0;", result.Cpp);
        Assert.Contains("simd_value<int> v_total = 0;", result.Cpp);
        Assert.Contains("simd_mask __after_while_lanes_", result.Cpp);
        Assert.DoesNotContain("[&]() {", result.Cpp);
    }

    [Fact]
    public void GeneralSimdDoWhileReturnKeepsPerLaneContinuationMask()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralDoReturnJob : IJobParallelFor
{
    public NativeArray<int> Limits, Output;
    public int Stride;
    public void Execute(int index)
    {
        int limit = Limits[index];
        int total = 0;
        int k = 0;
        int baseIndex = index * Stride;
        do
        {
            Output[baseIndex + total] = total;
            total++;
            k++;
            if (total == 5) return;
        } while (k < limit);
        Output[baseIndex + Stride - 1] = -777;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("simd_value<int> v_total = 0;", result.Cpp);
        Assert.Contains("__do_active_lanes_", result.Cpp);
        Assert.Matches(@"while\(__do_active_lanes_\d+\.any_true\(\)\);", result.Cpp);
        Assert.Contains("simd_mask __after_do_lanes_", result.Cpp);
        Assert.DoesNotContain("[&]() {", result.Cpp);
    }

    [Fact]
    public void GeneralSimdUniformLoopDirectReturnFiltersLaterUnrolledIterations()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralUniformDirectReturnJob : IJobParallelFor
{
    public NativeArray<int> StopAt, Output;
    public int Stride;
    public void Execute(int index)
    {
        int total = 0;
        int baseIndex = index * Stride;
        for (int i = 0; i < 4; i++)
        {
            Output[baseIndex + total] = total + 100 + i;
            total++;
            if (StopAt[index] == i) return;
        }
        Output[baseIndex + Stride - 1] = -777;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__finished_lanes_", result.Cpp);
        Assert.Contains("__simd_exit: ;", result.Cpp);
        Assert.DoesNotContain("[&]() {", result.Cpp);
    }

    [Fact]
    public void GeneralSimdVectorizesStructFieldIncrementWithEarlyReturn()
    {
        var result = GeneratorHarness.EmitFor(@"
using NativeTranspiler;
using EntJoy.JobSystem;
using EntJoy.Collections;

public struct CountedValue { public int Count; }

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct GeneralFieldIncrementJob : IJobParallelFor
{
    public NativeArray<CountedValue> Items;
    public void Execute(int index)
    {
        var value = Items[index];
        for (int k = 0; k < 3; k++)
        {
            if (value.Count == index) return;
            value.Count++;
        }
        Items[index] = value;
    }
}");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("// AutoSIMD: vectorized", result.Cpp);
        Assert.Contains("__autosimd_struct_0_Count", result.Cpp);
        Assert.Contains("__autosimd_finished_lanes", result.Cpp);
        Assert.Contains("reinterpret_cast<int*>(__ej_view_Items.Data)[index.lane(__l)]", result.Cpp);
        Assert.DoesNotContain("// AutoSIMD: scalar fallback:", result.Cpp);
    }
}
