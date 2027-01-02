using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;
using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {
        /// <summary>
        /// Runs the control-flow lowering over a per-index batch body when straight-line lowering rejects it.
        /// The wrapper is a full-width vector loop over the dispatched range plus the original scalar tail.
        /// Returns are lowered by the shared control-flow generator's per-lane return mask.
        /// </summary>
        private static bool TryAppendBatchControlFlowAutoSimd(MethodDeclarationSyntax methodSyntax,
            SemanticModel semanticModel, INamedTypeSymbol jobStruct, string indexParamName, string scalarBody,
            NumericSettings numeric, bool allowDirectMathGuard, StringBuilder sb, out string? rejectionReason)
        {
            rejectionReason = null;
            if (methodSyntax.Body == null) { rejectionReason = "batch body is missing"; return false; }
            if (!allowDirectMathGuard && SystemMathCall.RequiresScalar(methodSyntax.Body, semanticModel))
            { rejectionReason = "fallible math requires scalar execution"; return false; }
            var facts = SimdSourceFacts.Analyze(methodSyntax.Body, semanticModel, jobStruct);
            if (facts.HasUnsupportedTransfer || facts.WritesJobState)
            { rejectionReason = "batch control flow writes job state or uses unsupported transfer"; return false; }
            var indexParameter = semanticModel.GetDeclaredSymbol(methodSyntax.ParameterList.Parameters[0]);
            if (!SimdBatchDependencies.TryValidate(methodSyntax.Body, semanticModel, jobStruct, indexParameter, out var dependencyReason))
            { rejectionReason = dependencyReason; return false; }

            var identifiers = methodSyntax.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText).ToArray();
            var names = new HashSet<string>(identifiers);
            string Local(string name)
            {
                while (!names.Add(name)) name += "_";
                return name;
            }

            var offset = Local("simdOffset");
            var lanes = Local("simdIndex");
            var laneBase = Local("laneBase");
            var fullWidth = Local("fullWidth");
            var simdEnd = Local("simdEnd");
            var analyzer = new SimdVariableAnalyzer(semanticModel, jobStruct, indexParamName);
            var variables = analyzer.Analyze(methodSyntax);
            if (SimdVectorizability.HasNonVectorizableCall(methodSyntax.Body, analyzer, out var nonVectorizableReason))
            { rejectionReason = nonVectorizableReason ?? "batch body contains a non-vectorizable call"; return false; }
            var generator = new SimdControlFlowGenerator(semanticModel, jobStruct, variables, analyzer,
                indexParamName: indexParamName, simdIndexVar: lanes,
                simdMathPrecision: numeric.SimdMathPrecision, batchOffsetVar: offset, batchLoopVar: offset,
                useNativeArrayViews: true, rejectUnsupportedCalls: true);
            var vectorBody = generator.Generate(methodSyntax.Body);
            if (string.IsNullOrWhiteSpace(vectorBody))
            { rejectionReason = "control-flow lowering produced no vector body"; return false; }
            if (vectorBody.Contains(UnsupportedMarkers.Prefix))
            { rejectionReason = "control-flow lowering produced unsupported markers"; return false; }

            AppendAt(sb, 1, AutoSimdProvenance.RangeLoopHeader);
            AppendAt(sb, 1, $"const bool {fullWidth} = g_simdWidthInt == NSIMD_WIDTH;");
            AppendAt(sb, 1, $"int {simdEnd} = {fullWidth} ? __startIndex + (__count / NSIMD_WIDTH) * NSIMD_WIDTH : __startIndex;");
            AppendAt(sb, 1, $"if ({simdEnd} > __startIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, $"simd_value<int> {laneBase} = simd_value<int>::sequence(0, g_simdWidthInt);");
            AppendAt(sb, 2, $"for (int {offset} = __startIndex; {offset} < {simdEnd}; {offset} += g_simdWidthInt)");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, $"simd_value<int> {lanes} = {laneBase} + {offset};");
            sb.Append(CodeIndent.Shift(vectorBody, 3));
            if (vectorBody.Contains("goto __simd_exit"))
                AppendAt(sb, 3, "__simd_exit: ;");
            AppendAt(sb, 2, "}");
            AppendAt(sb, 1, "}");
            AppendAt(sb, 1, $"for (int {indexParamName} = {simdEnd}; {indexParamName} < __startIndex + __count; ++{indexParamName})");
            AppendAt(sb, 1, "{");
            bool hasReturn = methodSyntax.Body.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Any(statement => statement.Expression == null);
            if (hasReturn) AppendAt(sb, 2, "[&]() {");
foreach (var line in scalarBody.Split('\n'))
{
if (string.IsNullOrWhiteSpace(line)) continue;
AppendAt(sb, hasReturn ? 3 : 2, line.TrimEnd());
}
            if (hasReturn) AppendAt(sb, 2, "}();");
AppendAt(sb, 1, "}");
            return true;
        }

    }
}
