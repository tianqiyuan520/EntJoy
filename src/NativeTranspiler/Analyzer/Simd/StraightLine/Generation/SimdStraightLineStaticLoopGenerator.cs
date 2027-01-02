using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NativeTranspiler.Analyzer.Common;
using NativeTranspiler.Analyzer.Simd.StraightLine;

namespace NativeTranspiler.Analyzer.Simd.StraightLine
{
    /// <summary>StraightLine entry for an explicit static data-parallel for-loop over NativeArray parameters.</summary>
    internal static class SimdStraightLineStaticLoopGenerator
    {
        public static bool TryGenerate(MethodDeclarationSyntax syntax, Compilation compilation, IMethodSymbol method,
            NativeTranspiler.SimdMathPrecision precision, out string code, out string? reason,
            CppPointerStatementTranslator? fallbackTranslator = null)
        {
            code = "";
            reason = null;
            if (!method.IsStatic || method.ReturnsVoid == false || method.Parameters.Any(p => p.RefKind != RefKind.None))
                return Reject("static loop entry requires a static void method with by-value parameters", out reason);
            if (syntax.Body is not { Statements.Count: 1 } body || body.Statements[0] is not ForStatementSyntax loop)
                return Reject("static StraightLine entry requires a single top-level for-loop", out reason);
            if (loop.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any())
                return Reject("static StraightLine loop with early return uses control-flow prefix termination", out reason);
            var originalModel = compilation.GetSemanticModel(syntax.SyntaxTree);
            var guardSources = new Dictionary<DirectMathGuardKind, HashSet<IParameterSymbol>>();
            if (SystemMathCall.RequiresScalar(loop, originalModel))
            {
                if (!TryCollectDirectMathGuardSources(loop, originalModel, guardSources))
                    return Reject("fallible math in candidate loop requires scalar execution", out reason);
                var writtenStorages = SimdStorageFacts.CollectWrittenStorages(loop, originalModel, null);
                foreach (var sources in guardSources.Values)
                    foreach (var guardParam in sources)
                        if (writtenStorages.Contains(guardParam))
                            return Reject("fallible math guard array is written by the candidate loop; scalar fallback required", out reason);
            }
            if (!IntForLoop.TryAnalyze(loop, originalModel, out var range)
                || range.Comparison is not (SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression)
                || originalModel.GetConstantValue(range.Start).Value is not int start || start < 0
                || range.Step <= 0 || range.Bound is not IdentifierNameSyntax boundName)
                return Reject("static StraightLine entry requires an ascending for-loop from a non-negative literal start to an int parameter bound", out reason);
            int step = range.Step;
            var inclusiveBound = range.Comparison == SyntaxKind.LessThanOrEqualExpression;
            var boundSymbol = originalModel.GetSymbolInfo(boundName).Symbol as IParameterSymbol;
            if (boundSymbol == null || boundSymbol.Type.SpecialType != SpecialType.System_Int32)
                return Reject("static StraightLine loop bound must be an int parameter", out reason);
            var arrayParameters = method.Parameters.Where(p => NativeTranspiler.IsEntJoyNativeContainerType(p.Type)).ToArray();
            if (arrayParameters.Length == 0 || arrayParameters.Any(parameter =>
                    !NativeTranspiler.IsEntJoyContainerNamed(parameter.Type, Config.NativeArray)))
                return Reject("static StraightLine entry requires one or more NativeArray parameters", out reason);
            if (arrayParameters.Length == 1)
            {
                if (loop.Statement is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                    || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                    || assignment.Left is not ElementAccessExpressionSyntax element
                    || element.Expression is not IdentifierNameSyntax targetName
                    || originalModel.GetSymbolInfo(targetName).Symbol is not IParameterSymbol targetParameter
                    || !SymbolEqualityComparer.Default.Equals(targetParameter, arrayParameters[0]))
                    return Reject("static StraightLine entry requires a direct write to the sole NativeArray parameter", out reason);
                if (assignment.Right.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(identifier =>
                        originalModel.GetSymbolInfo(identifier).Symbol is IParameterSymbol readParameter
                        && NativeTranspiler.IsEntJoyNativeContainerType(readParameter.Type)))
                    return Reject("static StraightLine write-only fill cannot read another array parameter", out reason);
            }
            var loopSymbol = originalModel.GetDeclaredSymbol(loop.Declaration.Variables[0]) as ILocalSymbol;
            if (loopSymbol == null) return Reject("static StraightLine loop variable symbol was not resolved", out reason);
            foreach (var parameter in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(parameter.Type)) continue;
                if (parameter.Type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Single
                    or SpecialType.System_Double or SpecialType.System_Boolean) continue;
                return Reject($"static StraightLine parameter type {parameter.Type} is not supported", out reason);
            }

