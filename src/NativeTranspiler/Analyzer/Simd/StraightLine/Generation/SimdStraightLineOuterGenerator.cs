using System.Text;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>StraightLine outer entry: converts, validates, prints and wraps one complete StraightLine method, or rejects it.</summary>
    internal static class SimdStraightLineOuterGenerator
    {
        public static bool TryGenerate(MethodDeclarationSyntax methodSyntax, SemanticModel semanticModel,
            INamedTypeSymbol? jobStruct, string indexParamName, string scalarRemainderBody,
            NativeTranspiler.SimdMathPrecision mathPrecision,
            out string code, out string? rejectionReason)
        {
            code = "";
            rejectionReason = null;
            if (jobStruct == null)
            {
                rejectionReason = "job struct was not resolved";
                return false;
            }
            var pipeline = new SimdStraightLinePipeline();
            var method = pipeline.TryLower(methodSyntax, semanticModel, mathPrecision);
            if (method == null)
            {
                rejectionReason = pipeline.RejectionReason ?? "AutoSIMD straight-line lowering rejected the method";
                return false;
            }
            string body;
            string overlapBody;
            try
            {
                var overlap = CanOverlapTail(method);
                body = new SimdStraightLineCppPrinter().Print(method);
            overlapBody = overlap ? new SimdStraightLineCppPrinter().Print(method, $"{indexParamName} < autosimdVectorEnd") : "";
            }
            catch (System.Exception exception)
            {
                rejectionReason = "AutoSIMD straight-line printer: " + exception.Message;
                return false;
            }
            if (string.IsNullOrWhiteSpace(body))
            {
                rejectionReason = "AutoSIMD straight-line printing produced an empty body";
                return false;
            }
            bool hasReturn = methodSyntax.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Any(statement => statement.Expression == null) == true;
            code = Wrap(body, overlapBody, indexParamName, scalarRemainderBody, overlapBody.Length != 0, hasReturn);
            return true;
        }

        /// <summary>Overlap tail is safe only for straight-line vector stores whose arrays are not read by the body.</summary>
        private static bool CanOverlapTail(SimdStraightLineMethod method)
        {
            var stores = new System.Collections.Generic.HashSet<SimdStraightLineCollection>();
            var reads = new System.Collections.Generic.HashSet<SimdStraightLineCollection>();
            var sawStore = false;
            bool Analyze(System.Collections.Generic.IEnumerable<SimdStraightLineStmt> statements)
            {
                foreach (var statement in statements)
                {
                    if (statement is SimdStraightLineBlock block && !Analyze(block.Statements)) return false;
                    else if (statement is SimdStraightLineBlock) continue;
                    if (statement is SimdStraightLineDeclaration declaration)
                    {
                        if (declaration.Initializer == null || !CollectReads(declaration.Initializer, reads)) return false;
                        continue;
                    }
                    if (statement is SimdStraightLineAssign assign && assign.Target is SimdStraightLineElementAccess target && target.Type.IsVector)
                    {
                        stores.Add(target.Collection);
                        sawStore = true;
                        if (!CollectReads(target.Index, reads) || !CollectReads(assign.Value, reads)) return false;
                        continue;
                    }
                    return false;
                }
                return true;
            }
            if (!Analyze(method.Body) || !sawStore) return false;
            foreach (var store in stores)
                if (reads.Contains(store)) return false;
            return true;
        }

        private static bool CollectReads(SimdStraightLineExpr expression,
            System.Collections.Generic.HashSet<SimdStraightLineCollection> reads)
        {
            switch (expression)
            {
                case SimdStraightLineLiteral:
                case SimdStraightLineName:
                    return true;
                case SimdStraightLineUnary unary:
                    return CollectReads(unary.Operand, reads);
                case SimdStraightLineBinary binary:
                    return CollectReads(binary.Left, reads) && CollectReads(binary.Right, reads);
                case SimdStraightLineConvert convert:
                    return CollectReads(convert.Operand, reads);
                case SimdStraightLineGather gather:
                    reads.Add(gather.Collection);
                    return CollectReads(gather.Index, reads) && (gather.ActiveMask == null || CollectReads(gather.ActiveMask, reads));
                case SimdStraightLineScalarLoad load:
                    reads.Add(load.Collection);
                    return CollectReads(load.Index, reads);
                case SimdStraightLineSelect select:
                    return CollectReads(select.Mask, reads) && CollectReads(select.WhenTrue, reads) && CollectReads(select.WhenFalse, reads);
                case SimdStraightLineElementAccess element:
                    reads.Add(element.Collection);
                    return CollectReads(element.Index, reads);
                case SimdStraightLineBroadcast broadcast:
                    return CollectReads(broadcast.Operand, reads);
                case SimdStraightLineMathMinMax minMax:
                    return CollectReads(minMax.Left, reads) && CollectReads(minMax.Right, reads);
                case SimdStraightLineMathCall call:
                    return CollectReads(call.Argument, reads);
                case SimdStraightLineTieredMathCall call:
                    return CollectArguments(call.Arguments, reads);
                case SimdStraightLineFunctionCall call:
                    return CollectArguments(call.Arguments, reads);
                case SimdStraightLinePairConstruct construct:
                    return CollectReads(construct.X, reads) && CollectReads(construct.Y, reads);
                case SimdStraightLineLaneExtract extract:
                    return CollectReads(extract.Vector, reads);
                default:
                    return false;
            }
        }

        private static bool CollectArguments(SimdStraightLineExpr[] arguments,
            System.Collections.Generic.HashSet<SimdStraightLineCollection> reads)
        {
            foreach (var argument in arguments)
                if (!CollectReads(argument, reads)) return false;
            return true;
        }

        private static string Wrap(string body, string overlapBody, string indexParamName, string scalarRemainderBody,
            bool overlapTail, bool hasReturn)
        {
            var sb = new StringBuilder();
            AppendAt(sb, 1, AutoSimdProvenance.RangeLoopHeader);
            AppendAt(sb, 1, "const bool autosimdFullWidth = g_simdWidthInt == NSIMD_WIDTH;");
            AppendAt(sb, 1, "int autosimdVectorEnd = autosimdFullWidth ? __startIndex + (__count / NSIMD_WIDTH) * NSIMD_WIDTH : __startIndex;");
            AppendAt(sb, 1, "if (autosimdVectorEnd > __startIndex)");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "simd_value<int> autosimdLaneBase = simd_value<int>::sequence(0, g_simdWidthInt);");
            AppendAt(sb, 2, $"for (int autosimdOffset = __startIndex; autosimdOffset < autosimdVectorEnd; autosimdOffset += g_simdWidthInt)");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, $"simd_value<int> {indexParamName} = autosimdLaneBase + autosimdOffset;");
            sb.Append(CodeIndent.Shift(body, 3));
            AppendAt(sb, 2, "}");
            AppendAt(sb, 1, "}");
            if (overlapTail)
            {
                AppendAt(sb, 1, "// AutoSIMD overlap-tail: recompute the tail in the last full-width vector; finished lanes are masked");
                AppendAt(sb, 1, "if (autosimdFullWidth && __count >= g_simdWidthInt && autosimdVectorEnd < __startIndex + __count)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"simd_value<int> {indexParamName} = simd_value<int>::sequence(__startIndex + __count - g_simdWidthInt, g_simdWidthInt);");
                sb.Append(CodeIndent.Shift(overlapBody, 2));
                AppendAt(sb, 1, "}");
            }

            if (overlapTail)
            {
                AppendAt(sb, 1, "if (!autosimdFullWidth || __count < g_simdWidthInt)");
                AppendAt(sb, 1, "{");
            }
            int loopIndent = overlapTail ? 2 : 1;
            AppendAt(sb, loopIndent, $"for (int {indexParamName} = autosimdVectorEnd; {indexParamName} < __startIndex + __count; ++{indexParamName})");
            AppendAt(sb, loopIndent, "{");
            if (hasReturn) AppendAt(sb, loopIndent + 1, "[&]() {");
            foreach (var line in scalarRemainderBody.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                AppendAt(sb, loopIndent + (hasReturn ? 2 : 1), line.TrimEnd());
            }
            if (hasReturn) AppendAt(sb, loopIndent + 1, "}();");
            AppendAt(sb, loopIndent, "}");
            if (overlapTail) AppendAt(sb, 1, "}");
            return sb.ToString();
        }
    }
}
