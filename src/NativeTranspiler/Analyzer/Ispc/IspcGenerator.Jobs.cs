// IspcGenerator.cs — 统一 ISPC 代码生成器
//   合并了原 IspcMethodGenerator.cs + IspcJobGenerator.cs 的功能，
//   共享 NativeList 上下文结构、类型转换、回调生成等逻辑。
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer.Common
{
    public static partial class IspcGenerator
    {

        //                       公共 API：静态方法
        // (isoc 方法级入口已拆分至 IspcGenerator.Method.cs)
        //                       公共 API：Job 结构体

        /// <summary>判断是否为纯 IJob（非 ParallelFor/For）</summary>
        public static bool IsIJob(INamedTypeSymbol jobStruct) =>
            jobStruct.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJob)) &&
            !CppJobGenerator.IsParallelForJob(jobStruct) &&
            !CppJobGenerator.IsForJob(jobStruct) &&
            !CppJobGenerator.IsChunkJob(jobStruct);

        /// <summary>获取 ISPC 基础函数名</summary>
        public static string GetIspcBaseName(INamedTypeSymbol jobStruct)
        {
            bool isBatch = CppJobGenerator.IsParallelForJob(jobStruct) || CppJobGenerator.IsForJob(jobStruct);
            return CppJobGenerator.GetCppJobFunctionName(jobStruct, isBatch: isBatch);
        }

        /// <summary>生成 Job 的 ISPC 源文件</summary>
        public static string GenerateIspcSource(INamedTypeSymbol jobStruct, Compilation compilation, HashSet<INamedTypeSymbol> userStructs)
        {
            var sb = new StringBuilder();
            var baseName = GetIspcBaseName(jobStruct);
            sb.AppendLine($"// Auto-generated ISPC source for {jobStruct.Name}");

            var fields = GetFieldsFromJob(jobStruct);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null)
            {
                sb.AppendLine("// Error: missing Execute method.");
                return sb.ToString();
            }
            var includes = CollectMethodIncludes(executeMethod, compilation, fields);
            if (CppJobGenerator.IsChunkJob(jobStruct))
            {
                foreach (var component in CppJobGenerator.CollectChunkNativeArrayTypes(jobStruct, compilation))
                    includes.Add(NativeTranspiler.GeneratedComponentsBaseName);
            }
            // SendEvent: 事件类型 include（ISPC 侧 SendEvent 生成的代码引用事件类型结构）
            foreach (var evtType in CppJobGenerator.CollectSendEventTypes(jobStruct, compilation))
                includes.Add(NativeTranspiler.GeneratedComponentsBaseName);
            WriteIspcPreamble(sb, includes.OrderBy(x => x));

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null)
            {
                sb.AppendLine("// Error: no Execute body found.");
                return sb.ToString();
            }

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            if (CppJobGenerator.IsEntityJob(jobStruct) || CppJobGenerator.IsChunkJob(jobStruct))
            {
                GenerateIspcChunkFunction(sb, baseName + "_impl", jobStruct, compilation, semanticModel, methodSyntax);
            }
            else if (IsIJob(jobStruct))
            {
                // IJob: 无循环、无 __startIndex/__count，单次执行
                GenerateIspcIJobFunction(sb, baseName + "_impl", jobStruct, semanticModel, methodSyntax);
            }
            else
            {
                GenerateIspcRangeEntries(sb, baseName, jobStruct, fields, semanticModel, methodSyntax, useTasks: false);
            }

            return sb.ToString();
        }

        /// <summary>生成 Job 的 ISPC 多任务源文件</summary>
        public static string GenerateIspcMTSource(INamedTypeSymbol jobStruct, Compilation compilation, HashSet<INamedTypeSymbol> userStructs)
        {

            // chunk 级作业的并行度由调度器跨 chunk 提供：chunk 内再开 ISPC 任务会与外层线程池嵌套，
            // 且单个 chunk（16 KiB ≈ 数百实体）远小于 ISPC 任务的合理粒度。NT038 已拦截这种组合。
            if (CppJobGenerator.IsChunkJob(jobStruct))
                return "// ISPC MT is not generated for IJobChunk / IJobEntity jobs.";

            if (!CppJobGenerator.IsParallelForJob(jobStruct) && !CppJobGenerator.IsForJob(jobStruct))
                return "// ISPC MT only supports IJobParallelFor / IJobFor.";

            var sb = new StringBuilder();
            var baseName = GetIspcBaseName(jobStruct);
            sb.AppendLine($"// Auto-generated ISPC MT source for {jobStruct.Name}");

            var fields = GetFieldsFromJob(jobStruct);
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null)
            {
                sb.AppendLine("// Error: missing Execute method.");
                return sb.ToString();
            }
            var includes = CollectMethodIncludes(executeMethod, compilation, fields);
            WriteIspcPreamble(sb, includes.OrderBy(x => x));

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return "// Error: no Execute body";

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            GenerateIspcRangeEntries(sb, baseName, jobStruct, fields, semanticModel, methodSyntax, useTasks: true);
            return sb.ToString();
        }

        private static void GenerateIspcRangeEntries(StringBuilder sb, string baseName, INamedTypeSymbol jobStruct,
            List<(ITypeSymbol type, string name)> fields, SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, bool useTasks)
        {
            var boolFields = NativeTranspileValidator.GetBoolVariantFields(jobStruct, semanticModel);
            string indexName = methodSyntax.ParameterList.Parameters[0].Identifier.Text;
            string parameters = BuildIspcParamList(fields, true);
            string arguments = BuildIspcCallArgs(fields, true);
            string entryKind = useTasks ? "task" : "export";
            string entrySuffix = useTasks ? "_task" : "_impl";
            string bodyName = baseName + (useTasks ? "__task_body" : "__body");
            bool hasVariants = boolFields.Count > 0;
            if (hasVariants)
            {
                // 内联共享体，让每个入口的布尔常量在 ISPC 编译时折叠。
                var variant = new BoolVariant(boolFields, boolFields.Select(_ => false).ToList());
                string bodyParams = string.Join(", ", boolFields.Select(f => "uniform bool " + BoolVariant.TemplateParamName(f)));
                if (useTasks) bodyParams += ", uniform int taskIndex, uniform int taskCount";
                GenerateIspcRangeFunction(sb, $"static inline void {bodyName}({bodyParams}, {parameters})",
                    jobStruct, semanticModel, methodSyntax, indexName, useTasks, variant, sharedBody: true);
                sb.AppendLine();
            }

            foreach (var (_, values) in BoolVariants.Enumerate(boolFields.Count))
            {
                string variantName = baseName + BoolVariants.Suffix(values);
                string functionName = variantName + entrySuffix;
                string signature = $"{entryKind} void {functionName}({parameters})";
                if (hasVariants)
                {
                    var variant = new BoolVariant(boolFields, values);
                    string taskArgs = useTasks ? "taskIndex, taskCount, " : "";
                    sb.AppendLine(signature);
                    sb.AppendLine("{");
                    AppendAt(sb, 1, $"{bodyName}({variant.TemplateArguments()}, {taskArgs}{arguments});");
                    sb.AppendLine("}");
                }
                else
                {
                    GenerateIspcRangeFunction(sb, signature, jobStruct, semanticModel, methodSyntax, indexName, useTasks, null);
                }
                if (hasVariants || useTasks) sb.AppendLine();
                if (useTasks)
                {
                    GenerateIspcMTEntry(sb, variantName + "_mt_impl", parameters, arguments, functionName);
                    sb.AppendLine();
                }
            }
        }

        /// <summary>生成 Job 的 C++ Wrapper（单线程）</summary>
        public static string GenerateCppWrapper(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            if (CppJobGenerator.IsEntityJob(jobStruct))
            {
                // IJobEntity + ISPC: 使用 chunk 级 wrapper（绕过 EntityBatch 开销）
                var attrSym = AttributeHelper.GetAttributeSymbol(compilation);
                bool isIspc = AttributeHelper.IsIspcBackend(jobStruct, attrSym);
                if (isIspc)
                    return GenerateCppChunkWrapper(jobStruct, compilation);
                return GenerateCppEntityBatchWrapper(jobStruct, compilation);
            }

            if (CppJobGenerator.IsChunkJob(jobStruct))
                return GenerateCppChunkWrapper(jobStruct, compilation);

            return GenerateCppJobWrapper(jobStruct, compilation, useTasks: false);
        }

        /// <summary>生成 Job 的 C++ Wrapper（多线程）</summary>
        public static string GenerateCppWrapperMT(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            // chunk 级作业的并行度由调度器提供。
            if (CppJobGenerator.IsChunkJob(jobStruct))
                return "// ISPC MT wrapper is not generated for IJobChunk / IJobEntity jobs.";
            if (!CppJobGenerator.IsParallelForJob(jobStruct) && !CppJobGenerator.IsForJob(jobStruct))
                return "// IJob does not have MT version.";

            return GenerateCppJobWrapper(jobStruct, compilation, useTasks: true);
        }

        private static string GenerateCppJobWrapper(INamedTypeSymbol jobStruct, Compilation compilation, bool useTasks)
        {
            var sb = new StringBuilder();
            string ispcBase = GetIspcBaseName(jobStruct);
            string taskSuffix = useTasks ? "_mt" : "";
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeContainers.h\"");
            if (!useTasks)
                foreach (var include in CppJobGenerator.CollectJobStructIncludes(jobStruct, compilation))
                    sb.AppendLine($"#include \"{include}.h\"");
            sb.AppendLine($"#include \"{ispcBase}{taskSuffix}_ispc.h\"");
            if (useTasks) sb.AppendLine("#include <thread>");
            sb.AppendLine("#include \"NativeGeneratedSupport.h\"");
            sb.AppendLine();

            var fields = GetFieldsFromJob(jobStruct);
            bool hasBatch = CppJobGenerator.IsParallelForJob(jobStruct) || CppJobGenerator.IsForJob(jobStruct);
            string cppParamList = hasBatch
                ? "void* __job, int __startIndex, int __count"
                : BuildCppWrapperParamList(fields, hasBatch);

            int boolCount = 0;
            if (hasBatch)
            {
                var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
                var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                boolCount = NativeTranspileValidator.GetBoolVariantFields(jobStruct, semanticModel).Count;
            }

            string listViews = BuildCppListViews(fields);
            string callArgs = BuildIspcCallArgsForWrapper(fields, hasBatch);
            if (useTasks) callArgs += ", numTasks";
            foreach (var (_, values) in BoolVariants.Enumerate(boolCount))
            {
                string funcName = ispcBase + BoolVariants.Suffix(values) + taskSuffix;
                sb.AppendLine($"GENERATED_API void CALLINGCONVENTION {funcName}({cppParamList})");
                sb.AppendLine("{");
                if (hasBatch) CppJobGenerator.AppendContextFieldDeclarations(jobStruct, sb);
                sb.Append(listViews);
                if (useTasks) AppendAt(sb, 1, "int numTasks = std::thread::hardware_concurrency();");
                AppendAt(sb, 1, $"ispc::{funcName}_impl({callArgs});");
                sb.AppendLine("}");
                sb.AppendLine();
            }
            if (!hasBatch) sb.AppendLine($"EJ_CHECKED_ENTRY({ispcBase})");
            return sb.ToString();
        }

        /// <summary>
        /// 检测 Job 的 Execute 方法中是否有 NativeArray 被同时读写
        /// （即执行 read-modify-write 自修改操作）。
        ///
        /// 注意：简单的 read-modify-write 模式（如 pos = arr[i]; ... arr[i] = pos;）
        /// 在 foreach 下是安全的，因为每个 SIMD lane 处理不同的 index。
        /// 只有通过 UnsafeUtility.ArrayElementAsRef 获取 ref 并修改时，
        /// 才需要 uniform for 保护（因为 ref 可能指向同一位置）。
        /// </summary>
        private static bool HasSelfModifyingNativeArray(
            INamedTypeSymbol jobStruct, SemanticModel semanticModel)
        {
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null) return false;
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return false;

            // 收集所有 NativeArray 字段名
            var nativeArrayFields = new HashSet<string>();
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeArray))
                    nativeArrayFields.Add(field.Name);
            }
            if (nativeArrayFields.Count == 0) return false;

            // 检测方法调用中的 ref 参数传递（如 UnsafeUtility.ArrayElementAsRef）
            // 这是唯一需要 uniform for 的情况，因为 ref 可能指向同一位置
            foreach (var node in methodSyntax.Body.DescendantNodes())
            {
                if (node is InvocationExpressionSyntax inv)
                {
                    var sym = semanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                    if (sym != null && sym.Name == Config.ArrayElementAsRef &&
                        sym.ContainingType?.ToDisplayString() == "EntJoy.Collections.UnsafeUtility")
                    {
                        if (inv.ArgumentList.Arguments.Count >= 1 &&
                            inv.ArgumentList.Arguments[0].Expression is IdentifierNameSyntax arrId)
                        {
                            string name = arrId.Identifier.Text;
                            if (nativeArrayFields.Contains(name))
                                return true; // ArrayElementAsRef 需要 uniform for
                        }
                    }
                }
            }

            // 简单的 arr[i] = f(arr[i]) 模式在 foreach 下安全
            return false;
        }

        private static void GenerateIspcRangeFunction(StringBuilder sb, string signature,
            INamedTypeSymbol jobStruct, SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, string indexParamName, bool useTasks,
            BoolVariant? constBool, bool sharedBody = false)
        {
            sb.AppendLine(signature);
            sb.AppendLine("{");

            bool useUniformLoop = useTasks || CheckAtomicOperations(jobStruct, semanticModel).usesReturnValue
                || HasSelfModifyingNativeArray(jobStruct, semanticModel)
                || HasMutableValueFields(jobStruct, semanticModel, methodSyntax);
            AppendUniformVariableDeclarations(sb, jobStruct, forceUniform: useUniformLoop);
            var translator = sharedBody
                ? IspcStatementTranslator.ForSharedBody(semanticModel, jobStruct, constBool!, useUniformVars: useUniformLoop)
                : new IspcStatementTranslator(semanticModel, jobStruct, constBool, useUniformVars: useUniformLoop);
            // Execute 内的 return 结束当前索引。
            translator.SetInsideBatchIndexLoop(true);

            if (useUniformLoop)
            {
                string start = "__startIndex";
                string end = "__startIndex + __count";
                if (useTasks)
                {
                    sb.AppendLine($"{Indent}uniform int n_per_task = max(1, (int)(__count / taskCount));");
                    sb.AppendLine($"{Indent}uniform int start = __startIndex + taskIndex * n_per_task;");
                    sb.AppendLine($"{Indent}uniform int end = (taskIndex == taskCount - 1) ? (__startIndex + __count) : min(start + n_per_task, __startIndex + (int)__count);");
                    start = "start";
                    end = "end";
                }

                sb.AppendLine($"{Indent}// 仅 lane 0 执行 uniform for 循环（防止重复处理同一 ID）");
                sb.AppendLine($"{Indent}if (programIndex != 0) return;");
                sb.AppendLine();
                sb.AppendLine($"{Indent}for (uniform int {indexParamName} = {start}; {indexParamName} < {end}; {indexParamName}++) {{");
                AppendIspcBody(sb, translator.Translate(methodSyntax.Body), useTasks ? 1 : 2);
            }
            else
            {
                // 零基 foreach + 相对寻址：ISPC 只有在索引相对批起点时才把 `A[index + k]` 的
                // 常量偏移折进指令位移；绝对区间会让它为每个 k 现算一次字节偏移。
                sb.AppendLine($"{Indent}foreach ({IspcStatementTranslator.BatchRelativeVar} = 0 ... __count) {{");
                translator.SetInsideForeach(true);
                translator.SetBatchRelativeIndex("__startIndex", ExecuteIndexParameter(semanticModel, methodSyntax, indexParamName));
                var bodyCode = translator.Translate(methodSyntax.Body);
                // 索引变量只有体内真的用到才声明：体内一律相对批起点寻址时，它是个没人读的变量。
                if (System.Text.RegularExpressions.Regex.IsMatch(bodyCode, $@"\b{indexParamName}\b"))
                    sb.AppendLine($"{Indent}    int {indexParamName} = {IspcStatementTranslator.BatchRelativeVar} + __startIndex;");
                AppendIspcBody(sb, bodyCode, 2);
            }
            sb.AppendLine($"{Indent}}}");
            sb.AppendLine("}");
        }

        /// <summary>Execute 的索引形参符号；找不到时返回 null（批内相对寻址会因此关闭，退回绝对寻址）。</summary>
        private static IParameterSymbol ExecuteIndexParameter(SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax, string indexParamName)
        {
            foreach (var parameter in methodSyntax.ParameterList.Parameters)
            {
                if (parameter.Identifier.Text != indexParamName) continue;
                if (semanticModel.GetDeclaredSymbol(parameter) is IParameterSymbol symbol) return symbol;
            }
            return null;
        }

        /// <summary>生成 IJob 的 ISPC 函数（无循环、无 __startIndex/__count）</summary>
        private static void GenerateIspcIJobFunction(StringBuilder sb, string functionName,
            INamedTypeSymbol jobStruct, SemanticModel semanticModel,
            MethodDeclarationSyntax methodSyntax)
        {
            var fields = GetFieldsFromJob(jobStruct);
            // IJob: 无 __startIndex/__count，直接传入 field ptrs
            var paramsList = BuildIspcParamList(fields, false);
            sb.AppendLine($"export void {functionName}({paramsList})");
            sb.AppendLine("{");
            AppendUniformVariableDeclarations(sb, jobStruct);

            // 整个 Execute 体就是一个逐元素循环时，去掉 lane 守卫改发 foreach：
            // 否则 IJob 在 ISPC 里只有一个 lane 干活，比 C++ 的自动向量化还慢。
            if (DataParallelLoop.AnalyzeSole(methodSyntax.Body, semanticModel) is { } parallel)
            {
                var parallelTranslator = new IspcStatementTranslator(semanticModel, jobStruct, null, false, useUniformVars: false);
                string startText = parallelTranslator.CaptureExpression(parallel.Range.Start);
                string boundText = parallelTranslator.CaptureExpression(parallel.Range.Bound);
                parallelTranslator.SetInsideForeach(true);
                string vectorBody = parallel.Loop.Statement is BlockSyntax parallelBlock
                    ? parallelTranslator.Translate(parallelBlock)
                    : parallelTranslator.TranslateSingleStatement(parallel.Loop.Statement);
                if (AppendIspcDataParallelLoop(sb, parallel, startText, boundText, vectorBody))
                {
                    sb.AppendLine("}");
                    return;
                }
            }

            sb.AppendLine($"{Indent}if (programIndex != 0) return;");

            var translator = new IspcStatementTranslator(semanticModel, jobStruct, null, false, useUniformVars: true);
            var bodyCode = translator.Translate(methodSyntax.Body);
            AppendIspcBody(sb, bodyCode);
            sb.AppendLine("}");
        }

        /// <summary>
        /// 检查 Job 是否使用了原子操作，并且是否使用了返回值。
        /// </summary>
        private static bool HasMutableValueFields(INamedTypeSymbol job, SemanticModel model, MethodDeclarationSyntax method)
        {
            bool IsValueField(ExpressionSyntax expression)
            {
                while (expression is ParenthesizedExpressionSyntax parentheses) expression = parentheses.Expression;
                if (expression is MemberAccessExpressionSyntax member)
                {
                    if (member.IsKind(SyntaxKind.PointerMemberAccessExpression)) return false;
                    if (member.Expression is not ThisExpressionSyntax) return IsValueField(member.Expression);
                }
                return model.GetSymbolInfo(expression).Symbol is IFieldSymbol field && !field.IsStatic
                    && SymbolEqualityComparer.Default.Equals(field.ContainingType, job)
                    && field.Type is not IPointerTypeSymbol && !NativeTranspiler.IsEntJoyNativeContainerType(field.Type);
            }
            return method.Body != null && method.Body.DescendantNodes().Any(node => node switch
            {
                AssignmentExpressionSyntax assignment => IsValueField(assignment.Left),
                PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression)
                    || prefix.IsKind(SyntaxKind.PreDecrementExpression) || prefix.IsKind(SyntaxKind.AddressOfExpression) => IsValueField(prefix.Operand),
                PostfixUnaryExpressionSyntax postfix => IsValueField(postfix.Operand),
                ArgumentSyntax argument when argument.RefOrOutKeyword.RawKind != 0 => IsValueField(argument.Expression),
                _ => false
            });
        }

        private static (bool hasAtomics, bool usesReturnValue) CheckAtomicOperations(
            INamedTypeSymbol jobStruct, SemanticModel semanticModel)
        {
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null) return (false, false);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return (false, false);

            bool hasAtomics = false;
            bool usesReturnValue = false;

            foreach (var inv in methodSyntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var sym = semanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (sym == null || sym.ContainingType?.ToDisplayString() != "System.Threading.Interlocked")
                    continue;

                hasAtomics = true;

                // 检查 Interlocked.Add/Increment/Decrement 的返回值是否被使用
                // 如果调用是表达式语句（直接分号结尾），则返回值被丢弃 → 盲递增
                // 如果调用在赋值、二元运算、return、或者其他表达式中 → 返回值被使用
                var parent = inv.Parent;
                bool isUsed = parent switch
                {
                    ExpressionStatementSyntax => false,          // x.Add(); → 返回值丢弃
                    EqualsValueClauseSyntax eq when eq.Parent is VariableDeclaratorSyntax => true, // int v = x.Add();
                    AssignmentExpressionSyntax => true,          // v = x.Add();
                    BinaryExpressionSyntax => true,              // x.Add() - 1
                    ReturnStatementSyntax => true,               // return x.Add();
                    ArgumentSyntax => true,                      // Foo(x.Add())
                    PrefixUnaryExpressionSyntax => true,         // -x.Add()
                    PostfixUnaryExpressionSyntax => true,        // x.Add()++
                    ConditionalExpressionSyntax => true,         // x.Add() ? a : b
                    _ => false
                };

                if (isUsed)
                    usesReturnValue = true;
            }

            return (hasAtomics, usesReturnValue);
        }

        private static void GenerateIspcMTEntry(StringBuilder sb, string entryName, string parameters, string arguments, string taskName)
        {
            sb.AppendLine($"export void {entryName}({parameters}, uniform int numTasks)");
            sb.AppendLine("{");
            AppendAt(sb, 1, $"launch[max(1, numTasks)] {taskName}({arguments});");
            AppendAt(sb, 1, "sync;");
            sb.AppendLine("}");
        }

        private static void AppendUniformVariableDeclarations(StringBuilder sb, INamedTypeSymbol jobStruct, bool forceUniform = false)
        {
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (field.Type is IPointerTypeSymbol) continue;
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type)) continue;
                var cppType = NativeTranspiler.MapCSharpTypeToCpp(field.Type);
                // 标量字段（float/int/bool 等）和向量类型（float2/int2/uint2）声明为 uniform，
                // 避免 ISPC 每 lane 一份冗余拷贝和 read-broadcast 开销。
                bool isScalarOrVec = field.Type.SpecialType != SpecialType.None ||
                    field.Type.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyMathematics;
                string uniform = isScalarOrVec || forceUniform ? "uniform " : "";
                sb.AppendLine($"{Indent}{uniform}{IspcTypeMapper.FromCpp(cppType)} {field.Name} = *{field.Name}_ptr;");
            }
        }

    }
}
