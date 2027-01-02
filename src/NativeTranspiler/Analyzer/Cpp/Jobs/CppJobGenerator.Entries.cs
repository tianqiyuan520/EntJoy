using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {

        // 只有整个 Execute 体就是一个受稳定边界保护的 if，才能缩短外层循环。
        // 保留原始条件，让 C++ 编译器消除重复比较，不做生成文本替换。
        private static string GetElementLoopEnd(INamedTypeSymbol job, SemanticModel model,
            MethodDeclarationSyntax method, string indexName)
        {
            const string originalEnd = "__startIndex + __count";
            if (method.Body?.Statements.Count != 1
                || method.Body.Statements[0] is not IfStatementSyntax guard || guard.Else != null)
                return originalEnd;
            ExpressionSyntax first = guard.Condition;
            while (first is BinaryExpressionSyntax conjunction && conjunction.IsKind(SyntaxKind.LogicalAndExpression))
                first = conjunction.Left;
            if (first is not BinaryExpressionSyntax comparison || !comparison.IsKind(SyntaxKind.LessThanExpression)
                || comparison.Left is not IdentifierNameSyntax index
                || model.GetDeclaredSymbol(method.ParameterList.Parameters[0]) is not IParameterSymbol indexParameter
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(index).Symbol, indexParameter)
                || model.GetSymbolInfo(comparison.Right).Symbol is not IFieldSymbol field
                || field.IsStatic || field.IsVolatile || field.Type.SpecialType != SpecialType.System_Int32
                || !SymbolEqualityComparer.Default.Equals(field.ContainingType, job))
                return originalEnd;
            var nodes = method.Body.DescendantNodes().ToArray();
            if (HasIndirectJobFieldWrites(job, model, nodes) || GetFieldLoopUse(job, model).Written.Contains(field))
                return originalEnd;
            return $"std::min({originalEnd}, {field.Name})";
        }

        /// <summary>发标量逐元素循环。体内有 `return;` 时把体包成立即调用 lambda（`return` 只退 lambda）。</summary>
        private static void EmitElementLoop(StringBuilder sb, string indexParamName, string loopEnd,
            string body, bool anyReturn)
        {
            AppendAt(sb, 1, $"for (int {indexParamName} = __startIndex; {indexParamName} < {loopEnd}; ++{indexParamName})");
            AppendAt(sb, 1, "{");
            if (anyReturn) sb.AppendLine("        [&]() {");
            sb.Append(CodeIndent.Shift(body, anyReturn ? 3 : 2));
            if (anyReturn) sb.AppendLine("        }();");
            AppendAt(sb, 1, "}");
        }

        private static string TranslateStraightLineRemainder(SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, INamedTypeSymbol jobStruct, string indexParamName, bool useFastMath)
        {
            var translator = new CppBatchStatementTranslator(semanticModel, jobStruct, indexParamName, indexParamName, useFastMath);
            return translator.Translate(methodSyntax.Body);
        }

        private static bool TryAppendBatchAutoSimdBody(MethodDeclarationSyntax methodSyntax,
            SemanticModel semanticModel, INamedTypeSymbol jobStruct, string indexParamName,
            NumericSettings numeric, bool allowDirectMathGuard, StringBuilder sb, out string? reason)
        {
            reason = null;
            if (Simd.StraightLine.SimdStraightLineOuterGenerator.TryGenerate(methodSyntax, semanticModel, jobStruct,
                    indexParamName, TranslateStraightLineRemainder(semanticModel, methodSyntax, jobStruct, indexParamName,
                        numeric.UseFastMath), numeric.SimdMathPrecision, out var autosimdCode, out var autosimdReason))
            {
                sb.Append(autosimdCode);
                return true;
            }
            var remainderTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct,
                indexParamName, indexParamName, numeric.UseFastMath);
            string remainderBody = remainderTranslator.Translate(methodSyntax.Body);
            if (TryAppendBatchControlFlowAutoSimd(methodSyntax, semanticModel, jobStruct, indexParamName, remainderBody,
                    numeric, allowDirectMathGuard, sb, out var controlFlowReason))
                return true;
            reason = controlFlowReason ?? autosimdReason ?? "StraightLine lowering rejected the method";
            return false;
        }

        private static void GenerateBatchFunction(INamedTypeSymbol jobStruct, SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, StringBuilder sb, NumericSettings numeric, bool isRangeJob)
        {
            string funcName = GetCppJobFunctionName(jobStruct);
            var stableArrays = FindStableArrayFields(jobStruct, semanticModel, methodSyntax);
            sb.AppendLine($"GENERATED_API EJ_BATCH_FORCEINLINE_PRE void CALLINGCONVENTION {funcName}({BatchJobParameters}) EJ_BATCH_ALWAYS_INLINE");
            sb.AppendLine("{");
            AppendLocalVariableDeclarations(jobStruct, sb, semanticModel: semanticModel, contextAbi: true,
                stableArrays: stableArrays);
            var indexParamName = methodSyntax.ParameterList.Parameters[0].Identifier.Text;

            // IJobParallelForBatch：Execute(startIndex, count) 就是一次区间调用 ⇒ 不生成 index 循环，
            // 两个形参分别映射到 C++ 形参 `__startIndex` / `__count`（共用 BatchJobParameters 声明）。
            if (isRangeJob)
            {
                string countParamName = methodSyntax.ParameterList.Parameters.Count > 1
                    ? methodSyntax.ParameterList.Parameters[1].Identifier.Text
                    : null;
                var rangeTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct,
                    indexParamName, "__startIndex", numeric.UseFastMath,
                    countParamName, "__count");
                sb.Append(CodeIndent.Shift(rangeTranslator.Translate(methodSyntax.Body), 1));
                sb.AppendLine("}");
                sb.AppendLine();
                return;
            }

            // 标量翻译结果也用于 SIMD 的回退及尾部。
            var scalarTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct, indexParamName, indexParamName, numeric.UseFastMath);
            var scalarBody = scalarTranslator.Translate(methodSyntax.Body);
            var fallbackTranslator = new CppBatchStatementTranslator(semanticModel, jobStruct, indexParamName, indexParamName, numeric.UseFastMath);
            fallbackTranslator.PatternSwitchLabelScope = "fallback";
            string fallbackBody = fallbackTranslator.Translate(methodSyntax.Body);

            // Execute 中的 return 仅结束当前 index，由立即调用的 lambda 保持语义。
            bool bodyHasReturn = methodSyntax?.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Any(statement => statement.Expression == null) == true;
            if (numeric.AutoSimd == NativeTranspiler.AutoSIMD.Enabled)
            {
                bool fallible = SystemMathCall.RequiresScalar(methodSyntax.Body, semanticModel);
                JobMathGuardPlan? guardPlan = null;
                if (fallible) TryCollectJobMathGuardPlan(methodSyntax.Body, semanticModel, jobStruct, out guardPlan);
                if (!fallible || guardPlan is { HasGuards: true })
                {
                    var vector = new StringBuilder();
                    if (TryAppendBatchAutoSimdBody(methodSyntax, semanticModel, jobStruct, indexParamName, numeric,
                            guardPlan is { HasGuards: true }, vector, out var reason))
                    {
                        bool hasMathGuard = guardPlan is { HasGuards: true };
                        if (hasMathGuard)
                            AppendJobMathGuard(sb, guardPlan);
                        string? aliasCondition = AppendBatchAliasGuard(sb, methodSyntax, semanticModel, jobStruct,
                            indexParamName, guardPlan?.ScannedArrays);
                        string loopEnd = GetElementLoopEnd(jobStruct, semanticModel, methodSyntax, indexParamName);
                        StringBuilder ScalarFallback()
                        {
                            var scalar = new StringBuilder();
                            EmitElementLoop(scalar, indexParamName, loopEnd, fallbackBody, bodyHasReturn);
                            return scalar;
                        }
                        void AppendFallbackElse(int indent)
                        {
                            AppendAt(sb, indent, "else");
                            AppendAt(sb, indent, "{");
                            sb.Append(CodeIndent.Shift(ScalarFallback().ToString(), indent + 1));
                            AppendAt(sb, indent, "}");
                        }
                        var conditions = new List<string>();
                        if (hasMathGuard)
                            conditions.Add(JobMathGuardCondition(guardPlan!));
                        if (aliasCondition != null)
                            conditions.Add(aliasCondition);
                        if (conditions.Count > 0)
                        {
                            AppendAt(sb, 1, $"if ({string.Join(" && ", conditions)})");
                            AppendAt(sb, 1, "{");
                            sb.Append(CodeIndent.Shift(vector.ToString(), 2));
                            AppendAt(sb, 1, "}");
                            AppendFallbackElse(1);
                        }
                        else
                        {
                            sb.Append(vector);
                        }
                        sb.AppendLine("}");
                        sb.AppendLine();
                        return;
                    }
                    string failureReason = (reason ?? "StraightLine lowering rejected the method")
                        .Replace('\r', ' ').Replace('\n', ' ');
                    AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix + failureReason);
                }
                else
                {
                    AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix + "fallible math requires scalar execution");
                }
            }

            EmitElementLoop(sb, indexParamName, GetElementLoopEnd(jobStruct, semanticModel, methodSyntax, indexParamName), scalarBody, bodyHasReturn);
            sb.AppendLine("}");
            sb.AppendLine();
        }

        private static string? AppendBatchAliasGuard(StringBuilder sb, MethodDeclarationSyntax methodSyntax,
            SemanticModel semanticModel, INamedTypeSymbol jobStruct, string indexParamName,
            ISet<ISymbol>? strictAliases = null)
        {
            if (methodSyntax.Body == null || methodSyntax.ParameterList.Parameters.Count == 0) return null;
            if (semanticModel.GetDeclaredSymbol(methodSyntax.ParameterList.Parameters[0]) is not IParameterSymbol indexParam)
                return null;
            var guards = SimdBatchAliasAnalysis.Analyze(methodSyntax.Body, semanticModel, jobStruct, indexParam,
                strictAliases);
            if (guards.Count == 0) return null;
            const string conditionName = "__autosimd_aliases_ok";
            AppendAt(sb, 1, $"const bool {conditionName} =");
            for (int i = 0; i < guards.Count; i++)
            {
                var guard = guards[i];
                string helper = guard.SameViewSafe ? "ranges_disjoint_or_same_view" : "ranges_disjoint";
                string leftPtr = guard.LeftIsList
                    ? $"{guard.Left.Name}.Ptr" : $"{NativeArrayViewAccess.View(guard.Left.Name)}.Data";
                string leftLen = guard.LeftIsList
                    ? $"{guard.Left.Name}.Length" : $"{NativeArrayViewAccess.View(guard.Left.Name)}.Length";
                string rightPtr = guard.RightIsList
                    ? $"{guard.Right.Name}.Ptr" : $"{NativeArrayViewAccess.View(guard.Right.Name)}.Data";
                string rightLen = guard.RightIsList
                    ? $"{guard.Right.Name}.Length" : $"{NativeArrayViewAccess.View(guard.Right.Name)}.Length";
                AppendAt(sb, 1,
                    $"    EntJoy::Simd::AutoSimd::{helper}({leftPtr}, {leftLen}, {rightPtr}, {rightLen}){(i == guards.Count - 1 ? ";" : " &&")}");
            }
            return conditionName;
        }

        private static void AppendSingleBody(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath,
            NativeTranspiler.AutoSIMD autoSIMD = NativeTranspiler.AutoSIMD.Disabled,
            NativeTranspiler.SimdMathPrecision simdMathPrecision = NativeTranspiler.SimdMathPrecision.Fastest)
        {
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation, scalarFieldsFromContext: true);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var simpleTranslator = new CppPointerStatementTranslator(semanticModel, jobStruct, useFastMath,
                    contextScalarFieldsByReference: true);

                if (autoSIMD != NativeTranspiler.AutoSIMD.Enabled)
                    sb.Append(CodeIndent.Shift(simpleTranslator.Translate(methodSyntax.Body), 1));
                else
                {
                    bool fallible = SystemMathCall.RequiresScalar(methodSyntax.Body, semanticModel);
                    JobMathGuardPlan? guardPlan = null;
                    if (fallible) TryCollectJobMathGuardPlan(methodSyntax.Body, semanticModel, jobStruct, out guardPlan);
                    if (guardPlan is { HasGuards: true })
                    {
                        var vector = new StringBuilder();
                        if (TryAppendIJobAutoSimd(vector, jobStruct, methodSyntax, semanticModel, simpleTranslator,
                                simdMathPrecision, true))
                        {
                            AppendJobMathGuard(sb, guardPlan!);
                            AppendAt(sb, 1, $"if ({JobMathGuardCondition(guardPlan!)})");
                            AppendAt(sb, 1, "{");
                            sb.Append(CodeIndent.Shift(vector.ToString(), 1));
                            AppendAt(sb, 1, "}");
                            AppendAt(sb, 1, "else");
                            AppendAt(sb, 1, "{");
                            sb.Append(CodeIndent.Shift(simpleTranslator.Translate(methodSyntax.Body), 1));
                            AppendAt(sb, 1, "}");
                        }
                        else
                        {
                            AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix
                                + "IJob body has no vectorizable candidate loop or contains unsupported calls");
                            sb.Append(CodeIndent.Shift(simpleTranslator.Translate(methodSyntax.Body), 1));
                        }
                    }
                    else if (!TryAppendIJobAutoSimd(sb, jobStruct, methodSyntax, semanticModel, simpleTranslator, simdMathPrecision))
                    {
                        AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix
                            + "IJob body has no vectorizable candidate loop or contains unsupported calls");
                        sb.Append(CodeIndent.Shift(simpleTranslator.Translate(methodSyntax.Body), 1));
                    }
                }
            }
            else
            {
                AppendAt(sb, 1, "// (empty Execute body)");
            }
        }

        /// <summary>
        /// Vectorizes qualifying loops at any statement-block depth inside an IJob body.
        /// A loop is selected independently of its surrounding scalar statements and branches.
        /// </summary>
        private static bool TryAppendIJobAutoSimd(StringBuilder sb, INamedTypeSymbol jobStruct,
            MethodDeclarationSyntax methodSyntax, SemanticModel semanticModel,
            CppPointerStatementTranslator translator, NativeTranspiler.SimdMathPrecision simdMathPrecision,
            bool allowDirectMathGuard = false)
        {
            if (methodSyntax.Body == null) return false;
            if (methodSyntax.Body.Statements.Count > 1
                && CppGenerator.TryGetPointerLocalPrelude(semanticModel, methodSyntax.Body.Statements,
                    out var pointerPrelude, out var pointerLoop)
                && SimdLoopModel.Analyze(pointerLoop, semanticModel) is { } pointerParallel
                && CppGenerator.TryAppendDataParallelLoop(sb, methodSyntax, semanticModel, pointerParallel, translator,
                    simdMathPrecision, jobStruct, allowEarlyReturn: true, prelude: pointerPrelude))
                return true;
            if (SimdLoopModel.AnalyzeSole(methodSyntax.Body, semanticModel) is { } sole
                && CppGenerator.TryAppendDataParallelLoop(sb, methodSyntax, semanticModel, sole, translator, simdMathPrecision,
                    jobStruct, allowDirectMathGuard: allowDirectMathGuard, allowEarlyReturn: true))
                return true;
            return TryAppendLocalLoops(sb, methodSyntax, semanticModel, translator, simdMathPrecision, jobStruct, null, false,
                allowDirectMathGuard);
        }

        internal static bool TryAppendStaticLocalLoops(StringBuilder sb, MethodDeclarationSyntax methodSyntax,
            SemanticModel semanticModel, CppPointerStatementTranslator translator,
            NativeTranspiler.SimdMathPrecision simdMathPrecision, Dictionary<ISymbol, string> arrays,
            bool allowDirectMathGuard = false)
            => methodSyntax.Body != null
                && TryAppendLocalLoops(sb, methodSyntax, semanticModel, translator, simdMathPrecision, null, arrays, true,
                    allowDirectMathGuard);

        private static bool TryAppendLocalLoops(StringBuilder sb, MethodDeclarationSyntax methodSyntax,
            SemanticModel semanticModel, CppPointerStatementTranslator translator,
            NativeTranspiler.SimdMathPrecision simdMathPrecision, INamedTypeSymbol? jobStruct,
            Dictionary<ISymbol, string>? arrays, bool requireSameIndex, bool allowDirectMathGuard = false)
        {
            if (methodSyntax.Body == null) return false;
            var output = new StringBuilder();
            if (!TryEmitStatementsWithLocalLoops(output, methodSyntax.Body.Statements, jobStruct, methodSyntax,
                    semanticModel, translator, simdMathPrecision, 1, arrays, requireSameIndex, null, allowDirectMathGuard))
                return false;
            sb.Append(output);
            return true;
        }

        private static bool TryEmitStatementsWithLocalLoops(StringBuilder sb, SyntaxList<StatementSyntax> statements,
            INamedTypeSymbol? jobStruct, MethodDeclarationSyntax methodSyntax, SemanticModel semanticModel,
            CppPointerStatementTranslator translator, NativeTranspiler.SimdMathPrecision simdMathPrecision, int indent,
            Dictionary<ISymbol, string>? arrays, bool requireSameIndex, HashSet<ISymbol>? uniformLoopVariables,
            bool allowDirectMathGuard = false)
        {
            var emitted = false;
            foreach (var statement in statements)
                emitted |= TryEmitStatementWithLocalLoops(sb, statement, jobStruct, methodSyntax, semanticModel,
                    translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard);
            return emitted;
        }

        private static bool TryEmitStatementWithLocalLoops(StringBuilder sb, StatementSyntax statement,
            INamedTypeSymbol? jobStruct, MethodDeclarationSyntax methodSyntax, SemanticModel semanticModel,
            CppPointerStatementTranslator translator, NativeTranspiler.SimdMathPrecision simdMathPrecision, int indent,
            Dictionary<ISymbol, string>? arrays, bool requireSameIndex, HashSet<ISymbol>? uniformLoopVariables,
            bool allowDirectMathGuard = false)
        {
            if (statement is ForStatementSyntax loop)
            {
                if (SimdLoopModel.Analyze(loop, semanticModel, requireSameIndex) is { } parallel)
                {
                    var vector = new StringBuilder();
                    if (CppGenerator.TryAppendDataParallelLoop(vector, methodSyntax, semanticModel, parallel, translator,
                            simdMathPrecision, jobStruct, arrays, uniformLoopVariables, allowDirectMathGuard))
                    {
                        sb.Append(' ', indent * 4).AppendLine("{");
                        sb.Append(CodeIndent.Shift(vector.ToString(), indent));
                        sb.Append(' ', indent * 4).AppendLine("}");
                        return true;
                    }
                }
                var forBody = new StringBuilder();
                var boundSymbols = loop.Declaration?.Variables
                    .Select(variable => semanticModel.GetDeclaredSymbol(variable))
                    .OfType<ISymbol>().ToArray() ?? Array.Empty<ISymbol>();
                var canDescend = boundSymbols.All(symbol => uniformLoopVariables == null || !uniformLoopVariables.Contains(symbol));
                HashSet<ISymbol>? innerUniform = uniformLoopVariables;
                if (canDescend && boundSymbols.Length > 0)
                {
                    innerUniform = uniformLoopVariables != null
                        ? new HashSet<ISymbol>(uniformLoopVariables, SymbolEqualityComparer.Default)
                        : new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                    innerUniform.UnionWith(boundSymbols);
                }
                if (canDescend && innerUniform != null)
                {
                    var uniformCandidates = new HashSet<ISymbol>(innerUniform, SymbolEqualityComparer.Default);
                    bool added;
                    do
                    {
                        added = false;
                        foreach (var declaration in loop.Statement.DescendantNodesAndSelf()
                            .OfType<LocalDeclarationStatementSyntax>())
                        {
                            foreach (var variable in declaration.Declaration.Variables)
                            {
                                if (semanticModel.GetDeclaredSymbol(variable) is not ILocalSymbol local
                                    || uniformCandidates.Contains(local) || variable.Initializer == null
                                    || !ExpressionUsesOnlyUniform(variable.Initializer.Value, uniformCandidates, semanticModel)
                                    || IsWrittenIn(loop.Statement, local, semanticModel))
                                    continue;
                                uniformCandidates.Add(local);
                                added = true;
                            }
                        }
                    } while (added);
                    innerUniform = uniformCandidates;
                }
                if (canDescend && TryEmitStatementWithLocalLoops(forBody, loop.Statement, jobStruct, methodSyntax,
                        semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, innerUniform, allowDirectMathGuard))
                {
                    var header = translator.CaptureForStatementHeader(loop);
                    if (!header.Contains(UnsupportedMarkers.Prefix))
                    {
                        sb.Append(CodeIndent.Shift(header, indent));
                        sb.Append(forBody);
                        return true;
                    }
                }
            }
            else if (statement is WhileStatementSyntax whileLoop)
            {
                var bodyBuffer = new StringBuilder();
                if (TryEmitStatementWithLocalLoops(bodyBuffer, whileLoop.Statement, jobStruct, methodSyntax,
                        semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard))
                {
                    var condition = translator.CaptureExpression(whileLoop.Condition).Trim();
                    if (!condition.Contains(UnsupportedMarkers.Prefix))
                    {
                        sb.Append(' ', indent * 4).Append("while (").Append(condition).AppendLine(")");
                        sb.Append(bodyBuffer);
                        return true;
                    }
                }
            }
            else if (statement is DoStatementSyntax doLoop)
            {
                var bodyBuffer = new StringBuilder();
                if (TryEmitStatementWithLocalLoops(bodyBuffer, doLoop.Statement, jobStruct, methodSyntax,
                        semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard))
                {
                    var condition = translator.CaptureExpression(doLoop.Condition).Trim();
                    if (!condition.Contains(UnsupportedMarkers.Prefix))
                    {
                        sb.Append(' ', indent * 4).AppendLine("do");
                        sb.Append(bodyBuffer);
                        sb.Append(' ', indent * 4).Append("while (").Append(condition).AppendLine(");");
                        return true;
                    }
                }
            }
            else if (statement is BlockSyntax block)
            {
                var savedLength = sb.Length;
                sb.Append(' ', indent * 4).AppendLine("{");
                if (TryEmitStatementsWithLocalLoops(sb, block.Statements, jobStruct, methodSyntax, semanticModel,
                        translator, simdMathPrecision, indent + 1, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard))
                {
                    sb.Append(' ', indent * 4).AppendLine("}");
                    return true;
                }
                sb.Length = savedLength;
            }
            else if (statement is CheckedStatementSyntax checkedBlock
                && checkedBlock.Keyword.IsKind(SyntaxKind.UncheckedKeyword))
            {
                var blockBuffer = new StringBuilder();
                if (TryEmitStatementWithLocalLoops(blockBuffer, checkedBlock.Block, jobStruct, methodSyntax,
                        semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard))
                {
                    sb.Append(blockBuffer);
                    return true;
                }
            }
            else if (statement is UnsafeStatementSyntax unsafeBlock)
            {
                var blockBuffer = new StringBuilder();
                if (TryEmitStatementWithLocalLoops(blockBuffer, unsafeBlock.Block, jobStruct, methodSyntax,
                        semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard))
                {
                    sb.Append(blockBuffer);
                    return true;
                }
            }
            else if (statement is IfStatementSyntax branch)
            {
                var thenBuffer = new StringBuilder();
                var thenEmitted = TryEmitStatementWithLocalLoops(thenBuffer, branch.Statement, jobStruct, methodSyntax,
                    semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard);
                var elseBuffer = new StringBuilder();
                var elseEmitted = false;
                if (branch.Else != null)
                    elseEmitted = TryEmitStatementWithLocalLoops(elseBuffer, branch.Else.Statement, jobStruct,
                        methodSyntax, semanticModel, translator, simdMathPrecision, indent, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard);
                if (thenEmitted || elseEmitted)
                {
                    var condition = translator.CaptureExpression(branch.Condition).Trim();
                    sb.Append(' ', indent * 4).Append("if (").Append(condition).AppendLine(")");
                    sb.Append(thenBuffer);
                    if (branch.Else != null)
                    {
                        sb.Append(' ', indent * 4).AppendLine("else");
                        sb.Append(elseBuffer);
                    }
                    return true;
                }
            }
            else if (statement is ForEachStatementSyntax forEach
                && translator.TryBuildNativeArrayForEach(forEach, out var forEachHeader, out var forEachItem, out _))
            {
                var bodyBuffer = new StringBuilder();
                var emitted = TryEmitStatementWithLocalLoops(bodyBuffer, forEach.Statement, jobStruct, methodSyntax,
                    semanticModel, translator, simdMathPrecision, indent + 1, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard);
                if (emitted && !bodyBuffer.ToString().Contains(UnsupportedMarkers.Prefix))
                {
                    sb.Append(' ', indent * 4).AppendLine(forEachHeader);
                    sb.Append(' ', indent * 4).AppendLine("{");
                    sb.Append(' ', (indent + 1) * 4).AppendLine(forEachItem);
                    sb.Append(bodyBuffer);
                    sb.Append(' ', indent * 4).AppendLine("}");
                    return true;
                }
            }
            else if (statement is SwitchStatementSyntax switchStmt)
            {
                var selector = translator.CaptureExpression(switchStmt.Expression).Trim();
                if (!selector.Contains(UnsupportedMarkers.Prefix))
                {
                    var switchBuffer = new StringBuilder();
                    switchBuffer.Append(' ', indent * 4).Append("switch (").Append(selector).AppendLine(")");
                    switchBuffer.Append(' ', indent * 4).AppendLine("{");
                    var emittedAny = false;
                    var supported = true;
                    foreach (var section in switchStmt.Sections)
                    {
                        foreach (var label in section.Labels)
                        {
                            if (label is CaseSwitchLabelSyntax caseLabel)
                            {
                                var value = translator.CaptureExpression(caseLabel.Value).Trim();
                                if (value.Contains(UnsupportedMarkers.Prefix))
                                {
                                    supported = false;
                                    break;
                                }
                                switchBuffer.Append(' ', (indent + 1) * 4).Append("case ").Append(value).AppendLine(":");
                            }
                            else if (label is DefaultSwitchLabelSyntax)
                            {
                                switchBuffer.Append(' ', (indent + 1) * 4).AppendLine("default:");
                            }
                            else
                            {
                                supported = false;
                                break;
                            }
                        }
                        if (!supported) break;
                        foreach (var sectionStatement in section.Statements)
                        {
                            var child = new StringBuilder();
                            emittedAny |= TryEmitStatementWithLocalLoops(child, sectionStatement, jobStruct, methodSyntax,
                                semanticModel, translator, simdMathPrecision, indent + 1, arrays, requireSameIndex, uniformLoopVariables, allowDirectMathGuard);
                            switchBuffer.Append(child);
                        }
                    }
                    switchBuffer.Append(' ', indent * 4).AppendLine("}");
                    if (supported && emittedAny && !switchBuffer.ToString().Contains(UnsupportedMarkers.Prefix))
                    {
                        sb.Append(switchBuffer);
                        return true;
                    }
                }
            }

            sb.Append(CodeIndent.Shift(translator.CaptureStatement(statement), indent));
            return false;
        }

        private static void AppendChunkMatchGuard(StringBuilder sb, int indent, string onEmpty,
            string chunkVariable = "__chunkData")
        {
            AppendAt(sb, indent, $"EntityMatchMask __queryMask({chunkVariable}->filter, {chunkVariable}->entityCount);");
            AppendAt(sb, indent, $"if (!__queryMask.HasMatches()) {onEmpty};");
        }
        private static void AppendChunkBodyStandard(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation, snapshotScalars: false,
                scalarFieldsFromContext: true);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var translator = CreateChunkTranslator(semanticModel, jobStruct, compilation, useFastMath);
                translator.LowerVoidReturns("goto __entjoy_chunk_done;", markNestedAsUnsupported: false);
                var bodyCode = translator.Translate(methodSyntax.Body);
                sb.Append(CodeIndent.Shift(bodyCode, 1));
            }
            else
            {
                AppendAt(sb, 1, "// (empty IJobChunk Execute body)");
            }
        }



        /// <summary>追加 IJobEntity 的 chunk 级函数体（缩进一级），由 chunk 入口内联。</summary>
        private static void AppendEntityChunkBody(INamedTypeSymbol jobStruct, Compilation compilation, StringBuilder sb, bool useFastMath)
        {
            AppendLocalVariableDeclarations(jobStruct, sb, compilation: compilation,
                scalarFieldsFromContext: true);

            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);

            // 从 __chunkData->componentArrays 提取组件数组指针（Entity 参数不占组件列，需独立计数）
            var requiredTypes = CollectChunkNativeArrayTypes(jobStruct, compilation);
            for (int i = 0; i < executeMethod.Parameters.Length; i++)
            {
                var param = executeMethod.Parameters[i];
                if (NativeTranspiler.IsEntityType(param.Type)) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);
                string constPrefix = param.RefKind == RefKind.In || NativeTranspileValidator.IsRelationComponentType(param.Type) ? "const " : "";
                int compIdx = FindChunkRequiredTypeIndex(requiredTypes, param.Type);
                if (compIdx < 0)
                    throw new InvalidOperationException($"IJobEntity component type {param.Type.ToDisplayString()} was not collected.");
                AppendAt(sb, 1, $"auto {NativeArrayViewAccess.View($"entity_param_{i}")} = EntJoy::Collections::NativeArrayView<{constPrefix}{cppType}>{{ reinterpret_cast<{constPrefix}{cppType}*>(__chunkData->componentArrays[{compIdx}]), __chunkData->entityCount }};");
            }

            // 预翻译标量 body
            string scalarBody = "";
            SemanticModel entitySemanticModel = null;
            if (methodSyntax?.Body != null)
            {
                entitySemanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var translator = new CppEntityStatementTranslator(entitySemanticModel, jobStruct, useFastMath);
                translator.LowerVoidReturns("break;", markNestedAsUnsupported: true);
                scalarBody = translator.Translate(methodSyntax.Body);
            }

            // NT-02/NT-07：index 层级的 `return;` 配合外层 do-while 降级为 `break;`；
            // 嵌在循环里的 `return;` 降级为 break 只会跳内层循环 ⇒ 改写为唯一标记让构建期失败。
            bool hasReturn = methodSyntax?.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Any(statement => statement.Expression == null) == true;

            // Entity 参数：用函数内局部结构体（{ int Id; int Version; } 对齐 C# Entity）。
            // 不用 EntJoy.ECS.Entity 结构头：Entity 是 IJobEntity 的注入参数，不是 chunk 组件列，
            // CollectChunkNativeArrayTypes 已把它跳过（见该函数的 IsEntityType 过滤），
            // 局部结构体让生成的批函数自包含，不依赖该框架类型是否被别的 job 带进 userStructs。
            // 逐实体加载只在 Execute 真的读该参数时才发射：签名里有 Entity 但 body 不用时，
            // 每实体 8 字节的读取是纯开销。
            var entityParameterSymbols = new HashSet<ISymbol>(executeMethod.Parameters
                .Where(parameter => NativeTranspiler.IsEntityType(parameter.Type)),
                SymbolEqualityComparer.Default);
            var usedEntityParams = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            if (entitySemanticModel != null && methodSyntax?.Body != null)
            {
                foreach (var identifier in methodSyntax.Body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    var symbol = entitySemanticModel.GetSymbolInfo(identifier).Symbol;
                    if (symbol != null && entityParameterSymbols.Contains(symbol)) usedEntityParams.Add(symbol);
                }
            }
            if (usedEntityParams.Count > 0)
                AppendAt(sb, 1, "struct __EntJoyEntity { int Id; int Version; };");

            // 实体循环
            sb.AppendLine();
            void AppendBody(int indentLevel, int bodySpaces)
            {
                string pad = new string(' ', bodySpaces);
                foreach (var (p, i) in executeMethod.Parameters.Select((p, i) => (p, i)))
                {
                    if (NativeTranspiler.IsEntityType(p.Type))
                    {
                        if (usedEntityParams.Contains(p))
                            AppendAt(sb, indentLevel, $"__EntJoyEntity {p.Name} = ((__EntJoyEntity*)__chunkData->entityArray)[__entity_index];");
                        continue;
                    }
                    AppendEntityParameterLocal(sb, p, i, pad);
                }

                if (hasReturn)
                    AppendAt(sb, indentLevel, "do {");
                foreach (var line in scalarBody.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    string trimmed = line.TrimEnd();
                    if (trimmed.Length == 0) continue;
                    sb.Append(hasReturn ? pad + "    " : pad).AppendLine(trimmed);
                }
                if (hasReturn)
                    AppendAt(sb, indentLevel, "} while(false);");
            }

            AppendAt(sb, 1, "int __next = 0, __first, __end;");
            AppendAt(sb, 1, "while (__queryMask.TryGetNextRange(__next, __first, __end))");
            AppendAt(sb, 1, "{");
            AppendAt(sb, 2, "for (int __entity_index = __first; __entity_index < __end; ++__entity_index)");
            AppendAt(sb, 2, "{");
            AppendBody(3, 12);
            AppendAt(sb, 2, "}");
            AppendAt(sb, 1, "}");
            sb.AppendLine();
        }
        private static void AppendEntityParameterLocal(StringBuilder sb, IParameterSymbol parameter, int index, string indent)
        {
            string type = NativeTranspiler.MapCSharpTypeToCpp(parameter.Type);
            string qualifier = parameter.RefKind == RefKind.In ? "const " : "";
            string reference = parameter.RefKind == RefKind.None && NativeTranspileValidator.IsRelationComponentType(parameter.Type) ? "" : "&";
            sb.AppendLine($"{indent}{qualifier}{type}{reference} {parameter.Name} = {NativeArrayViewAccess.Data($"entity_param_{index}")}[__entity_index];");
        }

        private static bool ExpressionUsesOnlyUniform(ExpressionSyntax expression, HashSet<ISymbol> uniform,
            SemanticModel semanticModel)
        {
            foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                var symbol = semanticModel.GetSymbolInfo(identifier).Symbol;
                if (symbol is ILocalSymbol local)
                {
                    if (!uniform.Contains(local)) return false;
                }
                else if (symbol is IParameterSymbol)
                {
                    return false;
                }
                else if (symbol is not (IFieldSymbol or IPropertySymbol))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsWrittenIn(SyntaxNode body, ISymbol symbol, SemanticModel model)
        {
            foreach (var assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                if (assignment.Left is IdentifierNameSyntax id
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                    return true;
            foreach (var unary in body.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>())
                if ((unary.IsKind(SyntaxKind.PreIncrementExpression) || unary.IsKind(SyntaxKind.PreDecrementExpression))
                    && unary.Operand is IdentifierNameSyntax id
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                    return true;
            foreach (var unary in body.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>())
                if ((unary.IsKind(SyntaxKind.PostIncrementExpression) || unary.IsKind(SyntaxKind.PostDecrementExpression))
                    && unary.Operand is IdentifierNameSyntax id
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                    return true;
            foreach (var argument in body.DescendantNodes().OfType<ArgumentSyntax>())
                if ((argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
                    && argument.Expression is IdentifierNameSyntax id
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, symbol))
                    return true;
            return false;
        }
    }
}
