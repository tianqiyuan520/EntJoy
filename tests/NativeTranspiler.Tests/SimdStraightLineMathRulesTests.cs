using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineMathRulesTests
    {
        private const string ProbeSource = @"
using System;
using EntJoy.Mathematics;
public static class MathRulesProbe
{
    public static float Named(float a, float b, float c) => a + b + c;
    public static float Reordered(float x) => Named(c: x * 3f, a: x, b: x * 2f);
    public static float Mixed(float x) => Named(x, c: x * 3f, b: x * 2f);
    public static bool IsNaN(float x) => float.IsNaN(x);
    public static bool IsInfinity(double x) => double.IsInfinity(x);
    public static float SystemMax(float x, float y) => MathF.Max(x, y);
    public static double SystemMin(double x, double y) => Math.Min(x, y);
    public static float CustomMax(float x, float y) => math.max(x, y);
    public static float CustomMin(float x, float y) => math.min(x, y);
    public static float SystemCos(float x) => MathF.Cos(x);
    public static int CustomClamp(int x, int y, int z) => math.clamp(x, y, z);
    public static int Other(object value) => value.GetHashCode();
}
";

        [Fact]
        public void NamedArgumentsAreOrderedByBoundParameterPositions()
        {
            var probe = CreateProbe();
            var args = SimdStraightLineMathRules.OrderedInvocationArguments(probe.Model, probe.Invocation("Reordered"));
            Assert.NotNull(args);
            Assert.Equal(new[] { "a", "b", "c" }, args.Select(argument => argument.NameColon?.Name.Identifier.Text).ToArray());
            Assert.Equal("x", args[0].Expression.ToString());
            Assert.Equal("x * 2f", args[1].Expression.ToString());
            Assert.Equal("x * 3f", args[2].Expression.ToString());

            var mixed = SimdStraightLineMathRules.OrderedInvocationArguments(probe.Model, probe.Invocation("Mixed"));
            Assert.NotNull(mixed);
            Assert.Equal(new[] { null, "b", "c" }, mixed.Select(argument => argument.NameColon?.Name.Identifier.Text).ToArray());
            Assert.Equal("x", mixed[0].Expression.ToString());
            Assert.Equal("x * 2f", mixed[1].Expression.ToString());
            Assert.Equal("x * 3f", mixed[2].Expression.ToString());
        }

        [Fact]
        public void PositionalArgumentsWithoutBoundModelNeedNoReordering()
        {
            var probe = CreateProbe();
            Assert.Null(SimdStraightLineMathRules.OrderedInvocationArguments(probe.Model, probe.Invocation("CustomClamp")));
            Assert.Null(SimdStraightLineMathRules.OrderedInvocationArguments(null, probe.Invocation("Reordered")));
        }

        [Fact]
        public void PredicateClassificationReportsMatchingBaseAndLoweredName()
        {
            var probe = CreateProbe();
            Assert.True(SimdStraightLineMathRules.TryGetPredicateMathCall(probe.Model, probe.Invocation("IsNaN"),
                out var nanBase, out var nanName));
            Assert.Equal(SimdStraightLineBaseKind.Float, nanBase);
            Assert.Equal("isNaN", nanName);
            Assert.True(SimdStraightLineMathRules.TryGetPredicateMathCall(probe.Model, probe.Invocation("IsInfinity"),
                out var infinityBase, out var infinityName));
            Assert.Equal(SimdStraightLineBaseKind.Double, infinityBase);
            Assert.Equal("isInfinity", infinityName);

            Assert.False(SimdStraightLineMathRules.TryGetPredicateMathCall(probe.Model, probe.Invocation("SystemCos"),
                out _, out _));
            Assert.False(SimdStraightLineMathRules.TryGetPredicateMathCall(null, probe.Invocation("IsNaN"), out _, out _));
        }

        [Fact]
        public void MinMaxClassificationAcceptsSystemPairsAndEntJoyNamesOnly()
        {
            var probe = CreateProbe();
            Assert.True(SimdStraightLineMathRules.TryGetMinMaxMathName(probe.Model, probe.Invocation("SystemMax"), out var max));
            Assert.Equal("Max", max);
            Assert.True(SimdStraightLineMathRules.TryGetMinMaxMathName(probe.Model, probe.Invocation("SystemMin"), out var min));
            Assert.Equal("Min", min);
            Assert.True(SimdStraightLineMathRules.TryGetMinMaxMathName(probe.Model, probe.Invocation("CustomMax"), out var customMax));
            Assert.Equal("max", customMax);
            Assert.True(SimdStraightLineMathRules.TryGetMinMaxMathName(probe.Model, probe.Invocation("CustomMin"), out var customMin));
            Assert.Equal("min", customMin);

            Assert.False(SimdStraightLineMathRules.TryGetMinMaxMathName(probe.Model, probe.Invocation("SystemCos"), out _));
            Assert.False(SimdStraightLineMathRules.TryGetMinMaxMathName(null, probe.Invocation("CustomMax"), out _));
        }

        [Fact]
        public void MathSurfaceSeparatesMappedSystemMethodsFromEntJoyAndOtherCalls()
        {
            var probe = CreateProbe();
            Assert.True(SimdStraightLineMathRules.TryClassifyMathCall(probe.Model, probe.Invocation("SystemCos"), out var system));
            Assert.Equal(SimdMathSurface.System, system);
            Assert.True(SimdStraightLineMathRules.TryClassifyMathCall(probe.Model, probe.Invocation("SystemMax"), out var systemMax));
            Assert.Equal(SimdMathSurface.System, systemMax);
            Assert.True(SimdStraightLineMathRules.TryClassifyMathCall(probe.Model, probe.Invocation("CustomClamp"), out var entJoy));
            Assert.Equal(SimdMathSurface.EntJoy, entJoy);
            Assert.True(SimdStraightLineMathRules.TryClassifyMathCall(probe.Model, probe.Invocation("CustomMin"), out var entJoyMin));
            Assert.Equal(SimdMathSurface.EntJoy, entJoyMin);

            Assert.False(SimdStraightLineMathRules.TryClassifyMathCall(probe.Model, probe.Invocation("Other"), out _));
            Assert.False(SimdStraightLineMathRules.TryClassifyMathCall(null, probe.Invocation("SystemCos"), out _));
        }

        private static Probe CreateProbe()
        {
            var compilation = GeneratorHarness.CreateCompilation(ProbeSource, out _);
            string errors = string.Join("\n", compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            Assert.True(string.IsNullOrEmpty(errors), errors);
            var tree = compilation.SyntaxTrees.Single(candidate => candidate.ToString().Contains("class MathRulesProbe", StringComparison.Ordinal));
            var invocations = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().ToDictionary(
                invocation => invocation.Ancestors().OfType<MethodDeclarationSyntax>().First().Identifier.Text,
                invocation => invocation);
            return new Probe(compilation.GetSemanticModel(tree), invocations);
        }

        private sealed class Probe
        {
            internal Probe(SemanticModel model, Dictionary<string, InvocationExpressionSyntax> invocations)
            {
                Model = model;
                Invocations = invocations;
            }

            internal SemanticModel Model { get; }
            internal Dictionary<string, InvocationExpressionSyntax> Invocations { get; }
            internal InvocationExpressionSyntax Invocation(string method) => Invocations[method];
        }
    }
}