            var loopIndexExpression = start == 0 && step == 1 ? "index" : $"((index * {step}) + {start})";
            var rewrittenBody = (StatementSyntax)new LoopVariableRewriter(originalModel, loopSymbol, loopIndexExpression).Visit(loop.Statement)!;
            var source = new StringBuilder();
            if (syntax.SyntaxTree.GetRoot() is CompilationUnitSyntax unit)
                foreach (var directive in unit.Usings) source.AppendLine(directive.ToString());
            foreach (var usingTree in compilation.SyntaxTrees)
                if (usingTree != syntax.SyntaxTree && usingTree.GetRoot() is CompilationUnitSyntax globalUnit)
                    foreach (var directive in globalUnit.Usings.Where(directive =>
                        !directive.GlobalKeyword.IsKind(SyntaxKind.None)))
                        source.AppendLine(directive.ToString());
            source.AppendLine("public struct __StraightLineStaticLoopSynthetic");
            source.AppendLine("{");
            foreach (var parameter in method.Parameters)
                source.AppendLine($"    public {parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {parameter.Name};");
            source.AppendLine("    public void Execute(int index)");
            source.AppendLine("    {");
            if (rewrittenBody is BlockSyntax rewrittenBlock)
                foreach (var statement in rewrittenBlock.Statements)
                    source.AppendLine(statement.ToFullString());
            else
                source.AppendLine(rewrittenBody.ToFullString());
            source.AppendLine("    }");
            source.AppendLine("}");
            var tree = CSharpSyntaxTree.ParseText(source.ToString());
            var references = ((CSharpCompilation)compilation).References;
            var syntheticCompilation = CSharpCompilation.Create("__StraightLineStaticLoop",
                new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var syntheticModel = syntheticCompilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            var structSyntax = root.DescendantNodes().OfType<StructDeclarationSyntax>().Single();
            var structSymbol = syntheticModel.GetDeclaredSymbol(structSyntax);
            var executeSyntax = structSyntax.Members.OfType<MethodDeclarationSyntax>().Single();
            if (structSymbol == null) return Reject("synthetic static loop struct binding failed", out reason);
            string scalarRemainderBody;
            try
            {
                var scalarTranslator = new CppPointerStatementTranslator(syntheticModel, structSymbol, useFastMath: false);
                scalarTranslator.LowerVoidReturns("goto __scalar_returned_index;", markNestedAsUnsupported: false);
                scalarRemainderBody = scalarTranslator.Translate(executeSyntax.Body!);
            }
            catch (System.Exception exception)
            {
                return Reject("static scalar remainder translation failed: " + exception.Message, out reason);
            }
            if (!SimdStraightLineOuterGenerator.TryGenerate(executeSyntax, syntheticModel, structSymbol, "index", scalarRemainderBody, precision,
                    out var wrapped, out reason))
                return false;
            string countExpression;
            if (start == 0 && step == 1 && !inclusiveBound)
                countExpression = boundSymbol.Name;
            else if (inclusiveBound)
                countExpression = $"{boundSymbol.Name} >= {start} ? ({boundSymbol.Name} - {start}) / {step} + 1 : 0";
            else
                countExpression = $"{boundSymbol.Name} > {start} ? ({boundSymbol.Name} - {start}) / {step} + ((({boundSymbol.Name} - {start}) % {step}) != 0 ? 1 : 0) : 0";
            var vectorCode = $"    int __startIndex = 0;\n    int __count = {countExpression};\n" + CodeIndent.Shift(wrapped, 1);
            string mathGuard = "";
            var guardFlags = new List<string>();
            if (guardSources.Count > 0)
            {
                var guardBuilder = new StringBuilder();
                foreach (var guard in CppJobGenerator.MathGuardOrder)
                {
                    if (!guardSources.TryGetValue(guard, out var sources)) continue;
                    string guardFlag = CppJobGenerator.DirectMathGuardFlag(guard);
                    guardFlags.Add(guardFlag);
                    guardBuilder.AppendLine($"    bool {guardFlag} = true;");
                    foreach (var guardSource in sources)
                    {
                        if (guard == DirectMathGuardKind.FloatSignNaN)
                        {
                            guardBuilder.AppendLine($"    for (int __autosimd_nan_scan = 0; __autosimd_nan_scan < {guardSource.Name}_length; ++__autosimd_nan_scan)");
                            guardBuilder.AppendLine($"        if (std::isnan({guardSource.Name}_ptr[__autosimd_nan_scan])) {{ {guardFlag} = false; break; }}");
                        }
                        else
                        {
                            string minimum = CppJobGenerator.DirectMathGuardMinimumLiteral(guard);
                            guardBuilder.AppendLine($"    for (int __autosimd_abs_scan = 0; __autosimd_abs_scan < {guardSource.Name}_length; ++__autosimd_abs_scan)");
                            guardBuilder.AppendLine($"        if ({guardSource.Name}_ptr[__autosimd_abs_scan] == {minimum}) {{ {guardFlag} = false; break; }}");
                        }
                    }
                }
                mathGuard = guardBuilder.ToString();
            }
            string guardCondition = string.Join(" && ", guardFlags);
            if (arrayParameters.Length > 1)
            {
                if (fallbackTranslator == null)
                    return Reject("multi-array static StraightLine loop requires the scalar fallback translator", out reason);
                string scalarFallback;
                try
                {
                    scalarFallback = fallbackTranslator.Translate(syntax.Body!);
                }
                catch (System.Exception exception)
                {
                    return Reject("static scalar fallback translation failed: " + exception.Message, out reason);
                }
                var analyzed = SimdLoopModel.Analyze(loop, originalModel);
                var guards = analyzed != null
                    ? analyzed.AliasGuards
                    : SimdLoopModel.AnalyzeStaticAliases(loop, loopSymbol, originalModel,
                        arrayParameters.Cast<ISymbol>().ToArray());
                if (guardSources.Count > 0)
                    guards = guards.Select(guard => new SimdAliasGuard(guard.Left, guard.Right, false)).ToList();
                var disjointParts = SimdGuardEmitter.CppHelperCalls(guards);
                if (disjointParts.Count == 0)
                {
                    if (mathGuard.Length == 0)
                        code = vectorCode;
                    else
                    {
                        var guardedCode = new StringBuilder();
                        guardedCode.Append(mathGuard);
                        guardedCode.AppendLine($"    if ({guardCondition})");
                        guardedCode.AppendLine("    {");
                        guardedCode.Append(CodeIndent.Shift(vectorCode, 1));
                        guardedCode.AppendLine("    }");
                        guardedCode.AppendLine("    else");
                        guardedCode.AppendLine("    {");
                        guardedCode.Append(CodeIndent.Shift(scalarFallback, 2));
                        guardedCode.AppendLine("    }");
                        code = guardedCode.ToString();
                    }
                }
                else
                {
                    var wrappedCode = new StringBuilder();
                    wrappedCode.Append(mathGuard);
                    wrappedCode.AppendLine("    const bool arraysDisjoint =");
                    for (var index = 0; index < disjointParts.Count; index++)
                        wrappedCode.Append("        ").Append(disjointParts[index])
                            .AppendLine(index + 1 < disjointParts.Count ? " &&" : ";");
                    wrappedCode.AppendLine(mathGuard.Length == 0
                        ? "    if (arraysDisjoint)"
                        : $"    if (arraysDisjoint && {guardCondition})");
                    wrappedCode.AppendLine("    {");
                    wrappedCode.Append(CodeIndent.Shift(vectorCode, 1));
                    wrappedCode.AppendLine("    }");
                    wrappedCode.AppendLine("    else");
                    wrappedCode.AppendLine("    {");
                    wrappedCode.Append(CodeIndent.Shift(scalarFallback, 2));
                    wrappedCode.AppendLine("    }");
                    code = wrappedCode.ToString();
                }
            }
            else
            {
                if (guardFlags.Count > 0)
                    return Reject("fallible math requires a separate scalar fallback loop", out reason);
                code = vectorCode;
            }
            return true;
        }

