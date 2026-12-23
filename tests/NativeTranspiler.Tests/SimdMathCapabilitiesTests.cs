using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NativeTranspiler.Analyzer.Common;
using Xunit;

namespace NativeTranspiler.Tests;

public class SimdMathCapabilitiesTests
{
    private static (SyntaxNode root, SemanticModel model) Compile(string source)
    {
        var compilation = GeneratorHarness.CreateCompilation(source, out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        return (tree.GetRoot(), compilation.GetSemanticModel(tree));
    }

    [Fact]
    public void ClassifiesMappedMathAndSupportsVaryingOperands()
    {
        var (root, model) = Compile(@"using System;
public static class MathProbe
{
    private static int Helper(int value) => value;
    public static void Run(int i, long l, float f)
    {
        Math.Sign(i);
        Math.Abs(l);
        MathF.Sqrt(f);
        Helper(i);
    }
}");
        var methods = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Where(method => method != null).ToArray();

        Assert.Equal(new[] { "Sign", "Abs", "Sqrt", "Helper" }, methods.Select(method => method!.Name));
        Assert.Equal(new[] { true, true, true, false }, methods.Select(SimdMathCapabilities.IsMapped));
        Assert.Equal(new[] { true, false, true, false }, methods.Select(SimdMathCapabilities.SupportsVaryingOperand));
    }

    [Fact]
    public void ClassifiesFallibleMathArguments()
    {
        var (root, model) = Compile(@"using System;
public static class MathFallibilityProbe
{
    public static void Run(float f)
    {
        Math.Abs(-1);
        Math.Abs(int.MinValue);
        Math.Sign(1);
        Math.Sign(f);
    }
}");
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => model.GetOperation(invocation)).OfType<IInvocationOperation>().ToArray();

        Assert.Equal(new[] { false, true, false, true },
            calls.Select(SimdMathCapabilities.CanThrow));
    }

    [Fact]
    public void CentralTableOwnsMathLibraryAndKernelNames()
    {
        Assert.True(SimdMathCapabilities.UsesMathLibrary("Sin"));
        Assert.False(SimdMathCapabilities.UsesMathLibrary("Abs"));
        Assert.Equal("EntJoy::Mathematics::Simd::High::sin",
            SimdMathCapabilities.CppVectorKernel("Sin", NativeTranspiler.Analyzer.NativeTranspiler.SimdMathPrecision.High));
    }

    [Fact]
    public void VectorizableEntJoyMathCallRequiresTheBoundMathType()
    {
        var (root, model) = Compile(@"using EntJoy.Mathematics;
public static class NamedMathHelpers { public static int abs(int value) => value < 0 ? -value : value; }
public static class NamedMathProbe
{
    public static int Library(int value) => math.abs(value);
    public static int Local(int value) => NamedMathHelpers.abs(value);
}");
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .ToArray();
        var library = calls.Single(method => method!.ContainingType?.Name == "math");
        var local = calls.Single(method => method!.ContainingType?.Name == "NamedMathHelpers");

        Assert.True(SimdMathCapabilities.IsEntJoyMathCall(library));
        Assert.False(SimdMathCapabilities.IsEntJoyMathCall(local));
    }
}
