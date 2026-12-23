using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    internal sealed class SimdStraightLineMethod
    {
        public SimdStraightLineMethod(SimdStraightLineStmt[] body) => Body = body;
        public SimdStraightLineStmt[] Body { get; }
    }

    /// <summary>
    /// StraightLine entry. Every schema runs on a fresh statement list and either returns a complete body or
    /// the whole method is rejected with one reason; no partially transformed body escapes.
    /// </summary>
    internal sealed class SimdStraightLinePipeline
    {
        public string? RejectionReason { get; private set; }

        public SimdStraightLineMethod? TryLower(MethodDeclarationSyntax method, SemanticModel? model = null,
            NativeTranspiler.SimdMathPrecision mathPrecision = NativeTranspiler.SimdMathPrecision.Fastest)
        {
            RejectionReason = null;
            if (method.Body == null)
            {
                RejectionReason = "expression-bodied Execute is not supported by StraightLine";
                return null;
            }

            var straightLine = new SimdStraightLine(mathPrecision).Lower(method, model, out var straightReason);
            if (straightLine == null)
            {
                RejectionReason = straightReason ?? "StraightLine lowering rejected the method";
                return null;
            }
            var body = new SimdStraightLineStmt[] { new SimdStraightLineBlock(straightLine) };
            if (!SimdStraightLineValidator.TryValidate(body, out var validationReason))
            {
                RejectionReason = validationReason;
                return null;
            }
            if (!SimdStraightLineDependencies.TryValidate(body, out var dependencyReason))
            {
                RejectionReason = dependencyReason;
                return null;
            }
            return new SimdStraightLineMethod(body);
        }
    }
}