        private static bool TryCollectDirectMathGuardSources(SyntaxNode loop, SemanticModel model,
            Dictionary<DirectMathGuardKind, HashSet<IParameterSymbol>> guardSources)
        {
            foreach (var invocation in loop.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target
                    || !SimdMathCapabilities.IsMapped(target))
                    continue;
                if (model.GetOperation(invocation) is not IInvocationOperation operation
                    || !SimdMathCapabilities.CanThrow(operation))
                    continue;
                DirectMathGuardKind? matchedKind = target switch
                {
                    { Name: "Sign", Parameters.Length: 1 } when target.Parameters[0].Type.SpecialType
                        is SpecialType.System_Single or SpecialType.System_Double => DirectMathGuardKind.FloatSignNaN,
                    { Name: "Abs", Parameters.Length: 1 } when target.Parameters[0].Type.SpecialType == SpecialType.System_SByte => DirectMathGuardKind.SByteAbsMin,
                    { Name: "Abs", Parameters.Length: 1 } when target.Parameters[0].Type.SpecialType == SpecialType.System_Int16 => DirectMathGuardKind.Int16AbsMin,
                    { Name: "Abs", Parameters.Length: 1 } when target.Parameters[0].Type.SpecialType == SpecialType.System_Int32 => DirectMathGuardKind.Int32AbsMin,
                    _ => null
                };
                if (matchedKind == null
                    || invocation.ArgumentList.Arguments.Count != 1)
                    return false;
                DirectMathGuardKind kind = matchedKind.Value;
                var argument = invocation.ArgumentList.Arguments[0].Expression;
                if (argument is not ElementAccessExpressionSyntax element
                    || element.Expression is not IdentifierNameSyntax array
                    || element.ArgumentList.Arguments.Count != 1
                    || model.GetSymbolInfo(array).Symbol is not IParameterSymbol parameter
                    || parameter.RefKind != RefKind.None
                    || !NativeTranspiler.IsEntJoyContainerNamed(parameter.Type, Config.NativeArray)
                    || !MatchesDirectMathGuardElement(NativeTranspiler.GetContainerElementType(parameter.Type), kind))
                    return false;
                if (!guardSources.TryGetValue(kind, out var sources))
                {
                    sources = new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
                    guardSources.Add(kind, sources);
                }
                sources.Add(parameter);
            }
            return guardSources.Count > 0;
        }

        private static bool MatchesDirectMathGuardElement(ITypeSymbol? type, DirectMathGuardKind kind)
            => kind switch
            {
                DirectMathGuardKind.FloatSignNaN => type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double,
                DirectMathGuardKind.SByteAbsMin => type?.SpecialType == SpecialType.System_SByte,
                DirectMathGuardKind.Int16AbsMin => type?.SpecialType == SpecialType.System_Int16,
                DirectMathGuardKind.Int32AbsMin => type?.SpecialType == SpecialType.System_Int32,
                _ => false
            };

        private static bool Reject(string message, out string? reason)
        {
            reason = message;
            return false;
        }

        private sealed class LoopVariableRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly ILocalSymbol _loop;
            private readonly ExpressionSyntax _replacement;

            public LoopVariableRewriter(SemanticModel model, ILocalSymbol loop, string replacement)
            {
                _model = model;
                _loop = loop;
                _replacement = SyntaxFactory.ParseExpression(replacement);
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                if (SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(node).Symbol, _loop))
                    return _replacement.WithTriviaFrom(node);
                return base.VisitIdentifierName(node);
            }
        }
    }
}
