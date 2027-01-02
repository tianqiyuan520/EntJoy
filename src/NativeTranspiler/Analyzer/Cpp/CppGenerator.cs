using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static class CppGenerator
    {
        // 不参与发射的类型见 NativeApiSurface.SkipsEmission。

        public static string GetCppFunctionName(IMethodSymbol method)
        {
            var safeNamespace = SymbolHelper.NamespaceToken(method.ContainingNamespace);
            var safeTypePath = SymbolHelper.Sanitize(SymbolHelper.BuildFullTypePath(method.ContainingType));
            var safeMethod = SymbolHelper.Sanitize(method.Name);
            var suffix = method.IsGenericMethod || method.ContainingType.IsGenericType
                ? SymbolHelper.GetSpecializationSuffix(method) : "";
            return SymbolHelper.CollapseUnderscores($"SharpNative_{safeNamespace}_{safeTypePath}_{safeMethod}{suffix}");
        }

        internal static string GetCppCallableName(IMethodSymbol method, Compilation compilation)
            => GetCppFunctionName(method) + (AttributeHelper.UsesIspc(method, AttributeHelper.GetAttributeSymbol(compilation), compilation)
                ? "_Scalar" : "");

        public static string GenerateHeader(IMethodSymbol method)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#pragma once");
            sb.AppendLine();
            sb.AppendLine("#include \"NativeContainers.h\"");
            sb.AppendLine("#include \"NativeEntityLookup.h\"");
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include <cstddef>");
            // 签名中用到的用户自定义结构体（如 out/ref 参数、返回值）必须 include 其定义头，
            // 否则 unity build 的 include 顺序一旦变化就会报 use of undeclared identifier。
            if (CollectSignatureStructTypes(method).Any())
                sb.AppendLine($"#include \"{NativeTranspiler.GeneratedComponentsBaseName}.h\"");
            sb.AppendLine();
            sb.AppendLine("#include \"NativeGeneratedSupport.h\"");
            sb.AppendLine();
            sb.AppendLine(GenerateCppFunctionSignature(method, fullyQualified: true) + ";");
            return sb.ToString();
        }

        /// <summary>收集方法签名（参数/返回值）中出现的用户自定义结构体类型。</summary>
        internal static IEnumerable<INamedTypeSymbol> CollectSignatureStructTypes(IMethodSymbol method)
        {
            var result = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var queue = new Queue<ITypeSymbol>();
            foreach (var p in method.Parameters) queue.Enqueue(p.Type);
            queue.Enqueue(method.ReturnType);
            while (queue.Count > 0)
            {
                var t = queue.Dequeue();
                if (t is IPointerTypeSymbol ptr) { queue.Enqueue(ptr.PointedAtType); continue; }
                if (t is IArrayTypeSymbol arr) { queue.Enqueue(arr.ElementType); continue; }
                if (t is not INamedTypeSymbol named) continue;
                if (named.IsGenericType)
                {
                    foreach (var ta in named.TypeArguments) queue.Enqueue(ta);
                    continue;
                }
                if (named.TypeKind != TypeKind.Struct) continue;
                if (named.ContainingAssembly == null) continue;
                // EntJoy 内建数学类型由 NativeMath.h 提供，无需用户结构体头
                var ns = named.ContainingNamespace?.ToDisplayString();
                if (ns == "EntJoy.Mathematics") continue;
                if (NativeTranspiler.IsEntJoyNativeContainerType(named)) continue;
                if (named.SpecialType != SpecialType.None) continue;
                if (result.Add(named)) { }
            }
            return result;
        }

    /// <summary>
    /// 助手（非入口）的头内联发射：函数体直接进 .h；保留默认内联策略并尊重 MethodImpl 提示。
    /// 动机（实测，见 ` x(j)(h)`）：助手原为 `EXTERNC __declspec(dllexport)`，
    /// 入口方法（`[NativeTranspile]` 标记的）仍走 `GenerateHeader`/`GenerateImplementation`（dllexport）。
    /// </summary>
        public static string GenerateInlineHelperHeader(IMethodSymbol method, Compilation compilation,
            HashSet<INamedTypeSymbol>? userStructs = null,
            NativeTranspiler.AutoSIMD autoSIMD = NativeTranspiler.AutoSIMD.Disabled)
        {
            using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(compilation);
        var methodImpl = method.GetAttributes().FirstOrDefault(a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.MethodImplAttribute");
        var options = methodImpl?.ConstructorArguments.Length > 0
            ? (MethodImplOptions)System.Convert.ToInt32(methodImpl.ConstructorArguments[0].Value)
            : default;
        // 默认策略不变；NoInlining 优先于 AggressiveInlining。
        string prefix = "#if defined(_MSC_VER)\nstatic __forceinline\n#else\nstatic inline __attribute__((always_inline))\n#endif\n";
        if ((options & MethodImplOptions.NoInlining) != 0)
            prefix = "#if defined(_MSC_VER)\nstatic __declspec(noinline)\n#else\nstatic __attribute__((noinline))\n#endif\n";
        else if ((options & MethodImplOptions.AggressiveInlining) != 0)
            prefix = "#if defined(_MSC_VER)\nstatic __forceinline\n#else\nstatic inline __attribute__((always_inline))\n#endif\n";
        var body = GenerateImplementation(method, compilation, userStructs, autoSIMD,
            exportCheckedEntry: false, inlineHelperPrefix: prefix);
        return "#pragma once\n" + body;
    }

        public static string GenerateImplementation(IMethodSymbol method, Compilation compilation,
            HashSet<INamedTypeSymbol>? userStructs = null,
            NativeTranspiler.AutoSIMD autoSIMD = NativeTranspiler.AutoSIMD.Disabled,
            bool exportCheckedEntry = true, string? inlineHelperPrefix = null)
        {
            using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(compilation);
            var sb = new StringBuilder();
            var functionName = GetCppFunctionName(method);
            if (inlineHelperPrefix == null)
                sb.AppendLine($"#include \"{functionName}.h\"");

            var dependencies = CollectCalledStaticMethods(method, compilation);
            foreach (var dep in dependencies)
            {
                var depFuncName = GetCppFunctionName(dep);
                sb.AppendLine($"#include \"{depFuncName}.h\"");
            }

            // 用户自定义结构体都定义在合并头里，一次 include
            if (userStructs != null && userStructs.Count > 0)
                sb.AppendLine($"#include \"{NativeTranspiler.GeneratedComponentsBaseName}.h\"");

            sb.AppendLine("#include <algorithm>");
            sb.AppendLine("#include <cstdio>");

            var methodSyntax = SymbolHelper.GetMethodSyntax(method);

            sb.AppendLine("#include \"NativeSIMD_math.h\"");
            if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
            {
                sb.AppendLine("#include \"SimdValue.h\"");
            }

            sb.AppendLine();
            if (inlineHelperPrefix == null)
                sb.AppendLine(GenerateCppFunctionSignature(method, fullyQualified: true));
            else
                sb.AppendLine(inlineHelperPrefix + GenerateCppFunctionSignature(method,
                    fullyQualified: false, callableName: GetCppCallableName(method, compilation)));
            sb.AppendLine("{");

            // 1. 仅保留 NativeList 的引用声明，NativeArray 不生成任何局部变量
            foreach (var param in method.Parameters.Where(p => NativeTranspiler.IsEntJoyNativeContainerType(p.Type)))
            {
                if (NativeTranspiler.IsEntJoyContainerNamed(param.Type, Config.NativeList))
                {
                    var elementType = NativeTranspiler.GetContainerElementType(param.Type);
                    var cppElementType = NativeTranspiler.MapCSharpTypeToCpp(elementType);
                    AppendAt(sb, 1, $"EntJoy::Collections::UnsafeList<{cppElementType}>& {param.Name} = *{param.Name}_listData;");
                }
                // NativeArray: nothing to declare
            }

            foreach (var param in method.Parameters)
            {
                if (param.RefKind is not (RefKind.None or RefKind.In)) continue;
                if (param.Type is INamedTypeSymbol map && NativeTranspiler.IsNativeHashMap(param.Type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[0]);
                    string cppValue = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[1]);
                    AppendAt(sb, 1, $"auto {param.Name} = EntJoy::Collections::MakeNativeHashMapViewFromManaged<{cppKey}, {cppValue}>({param.Name}_ptr);");
                }
                else if (param.Type is INamedTypeSymbol set && NativeTranspiler.IsNativeHashSet(param.Type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(set.TypeArguments[0]);
                    AppendAt(sb, 1, $"auto {param.Name} = EntJoy::Collections::MakeNativeHashSetViewFromManaged<{cppKey}>({param.Name}_ptr);");
                }
                else if (param.Type is INamedTypeSymbol queue && NativeTranspiler.IsNativeQueueFamily(param.Type))
                {
                    string cppElement = NativeTranspiler.MapCSharpTypeToCpp(queue.TypeArguments[0]);
                    string factory = queue.Name == Config.NativeRingQueue
                        ? "MakeNativeRingQueueViewFromManaged" : "MakeNativeQueueViewFromManaged";
                    AppendAt(sb, 1, $"auto {param.Name} = EntJoy::Collections::{factory}<{cppElement}>({param.Name}_ptr);");
                }
            }

            // 2. 为 ref/out 参数创建局部引用（值参数按值传递，无需前导；
            //    跳过容器和指针类型），移除 const
            foreach (var param in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(param.Type)) continue;
                if (param.Type is IPointerTypeSymbol) continue;
                if (param.RefKind != RefKind.Ref && param.RefKind != RefKind.Out) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);
                AppendAt(sb, 1, $"{cppType}& {param.Name} = *{param.Name}_ptr;");
            }

            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                bool useFastMath = AttributeHelper.HasFastCppMathLib(method,
                    compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute"));

                var translator = new CppPointerStatementTranslator(semanticModel, method, useFastMath);
                if (autoSIMD != NativeTranspiler.AutoSIMD.Enabled)
                    sb.Append(CodeIndent.Shift(translator.Translate(methodSyntax.Body), 1));
                else
                {
                    bool handled = false;
                    if (SystemMathCall.RequiresScalar(methodSyntax.Body, semanticModel)
                        && CppJobGenerator.TryCollectUniformRuntimeMathChecks(methodSyntax.Body, semanticModel,
                            null, out var runtimeGuardChecks))
                    {
                        var guardedVector = new StringBuilder();
                        if (TryAppendStaticSimdLoop(guardedVector, method, methodSyntax, semanticModel, translator,
                                allowDirectMathGuard: true))
                        {
                            CppJobGenerator.AppendRuntimeMathGuard(sb, runtimeGuardChecks);
                            AppendAt(sb, 1, "if (__autosimd_runtime_math_ok)");
                            AppendAt(sb, 1, "{");
                            sb.Append(CodeIndent.Shift(guardedVector.ToString(), 1));
                            AppendAt(sb, 1, "}");
                            AppendAt(sb, 1, "else");
                            AppendAt(sb, 1, "{");
                            sb.Append(CodeIndent.Shift(translator.Translate(methodSyntax.Body), 1));
                            AppendAt(sb, 1, "}");
                            handled = true;
                        }
                    }
                    if (!handled && !TryAppendStaticSimdLoop(sb, method, methodSyntax, semanticModel, translator))
                    {
                        AppendAt(sb, 1, AutoSimdProvenance.ScalarFallbackPrefix
                            + "static method has no vectorizable loop or contains unsupported calls");
                        sb.Append(CodeIndent.Shift(translator.Translate(methodSyntax.Body), 1));
                    }
                }
            }
            else if (methodSyntax?.ExpressionBody != null)
            {
                // 表达式体方法（`=> expr`）没有 BlockSyntax Body —— 旧实现直接落到
                // "(empty method body)" 分支，非 void 方法因此缺失 return（C++ 未定义行为，
                // 调用方拿到垃圾值；MSVC 还可能触发 __debugbreak）。此处补 `return expr;`。
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                bool useFastMath = AttributeHelper.HasFastCppMathLib(method,
                    compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute"));
                var translator = new CppPointerStatementTranslator(semanticModel, method, useFastMath);
                if (autoSIMD == NativeTranspiler.AutoSIMD.Enabled)
                    AppendAt(sb, 1, AutoSimdProvenance.NotApplicablePrefix
                        + "expression-bodied static helper has no data-parallel loop");
                sb.Append("    ");
                if (method.ReturnType.SpecialType != SpecialType.System_Void)
                    sb.Append("return ");
                sb.Append(translator.TranslateExpressionToString(methodSyntax.ExpressionBody.Expression));
                sb.AppendLine(";");
            }
            else
            {
                AppendAt(sb, 1, "// (empty method body)");
            }

            sb.AppendLine("}");
            if (exportCheckedEntry) sb.AppendLine($"EJ_CHECKED_ENTRY({functionName})");
            return sb.ToString();
        }



        private static bool TryAppendStaticSimdLoop(StringBuilder sb, IMethodSymbol method, MethodDeclarationSyntax syntax,
            SemanticModel model, CppPointerStatementTranslator translator, bool allowDirectMathGuard = false)
        {
            if (CppStaticSumGenerator.TryGenerate(syntax, model, method, translator, out var sumCode))
            {
                sb.Append(sumCode);
                return true;
            }
            if (!method.ReturnsVoid || syntax.Body is not { } body) return false;
            var arrays = method.Parameters
                .Where(p => NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.NativeArray) && p.RefKind == RefKind.None)
                .ToDictionary(p => (ISymbol)p, p => NativeTranspiler.MapCSharpTypeToCpp(
                    NativeTranspiler.GetContainerElementType(p.Type)), SymbolEqualityComparer.Default);
            if (arrays.Count == 0) return false;
            var precision = AttributeHelper.GetMathPrecision(method, AttributeHelper.GetAttributeSymbol(model.Compilation));
            if (TryGetPointerLocalPrelude(model, body.Statements, out var pointerPrelude, out var pointerLoop)
                && pointerPrelude.Count > 0
                && SimdLoopModel.Analyze(pointerLoop, model, requireSameIndex: true) is { } pointerParallel
                && TryAppendDataParallelLoop(sb, syntax, model, pointerParallel, translator, precision, arrays: arrays,
                    allowDirectMathGuard: allowDirectMathGuard, allowEarlyReturn: true, prelude: pointerPrelude))
                return true;
            if (body.Statements.Count == 1 && body.Statements[0] is ForStatementSyntax loop)
            {
                if (Simd.StraightLine.SimdStraightLineStaticLoopGenerator.TryGenerate(syntax, model.Compilation, method,
                        precision, out var autosimdCode, out _, translator))
                {
                    sb.Append(autosimdCode);
                    return true;
                }
                if (SimdLoopModel.Analyze(loop, model, requireSameIndex: true) is { } parallel
                    && TryAppendDataParallelLoop(sb, syntax, model, parallel, translator, precision, arrays: arrays,
                        allowDirectMathGuard: allowDirectMathGuard, allowEarlyReturn: true))
                    return true;
            }
            return CppJobGenerator.TryAppendStaticLocalLoops(sb, syntax, model, translator, precision, arrays,
                allowDirectMathGuard);
        }

        internal static bool TryAppendDataParallelLoop(StringBuilder sb, MethodDeclarationSyntax syntax, SemanticModel model,
            SimdLoopModel parallel, CppPointerStatementTranslator translator, NativeTranspiler.SimdMathPrecision precision,
            INamedTypeSymbol? job = null, Dictionary<ISymbol, string>? arrays = null,
            HashSet<ISymbol>? uniformLoopVariables = null, bool allowDirectMathGuard = false,
            bool allowEarlyReturn = false, IReadOnlyList<LocalDeclarationStatementSyntax>? prelude = null)
        {
            if (!allowDirectMathGuard && SystemMathCall.RequiresScalar(parallel.Loop, model)) return false;
            bool hasEarlyReturn = parallel.Loop.Statement.DescendantNodesAndSelf()
                .OfType<ReturnStatementSyntax>().Any();
            List<SimdStagedChunkWrite>? stagedWrites = null;
            if (hasEarlyReturn)
            {
                if (!allowEarlyReturn
                    || model.GetDeclaredSymbol(syntax) is not IMethodSymbol { ReturnsVoid: true }
                    || !SimdStagedLoopWriteCollector.TryCollect(parallel.Loop, model, out var collected))
                    return false;
                if (collected.Count != 0) stagedWrites = collected;
            }
            var identifiers = syntax.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText).ToArray();
            var names = new HashSet<string>(identifiers.Concat(identifiers.Where(name => name != parallel.Counter).Select(name => "v_" + name)));
            string Local(string name)
            {
                while (!names.Add(name)) name += "_";
                return name;
            }

            string offset = Local("simdOffset");
            string lanes = Local("simdIndex");
            string laneBase = Local("laneBase");
            string begin = Local("simdBegin");
            string end = Local("simdEnd");
            string vectorEnd = Local("vectorEnd");
            string arraysDisjoint = Local("arraysDisjoint");
            string earlyReturned = Local("autosimd_early_returned");
            var analyzer = new SimdVariableAnalyzer(model, job, parallel.Counter);
            var variables = analyzer.Analyze(syntax);
            if (uniformLoopVariables != null)
                foreach (var symbol in uniformLoopVariables)
                    if (variables.TryGetValue(symbol.Name, out var info))
                    {
                        info.Kind = VarKind.Uniform;
                        info.InitSIMDExpr = null;
                    }
            var generator = new SimdControlFlowGenerator(model, job, variables, analyzer,
                indexParamName: parallel.Counter, simdIndexVar: lanes, batchOffsetVar: offset,
                simdMathPrecision: precision, nativeArrayParams: arrays, batchLoopVar: offset,
                useNativeArrayViews: job != null,
                rejectUnsupportedCalls: true,
                chunkPrefixTermination: hasEarlyReturn, stagedChunkWrites: stagedWrites);
            var vectorBody = generator.Generate(parallel.Loop.Statement, stagedWrites);
            if (vectorBody == null || vectorBody.Contains(UnsupportedMarkers.Prefix))
            {
                return false;
            }
            string returnedMask = generator.ReturnedMaskVariable;
            if (hasEarlyReturn && string.IsNullOrEmpty(returnedMask)) return false;

            var aliasGuards = allowDirectMathGuard
                ? parallel.AliasGuards.Select(guard => new SimdAliasGuard(guard.Left, guard.Right, false)).ToList()
                : parallel.AliasGuards;
            var disjointChecks = SimdGuardEmitter.CppHelperCalls(aliasGuards, useNativeArrayViews: job != null);
            var preludeLines = new List<string>();
            if (prelude != null)
            {
                foreach (var declaration in prelude)
                {
                    string cpp = translator.CaptureStatement(declaration).Trim();
                    if (cpp.Length == 0 || cpp.Contains(UnsupportedMarkers.Prefix)) return false;
                    preludeLines.Add(cpp);
                }
            }
            AppendAt(sb, 1, AutoSimdProvenance.VectorizedMarker);
            foreach (var line in preludeLines) AppendAt(sb, 1, line);
            if (hasEarlyReturn)
                AppendAt(sb, 1, $"bool {earlyReturned} = false;");
            AppendAt(sb, 1, $"const int {begin} = {translator.CaptureExpression(parallel.Range.Start)};");
            AppendAt(sb, 1, $"const int {end} = {translator.CaptureExpression(parallel.Range.Bound)};");
            if (disjointChecks.Count > 0)
            {
                AppendAt(sb, 1, $"const bool {arraysDisjoint} =");
                for (var index = 0; index < disjointChecks.Count; index++)
                    AppendAt(sb, 2, disjointChecks[index] + (index + 1 < disjointChecks.Count ? " &&" : ";"));
            }
            string independent = disjointChecks.Count != 0 ? $" && {arraysDisjoint}" : "";
            AppendAt(sb, 1, $"const int {vectorEnd} = g_simdWidthInt == NSIMD_WIDTH && {end} > {begin}{independent}");
            AppendAt(sb, 2, $"? {end} - int((int64_t({end}) - {begin}) % NSIMD_WIDTH) : {begin};");
            AppendAt(sb, 1, $"const auto {laneBase} = simd_value<int>::sequence(0);");
            AppendAt(sb, 1, $"for (int {offset} = {begin}; {offset} < {vectorEnd}{(hasEarlyReturn ? $" && !{earlyReturned}" : "")}; {offset} += NSIMD_WIDTH) {{");
            AppendAt(sb, 2, $"simd_value<int> {lanes} = {laneBase} + {offset};");
            sb.Append(CodeIndent.Shift(vectorBody, 2));
            if (hasEarlyReturn)
                AppendAt(sb, 2, $"if ({returnedMask}.any_true()) {{ {earlyReturned} = true; break; }}");
            AppendAt(sb, 1, "}");
            if (hasEarlyReturn)
            {
                AppendAt(sb, 1, $"if (!{earlyReturned}) {{");
                AppendAt(sb, 2, $"for (int {parallel.Counter} = {vectorEnd}; {parallel.Counter} < {end}; ++{parallel.Counter}) {{");
                sb.Append(CodeIndent.Shift(translator.CaptureStatement(parallel.Loop.Statement), 3));
                AppendAt(sb, 2, "}");
                AppendAt(sb, 1, "}");
            }
            else
            {
                AppendAt(sb, 1, $"for (int {parallel.Counter} = {vectorEnd}; {parallel.Counter} < {end}; ++{parallel.Counter}) {{");
                sb.Append(CodeIndent.Shift(translator.CaptureStatement(parallel.Loop.Statement), 2));
                AppendAt(sb, 1, "}");
            }
            return true;
        }

        internal static bool TryGetPointerLocalPrelude(SemanticModel model, SyntaxList<StatementSyntax> statements,
            out List<LocalDeclarationStatementSyntax> prelude, out ForStatementSyntax loop)
        {
            prelude = new List<LocalDeclarationStatementSyntax>();
            loop = null!;
            if (statements.Count == 0 || statements[statements.Count - 1] is not ForStatementSyntax candidate)
                return false;
            for (int index = 0; index < statements.Count - 1; index++)
            {
                if (statements[index] is not LocalDeclarationStatementSyntax declaration
                    || !IsNativeArrayPointerLocalDeclaration(declaration, model))
                    return false;
                prelude.Add(declaration);
            }
            loop = candidate;
            return true;
        }

        private static bool IsNativeArrayPointerLocalDeclaration(LocalDeclarationStatementSyntax declaration,
            SemanticModel model)
        {
            if (declaration.Declaration.Type is not PointerTypeSyntax) return false;
            foreach (var variable in declaration.Declaration.Variables)
            {
                if (variable.Initializer?.Value is not ExpressionSyntax value) return false;
                if (value is CastExpressionSyntax cast) value = cast.Expression;
                while (value is ParenthesizedExpressionSyntax parenthesized) value = parenthesized.Expression;
                if (value is not InvocationExpressionSyntax invocation
                    || invocation.Expression is not MemberAccessExpressionSyntax member
                    || member.Name.Identifier.Text != Config.GetUnsafePtr
                    || member.Expression is not IdentifierNameSyntax receiver
                    || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
                    || method.ContainingType == null
                    || !NativeTranspiler.IsEntJoyContainerNamed(method.ContainingType, Config.NativeArray))
                    return false;
                var source = model.GetSymbolInfo(receiver).Symbol;
                if (source is not IFieldSymbol && source is not IParameterSymbol) return false;
                var sourceType = source is IFieldSymbol sourceField ? sourceField.Type : ((IParameterSymbol)source).Type;
                if (!NativeTranspiler.IsEntJoyContainerNamed(sourceType, Config.NativeArray)) return false;
            }
            return declaration.Declaration.Variables.Count > 0;
        }

        private static string GenerateCppFunctionSignature(IMethodSymbol method, bool fullyQualified,
            string? callableName = null)
        {
            var returnType = NativeTranspiler.MapCSharpTypeToCpp(method.ReturnType);
            // MapCSharpTypeToCpp 已处理指针类型（追加 *），此处只需处理引用类型返回指针
            if (!(method.ReturnType is IPointerTypeSymbol) &&
                method.ReturnType.SpecialType != SpecialType.System_Void &&
                !method.ReturnType.IsValueType) returnType += "*";

            var funcName = callableName ?? (fullyQualified ? GetCppFunctionName(method) : method.Name);
            var parameters = new List<string>();
            foreach (var p in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(p.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.NativeList))
                    {
                        var elementType = ((INamedTypeSymbol)p.Type).TypeArguments[0];
                        var cppElementType = NativeTranspiler.MapCSharpTypeToCpp(elementType);
                        parameters.Add($"EntJoy::Collections::UnsafeList<{cppElementType}>* {p.Name}_listData");
                    }
                    else // NativeArray
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(p.Type);
                        var cppElementType = NativeTranspiler.MapCSharpTypeToCpp(elementType);
                        string qualifier = NativeTranspiler.IsReadOnlyNativeArray(p.Type) ? "const " : "";
                        parameters.Add($"{qualifier}{cppElementType}* {p.Name}_ptr, int {p.Name}_length");
                    }
                }
                else if (p.Type is IPointerTypeSymbol)
                {
                    // 修改：不再添加多余的 *，MapCSharpTypeToCpp 已返回带 * 的类型
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(p.Type);
                    parameters.Add($"{cppType} {p.Name}_ptr");
                }
                else if (p.RefKind is RefKind.None or RefKind.In
                    && (NativeTranspiler.IsNativeHashMap(p.Type) || NativeTranspiler.IsNativeHashSet(p.Type)
                        || NativeTranspiler.IsNativeQueueFamily(p.Type)))
                {
                    parameters.Add($"const void* {p.Name}_ptr");
                }
                else if (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out)
                {
                    // ref/out：保持指针 ABI（调用方必须传左值地址）
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(p.Type);
                    parameters.Add($"{cppType}* {p.Name}_ptr");
                }
                else
                {
                    // 按值参数默认按值传递。C# 的值参数语义就是副本，
                    // 旧实现（T* ptr + T& x = *ptr）实为引用语义，既不符合 C# 语义，
                    // 又要求调用点提供左值 —— 字面量/临时量（&0、&false、&(a-b)）直接编译失败。
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(p.Type);
                    parameters.Add($"{cppType} {p.Name}");
                }
            }
            string paramStr = string.Join(", ", parameters);
            if (callableName == null && fullyQualified)
                return $"GENERATED_API {returnType} CALLINGCONVENTION {funcName}({paramStr})";
            else
                return $"{returnType} {funcName}({paramStr})";
        }

        internal static IEnumerable<IMethodSymbol> CollectCalledStaticMethods(IMethodSymbol method, Compilation compilation)
        {
            var calledMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            if (methodSyntax == null) return calledMethods;

            // ⚠ 块体与表达式体都要走：表达式体（`=> BinKey(...)`）没有 Body，
            //   直接 return ⇒ 依赖不被收集 ⇒ 该助手的头内联版缺 `#include "<dep>.h"`
            //   （实测报 `use of undeclared identifier 'SharpNative_..._BinKey'`）。
            IEnumerable<SyntaxNode> roots;
            if (methodSyntax.Body != null) roots = new SyntaxNode[] { methodSyntax.Body };
            else if (methodSyntax.ExpressionBody != null) roots = new SyntaxNode[] { methodSyntax.ExpressionBody.Expression };
            else return calledMethods;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var node in roots.SelectMany(r => r.DescendantNodesAndSelf()).OfType<InvocationExpressionSyntax>())
            {
                var symbolInfo = semanticModel.GetSymbolInfo(node);
                if (symbolInfo.Symbol is IMethodSymbol calledMethod && calledMethod.IsStatic)
                {
                    var containingTypeFullName = calledMethod.ContainingType?.ToDisplayString();
                    if (NativeApiSurface.SkipsEmission(containingTypeFullName)) continue;
                    if (SymbolEqualityComparer.Default.Equals(calledMethod.ContainingAssembly, compilation.Assembly))
                        calledMethods.Add(calledMethod);
                }
            }
            return calledMethods;
        }

    }
}
