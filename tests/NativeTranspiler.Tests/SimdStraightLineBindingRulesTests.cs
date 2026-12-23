using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Simd.StraightLine;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class SimdStraightLineBindingRulesTests
    {
        private const string ProbeSource = @"
using System;
using EntJoy.Mathematics;
public static class BindingRulesProbe
{
    public static float field;
    public static float2 pair;
    public static float Run(float input, int count, uint mask, double wide, long big, float2 extra)
    {
        float local = input;
        var useLocal = local + field;
        var usePair = pair.x + local;
        var useMethod = MathF.Abs(local);
        return useLocal + usePair + useMethod + count + mask + (float)wide + big;
    }
}
";

        [Fact]
        public void ScalarTypeRulesUseBoundTypesAndPredefinedSyntaxFallback()
        {
            var probe = CreateProbe();
            Assert.True(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.Type("local"), out var local));
            Assert.Equal(SimdStraightLineBaseKind.Float, local);
            Assert.True(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.ParameterType("count"), out var count));
            Assert.Equal(SimdStraightLineBaseKind.Int, count);
            Assert.True(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.ParameterType("mask"), out var mask));
            Assert.Equal(SimdStraightLineBaseKind.UInt, mask);
            Assert.True(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.ParameterType("wide"), out var wide));
            Assert.Equal(SimdStraightLineBaseKind.Double, wide);
            Assert.False(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.ParameterType("big"), out _));
            Assert.False(SimdStraightLineBindingRules.TryGetScalarBase(probe.Model, probe.ParameterType("extra"), out _));

            Assert.True(SimdStraightLineBindingRules.IsInt32Type(probe.Model, probe.ParameterType("count")));
            Assert.False(SimdStraightLineBindingRules.IsInt32Type(probe.Model, probe.ParameterType("mask")));
            Assert.True(SimdStraightLineBindingRules.IsInt32Type(null, probe.ParameterType("count")));
            Assert.True(SimdStraightLineBindingRules.TryGetPredefinedScalarBase(
                null, Assert.IsType<PredefinedTypeSyntax>(probe.Type("local")), out var predefined));
            Assert.Equal(SimdStraightLineBaseKind.Float, predefined);
        }

        [Fact]
        public void DeclaredAndReferencedLocalResolveToSameSymbol()
        {
            var probe = CreateProbe();
            var declared = SimdStraightLineBindingRules.DeclaredLocal(probe.Model, probe.LocalDeclarator);
            Assert.NotNull(declared);
            Assert.Equal("local", declared.Name);
            Assert.Equal(SpecialType.System_Single, declared.Type.SpecialType);

            var referenced = SimdStraightLineBindingRules.BoundLocal(probe.Model, probe.Identifier("local"));
            Assert.True(SymbolEqualityComparer.Default.Equals(declared, referenced));
            Assert.Null(SimdStraightLineBindingRules.DeclaredLocal(null, probe.LocalDeclarator));
            Assert.Null(SimdStraightLineBindingRules.BoundLocal(null, probe.Identifier("local")));
        }

        [Fact]
        public void MemberBindingReturnsFieldsAndMethodsFromTheBoundExpression()
        {
            var probe = CreateProbe();
            var field = Assert.IsAssignableFrom<IFieldSymbol>(SimdStraightLineBindingRules.BoundMember(probe.Model, probe.Identifier("field")));
            Assert.Equal("field", field.Name);
            var method = Assert.IsAssignableFrom<IMethodSymbol>(
                SimdStraightLineBindingRules.BoundMember(probe.Model, probe.Invocation("Abs")));
            Assert.Equal("Abs", method.Name);
            Assert.Null(SimdStraightLineBindingRules.BoundMember(null, probe.Identifier("field")));
        }

        [Fact]
        public void PairFieldBindingResolvesMemberTypeAndRejectsNonMemberAccess()
        {
            var probe = CreateProbe();
            var access = probe.MemberAccess("pair.x");
            Assert.True(SimdStraightLineBindingRules.TryBindPairField(probe.Model, access, out var field));
            Assert.Equal("x", field.Name);
            Assert.Equal("float2", field.ContainingType.Name);
            Assert.False(SimdStraightLineBindingRules.TryBindPairField(probe.Model, probe.Identifier("field"), out _));
            Assert.False(SimdStraightLineBindingRules.TryBindPairField(null, access, out _));
        }

        private static Probe CreateProbe()
        {
            var compilation = GeneratorHarness.CreateCompilation(ProbeSource, out _);
            string errors = string.Join("\n", compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            Assert.True(string.IsNullOrEmpty(errors), errors);
            var tree = compilation.SyntaxTrees.Single(candidate => candidate.ToString().Contains("class BindingRulesProbe", System.StringComparison.Ordinal));
            var root = tree.GetRoot();
            return new Probe(compilation.GetSemanticModel(tree), root);
        }

        private sealed class Probe
        {
            internal Probe(SemanticModel model, SyntaxNode root)
            {
                Model = model;
                Root = root;
            }

            internal SemanticModel Model { get; }
            internal SyntaxNode Root { get; }
            internal VariableDeclaratorSyntax LocalDeclarator =>
                Root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(variable => variable.Identifier.Text == "local");
            internal TypeSyntax Type(string variableName) =>
                Root.DescendantNodes().OfType<VariableDeclarationSyntax>()
                    .Single(declaration => declaration.Variables.Any(variable => variable.Identifier.Text == variableName)).Type;
            internal TypeSyntax ParameterType(string parameterName) =>
                Root.DescendantNodes().OfType<ParameterSyntax>().Single(parameter => parameter.Identifier.Text == parameterName).Type!;
            internal IdentifierNameSyntax Identifier(string name) =>
                Root.DescendantNodes().OfType<IdentifierNameSyntax>().First(identifier => identifier.Identifier.Text == name);
            internal InvocationExpressionSyntax Invocation(string methodName) =>
                Root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(invocation => invocation.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.Text == methodName);
            internal MemberAccessExpressionSyntax MemberAccess(string source) =>
                Root.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Single(access => access.ToString() == source);
        }
    }
}
