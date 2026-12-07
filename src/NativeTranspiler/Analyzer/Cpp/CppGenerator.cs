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
        var functionName = GetCppFunctionName(method);
        var exportSig = GenerateCppFunctionSignature(method, fullyQualified: true);
        var methodImpl = method.GetAttributes().FirstOrDefault(a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.MethodImplAttribute");
        var options = methodImpl?.ConstructorArguments.Length > 0
            ? (MethodImplOptions)System.Convert.ToInt32(methodImpl.ConstructorArguments[0].Value)
            : default;
        // 默认策略不变；NoInlining 优先于 AggressiveInlining。
        string prefix = "static __forceinline ";
        if ((options & MethodImplOptions.NoInlining) != 0)
            prefix = "#if defined(_MSC_VER)\nstatic __declspec(noinline)\n#else\nstatic __attribute__((noinline))\n#endif\n";
        else if ((options & MethodImplOptions.AggressiveInlining) != 0)
            prefix = "#if defined(_MSC_VER)\nstatic __forceinline\n#else\nstatic inline __attribute__((always_inline))\n#endif\n";
        var inlineSig = prefix + exportSig
            .Replace("GENERATED_API ", string.Empty)
            .Replace("CALLINGCONVENTION " + functionName + "(", GetCppCallableName(method, compilation) + "(");
        var body = GenerateImplementation(method, compilation, userStructs, autoSIMD, exportCheckedEntry: false);
        // 去掉对自身 .h 的 include（体已在本头内）；其余 include 原样保留（体依赖它们）。
        body = body.Replace("#include \"" + functionName + ".h\"\r\n", string.Empty)
                   .Replace("#include \"" + functionName + ".h\"\n", string.Empty)
                   .Replace(exportSig, inlineSig);
        return "#pragma once\n" + body;
    }

    public static string GenerateImplementation(IMethodSymbol method, Compilation compilation,
        HashSet<INamedTypeSymbol>? userStructs = null,
        NativeTranspiler.AutoSIMD autoSIMD = NativeTranspiler.AutoSIMD.Disabled,
        bool exportCheckedEntry = true)
        {
            var sb = new StringBuilder();
            var functionName = GetCppFunctionName(method);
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
            sb.AppendLine(GenerateCppFunctionSignature(method, fullyQualified: true));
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
                if (autoSIMD != NativeTranspiler.AutoSIMD.Enabled || !TryAppendStaticSimdLoop(sb, method, methodSyntax, semanticModel, translator))
                    sb.Append(CodeIndent.Shift(translator.Translate(methodSyntax.Body), 1));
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
            SemanticModel model, CppPointerStatementTranslator translator)
        {
            if (!method.ReturnsVoid || syntax.Body!.Statements.Count != 1 || syntax.Body.Statements[0] is not ForStatementSyntax loop
                || SystemMathCall.RequiresScalar(method, model.Compilation))
                return false;

            var arrays = method.Parameters
                .Where(p => NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.NativeArray) && p.RefKind == RefKind.None)
                .ToDictionary(p => p.Name, p => NativeTranspiler.MapCSharpTypeToCpp(
                    NativeTranspiler.GetContainerElementType(p.Type)));
            if (arrays.Count == 0) return false;
            if (TryGetZeroBasedLoop(loop, model, out var range)
                && TryGenerateRowReduction(loop, range, model, translator, arrays) is { } reduction)
            {
                AppendScalarLoopFallback(sb, translator, loop, "g_simdWidthInt != NSIMD_WIDTH");
                sb.Append(reduction);
                return true;
            }

            return DataParallelLoop.Analyze(loop, model, requireSameIndex: true) is { } parallel
                && TryAppendDataParallelLoop(sb, syntax, model, parallel, translator,
                    AttributeHelper.GetMathPrecision(method, AttributeHelper.GetAttributeSymbol(model.Compilation)), arrays: arrays);
        }

        private static bool TryGetZeroBasedLoop(ForStatementSyntax loop, SemanticModel model, out IntForLoop range)
            => IntForLoop.TryAnalyze(loop, model, out range)
                && range.Comparison == SyntaxKind.LessThanExpression && range.Step == 1
                && model.GetConstantValue(range.Start).Value is 0
                && model.GetTypeInfo(range.Bound).Type?.SpecialType == SpecialType.System_Int32;

        internal static bool TryAppendDataParallelLoop(StringBuilder sb, MethodDeclarationSyntax syntax, SemanticModel model,
            DataParallelLoop parallel, CppPointerStatementTranslator translator, NativeTranspiler.SimdMathPrecision precision,
            INamedTypeSymbol? job = null, Dictionary<string, string>? arrays = null)
        {
            var identifiers = syntax.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText).ToArray();
            var names = new HashSet<string>(identifiers.Concat(identifiers.Where(name => name != parallel.Counter).Select(name => "v_" + name)));
            string Local(string name)
            {
                while (!names.Add(name)) name += "_";
                return name;
            }

            string offset = Local("si");
            string lanes = Local("v_i");
            string laneBase = Local("v_base");
            string begin = Local("__dp_begin");
            string end = Local("__dp_end");
            string vectorEnd = Local("__simd_end");
            var analyzer = new SimdVariableAnalyzer(model, job, parallel.Counter);
            var generator = new SimdControlFlowGenerator(model, job, analyzer.Analyze(syntax), analyzer,
                indexParamName: parallel.Counter, simdIndexVar: lanes, batchOffsetVar: offset,
                simdMathPrecision: precision, nativeArrayParams: arrays, batchLoopVar: offset);
            var vectorBody = generator.Generate(parallel.Loop.Statement);
            if (vectorBody == null) return false;

            string disjoint = parallel.DisjointRanges("uint64_t");
            AppendAt(sb, 1, $"const int {begin} = {translator.CaptureExpression(parallel.Range.Start)};");
            AppendAt(sb, 1, $"const int {end} = {translator.CaptureExpression(parallel.Range.Bound)};");
            string independent = disjoint.Length != 0 ? $" && ({disjoint})" : "";
            AppendAt(sb, 1, $"const int {vectorEnd} = g_simdWidthInt == NSIMD_WIDTH && {end} > {begin}{independent}");
            AppendAt(sb, 2, $"? {end} - int((int64_t({end}) - {begin}) % NSIMD_WIDTH) : {begin};");
            AppendAt(sb, 1, $"const auto {laneBase} = simd_value<int>::sequence(0);");
            AppendAt(sb, 1, $"for (int {offset} = {begin}; {offset} < {vectorEnd}; {offset} += NSIMD_WIDTH) {{");
            AppendAt(sb, 2, $"simd_value<int> {lanes} = {laneBase} + {offset};");
            sb.Append(CodeIndent.Shift(vectorBody, 2));
            AppendAt(sb, 1, "}");
            AppendAt(sb, 1, $"for (int {parallel.Counter} = {vectorEnd}; {parallel.Counter} < {end}; ++{parallel.Counter}) {{");
            sb.Append(CodeIndent.Shift(translator.CaptureStatement(parallel.Loop.Statement), 2));
            AppendAt(sb, 1, "}");
            return true;
        }

        private static void AppendScalarLoopFallback(StringBuilder sb, CppPointerStatementTranslator translator,
            ForStatementSyntax loop, string condition)
        {
            AppendAt(sb, 1, $"if ({condition}) {{");
            sb.Append(CodeIndent.Shift(translator.CaptureStatement(loop), 2));
            AppendAt(sb, 2, "return;");
            AppendAt(sb, 1, "}");
        }

        // Only the complete reduction body is replaced. The outer iteration order stays intact so input and output may overlap.
        private static string? TryGenerateRowReduction(ForStatementSyntax outer, IntForLoop range, SemanticModel model,
            CppPointerStatementTranslator translator, Dictionary<string, string> arrays)
        {
            if (outer.Statement is not BlockSyntax { Statements.Count: 3 } block
                || block.Statements[0] is not LocalDeclarationStatementSyntax declaration
                || declaration.Declaration.Variables.Count != 1
                || declaration.Declaration.Variables[0] is not { Initializer.Value: { } initial } accumulator
                || model.GetDeclaredSymbol(accumulator) is not ILocalSymbol { Type.SpecialType: SpecialType.System_Single }
                || block.Statements[1] is not ForStatementSyntax inner || !TryGetZeroBasedLoop(inner, model, out var innerRange)
                || model.GetConstantValue(innerRange.Bound).Value is not int columns || columns <= 0
                || SingleStatement(inner.Statement) is not IfStatementSyntax { Else: null, Condition: BinaryExpressionSyntax comparison } condition
                || comparison.Kind() is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression)
                || SingleAssignment(condition.Statement) is not { Left: IdentifierNameSyntax update } assignment
                || update.Identifier.ValueText != accumulator.Identifier.ValueText
                || assignment.Right is not ElementAccessExpressionSyntax read
                || read.Expression is not IdentifierNameSyntax input || !IsFloatArray(input)
                || SingleAssignment(block.Statements[2]) is not { Left: ElementAccessExpressionSyntax store, Right: IdentifierNameSyntax result }
                || result.Identifier.ValueText != accumulator.Identifier.ValueText
                || store.Expression is not IdentifierNameSyntax output || !IsFloatArray(output))
                return null;

            string row = outer.Declaration!.Variables[0].Identifier.ValueText;
            string column = inner.Declaration!.Variables[0].Identifier.ValueText;
            if (store.ArgumentList.Arguments.Count != 1
                || !IsName(store.ArgumentList.Arguments[0].Expression, row)
                || read.ArgumentList.Arguments.Count != 1
                || read.ArgumentList.Arguments[0].Expression is not BinaryExpressionSyntax index
                || !index.IsKind(SyntaxKind.AddExpression) || !IsName(index.Right, column)
                || index.Left is not BinaryExpressionSyntax product || !product.IsKind(SyntaxKind.MultiplyExpression)
                || !IsName(product.Left, row) || model.GetConstantValue(product.Right).Value is not int stride
                || stride != columns)
                return null;

            bool readOnLeft = SyntaxFactory.AreEquivalent(comparison.Left, read);
            if (!readOnLeft && !SyntaxFactory.AreEquivalent(comparison.Right, read)) return null;
            if (!IsName(readOnLeft ? comparison.Right : comparison.Left, accumulator.Identifier.ValueText))
                return null;

            bool minimum = comparison.IsKind(SyntaxKind.LessThanExpression) == readOnLeft;
            if (model.GetConstantValue(initial).Value is not float seed || seed != (minimum ? float.MaxValue : -float.MaxValue))
                return null;

            var sb = new StringBuilder();
            string inputPointer = input.Identifier.ValueText + "_ptr";
            string predicate = minimum ? "n_cmp_lt_ps" : "n_cmp_gt_ps";
            string op = minimum ? "<" : ">";
            AppendAt(sb, 1, $"for (int {row} = 0; {row} < {translator.CaptureExpression(range.Bound)}; ++{row}) {{");
            AppendAt(sb, 2, $"{output.Identifier.ValueText}_ptr[{row}] = [](const float* rowData) {{");
            AppendAt(sb, 3, $"n_float best = n_set1_ps({translator.CaptureExpression(initial)});");
            AppendAt(sb, 3, $"const int aligned = ({columns} / NSIMD_WIDTH) * NSIMD_WIDTH;");
            AppendAt(sb, 3, "for (int offset = 0; offset < aligned; offset += NSIMD_WIDTH) {");
            AppendAt(sb, 4, "n_float candidate = n_load_ps(rowData + offset);");
            AppendAt(sb, 4, $"best = n_blendv_ps(best, candidate, {predicate}(candidate, best));");
            AppendAt(sb, 3, "}");
            AppendAt(sb, 3, "float lane[NSIMD_WIDTH];");
            AppendAt(sb, 3, "n_store_ps(lane, best);");
            AppendAt(sb, 3, "float h = lane[0];");
            AppendAt(sb, 3, "for (int offset = 1; offset < NSIMD_WIDTH; ++offset)");
            AppendAt(sb, 4, $"if (lane[offset] {op} h) h = lane[offset];");
            AppendAt(sb, 3, $"for (int offset = aligned; offset < {columns}; ++offset)");
            AppendAt(sb, 4, $"if (rowData[offset] {op} h) h = rowData[offset];");
            // Strict comparison retains the first of equal zeros, including its sign.
            AppendAt(sb, 3, "if (h == 0.0f)");
            AppendAt(sb, 4, $"for (int offset = 0; offset < {columns}; ++offset)");
            AppendAt(sb, 5, "if (rowData[offset] == 0.0f) { h = rowData[offset]; break; }");
            AppendAt(sb, 3, "return h;");
            AppendAt(sb, 2, $"}}({inputPointer} + {translator.CaptureExpression(product)});");
            AppendAt(sb, 1, "}");
            return sb.ToString();

            bool IsFloatArray(IdentifierNameSyntax id)
                => model.GetSymbolInfo(id).Symbol is IParameterSymbol parameter
                    && arrays.TryGetValue(parameter.Name, out var type) && type == "float";
        }

        private static StatementSyntax? SingleStatement(StatementSyntax statement)
            => statement is BlockSyntax block ? (block.Statements.Count == 1 ? block.Statements[0] : null) : statement;

        private static AssignmentExpressionSyntax? SingleAssignment(StatementSyntax statement)
            => SingleStatement(statement) is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ? assignment : null;

        private static bool IsName(ExpressionSyntax expression, string name)
            => expression is IdentifierNameSyntax id && id.Identifier.ValueText == name;

        private static string GenerateCppFunctionSignature(IMethodSymbol method, bool fullyQualified)
        {
            var returnType = NativeTranspiler.MapCSharpTypeToCpp(method.ReturnType);
            // MapCSharpTypeToCpp 已处理指针类型（追加 *），此处只需处理引用类型返回指针
            if (!(method.ReturnType is IPointerTypeSymbol) &&
                method.ReturnType.SpecialType != SpecialType.System_Void &&
                !method.ReturnType.IsValueType) returnType += "*";

            var funcName = fullyQualified ? GetCppFunctionName(method) : method.Name;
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
            if (fullyQualified)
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
