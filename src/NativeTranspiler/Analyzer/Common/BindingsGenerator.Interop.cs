using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;


using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class BindingsGenerator
    {

        private static void GenerateMethodExport(StringBuilder sb, IMethodSymbol method, bool useMT, bool isIspc, ISet<string> exports)
        {
            string suffix = useMT ? "_mt" : "";
            var parameters = BuildMethodNativeParams(method, isIspc);
            if (useMT) parameters.Add("int numTasks");
            EmitExportCall(sb, "private", method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                method.Name + suffix + "_Native", CppGenerator.GetCppFunctionName(method) + suffix, parameters, exports, requiresIspc: isIspc);
        }

        private static void EmitExportCall(StringBuilder sb, string visibility, string returnType, string method,
            string export, List<string> parameters, ISet<string> exports, bool checkedBatch = false, bool requiresIspc = false)
        {
            string signature = string.Join(", ", parameters);
            var parsed = SyntaxFactory.ParseParameterList("(" + signature + ")").Parameters;
            EmitRefreshablePtrField(sb, "s_" + method + "Entry", checkedBatch ? export : export + "_Checked", exports,
                checkedEntry: !checkedBatch);
            AppendAt(sb, 2, $"{visibility} static {returnType} {method}({signature})");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, "using var __exports = NativeJobScheduler.EnterNativeExports();");
            if (requiresIspc)
                AppendAt(sb, 3, "if (!NativeJobScheduler.CanUseIspcJobs) throw new PlatformNotSupportedException(\"This native binding requires ISPC kernels.\");");
            AppendAt(sb, 3, "ApplyRegistrations();");
            if (checkedBatch)
                AppendAt(sb, 3, $"NativeJobScheduler.RunNativeBatch(s_{method}Entry, (void*)__job, __count, __startIndex);");
            else
            {
                bool returnsValue = returnType != "void";
                if (returnsValue) AppendAt(sb, 3, $"{returnType} __entJoyResult;");
                var types = parsed.Select(p => p.Type.ToString()).Prepend("void*").Append("byte*");
                var args = parsed.Select(p => p.Identifier.Text).Prepend(returnsValue ? "&__entJoyResult" : "null");
                AppendAt(sb, 3, $"NativeJobScheduler.ThrowNativeExecutionError(((delegate* unmanaged[Cdecl]<{string.Join(", ", types)}>)s_{method}Entry)({string.Join(", ", args)}));");
                if (returnsValue) AppendAt(sb, 3, "return __entJoyResult;");
            }
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }

        private static void GenerateMethodWrapper(StringBuilder sb, IMethodSymbol method, bool useMT, bool isIspc)
        {
            var returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var methodName = method.Name;
            var parameters = method.Parameters.Select(p => $"{GetCSharpParameterType(p)} {p.Name}");
            AppendAt(sb, 2, $"public static {returnType} {methodName}({string.Join(", ", parameters)})");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, "unsafe {");
            // 直调执行窗口：Begin 在调用前开窗口（当前线程泳道，事件驱动），
            // finally 确保无论异常与否都关闭窗口并上报共享时间线段。
            AppendAt(sb, 3, $"ulong __dbgId = NativeJobScheduler.BeginDirectCall(\"{methodName}\", {(useMT ? "(uint)Environment.ProcessorCount" : "1u")});");
            AppendAt(sb, 3, "try {");
            if (method.ReturnType.SpecialType != SpecialType.System_Void)
                sb.Append("                return ");
            else
                sb.Append("                ");

            var args = BuildMethodCallArgs(method, isIspc);
            if (useMT) args.Add("Environment.ProcessorCount");
            sb.Append($"{methodName}{(useMT ? "_mt" : "")}_Native(");
            sb.Append(string.Join(", ", args));
            sb.AppendLine(");");
            AppendAt(sb, 3, "}");
            AppendAt(sb, 3, "finally { NativeJobScheduler.EndDirectCall(__dbgId); }");
            AppendAt(sb, 3, "}");
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }

        private static void GenerateManagedMethodWrapper(StringBuilder sb, IMethodSymbol method, Compilation compilation)
        {
            string returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string parameters = string.Join(", ", method.Parameters.Select(p => $"{GetCSharpParameterType(p)} @{p.Name}"));
            string arguments = string.Join(", ", method.Parameters.Select(p => p.RefKind switch
            {
                RefKind.Ref => $"ref @{p.Name}",
                RefKind.In => $"in @{p.Name}",
                RefKind.Out => $"out @{p.Name}",
                _ => $"@{p.Name}"
            }));
            var owner = method.ContainingType;
            string ownerName = owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string target = $"{ownerName}.@{method.Name}";
            if (!compilation.IsSymbolAccessibleWithin(method, compilation.Assembly))
            {
                string suffix = CppGenerator.GetCppFunctionName(method);
                string delegateType = $"__Managed_{suffix}";
                target = $"__managed_{suffix}";
                var names = new Stack<string>();
                for (var type = owner; type != null; type = type.ContainingType) names.Push(type.MetadataName);
                string prefix = owner.ContainingNamespace.IsGlobalNamespace ? "" : owner.ContainingNamespace + ".";
                string ownerExpression = compilation.IsSymbolAccessibleWithin(owner, compilation.Assembly)
                    ? $"typeof({ownerName})" : $"typeof(NativeExports).Assembly.GetType(\"{prefix}{string.Join("+", names)}\", true)";
                AppendAt(sb, 2, $"private delegate {returnType} {delegateType}({parameters});");
                AppendAt(sb, 2, $"private static readonly {delegateType} {target} = ({delegateType})Delegate.CreateDelegate(typeof({delegateType}), {ownerExpression}, \"{method.Name}\");");
            }
            AppendAt(sb, 2, $"public static {returnType} @{method.Name}({parameters}) => {target}({arguments});");
        }

        private static void GenerateJobExports(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation, JobFacts facts, ISet<string> exports)
        {
            if (facts.IsChunk) return;
            if (facts.IsRange)
            {
                // 非 MT：批量入口只经 `s_*_BatchFuncPtr` 的函数指针直调（bool 变体由原生侧按掩码选择），
                // 因此不再发射 `[DllImport] ..._Execute_Batch[..]`——生成代码里没有调用点。
                // MT：`_mt` 变体是托管 thunk 的目标，必须保留声明。
                if (facts.UsesIspcMT)
                {
                    var batchFuncName = CppJobGenerator.GetCppJobFunctionName(jobStruct, isBatch: true);
                    var batchParams = new List<string> { "IntPtr __job", "int __startIndex", "int __count" };

                    var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
                    var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
                    var boolFields = methodSyntax == null ? new List<IFieldSymbol>()
                        : NativeTranspileValidator.GetBoolVariantFields(jobStruct, compilation.GetSemanticModel(methodSyntax.SyntaxTree))
                            .Where(field => field.Type.SpecialType == SpecialType.System_Boolean).ToList();

                    foreach (var (_, values) in BoolVariants.Enumerate(boolFields.Count))
                    {
                        string suffix = BoolVariants.Suffix(values);
                        EmitExportCall(sb, "private", "void", BindingsNames.BatchExecuteMethod(jobStruct, suffix + "_mt"),
                            $"{batchFuncName}{suffix}_mt", batchParams, exports, checkedBatch: true, requiresIspc: true);
                    }
                }
                else if (facts.IsFor)
                {
                    // `IJobFor` 的 index 形 adapter getter
                    //（`void(void*, int)`，供 `ScheduleFor` 的单线程串行语义直调）。
                    string export = CppJobGenerator.GetIndexAdapterFunctionName(jobStruct);
                    exports.Add(export);
                    EmitAdapterGetter(sb, BindingsNames.IndexAdapterGetter(jobStruct), export);
                }
            }
            else
            {
                var singleFuncName = CppJobGenerator.GetCppJobFunctionName(jobStruct);
                var singleParams = BuildJobDllImportParams(jobStruct);
                EmitExportCall(sb, "public", "void", BindingsNames.ExecuteMethod(jobStruct), singleFuncName, singleParams, exports, requiresIspc: facts.IsIspc);
            }
            sb.AppendLine();
        }

        /// <summary>
        /// 发射一个"按名从当前句柄取导出"的 adapter getter（不能用 `[DllImport]`：其解析结果被运行时
        /// 按 (程序集, 库名) 缓存，换文件也不重新咨询 ⇒ 热重载后仍打进旧模块）。
        /// ⚠ 名字必须与 DLL 导出严格一致：`GetNativeExportPtr` 对不存在的名字抛异常（显式失败，不静默）。
        /// </summary>
        private static void EmitAdapterGetter(StringBuilder sb, string csMethodName, string entryPointName)
        {
            AppendAt(sb, 2, $"private static IntPtr {csMethodName}()");
            AppendAt(sb, 3, $"=> EntJoy.JobSystem.NativeJobScheduler.GetNativeExportPtr(\"{entryPointName}\");");
        }

        // 辅助：构建参数列表
        private static List<string> BuildMethodNativeParams(IMethodSymbol method, bool isIspc)
        {
            var parameters = new List<string>();
            foreach (var param in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(param.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(param.Type, Config.NativeList))
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(param.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        parameters.Add($"EntJoy.Collections.UnsafeList<{csElementType}>* {param.Name}_listData");
                    }
                    else
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(param.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        parameters.Add($"{csElementType}* {param.Name}_ptr, int {param.Name}_length");
                    }
                }
                else if (param.Type is IPointerTypeSymbol)
                {
                    var type = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    parameters.Add($"{type} {param.Name}_ptr");
                }
                else if (isIspc || param.RefKind == RefKind.Ref || param.RefKind == RefKind.Out)
                {
                    // ref/out：指针 ABI
                    var csType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    parameters.Add($"{csType}* {param.Name}_ptr");
                }
                else
                {
                    // 按值参数：与 C++ 侧一致按值传递（C# 值参数语义即副本）
                    var csType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    parameters.Add($"{csType} {param.Name}");
                }
            }
            return parameters;
        }

        private static List<string> BuildMethodCallArgs(IMethodSymbol method, bool isIspc)
        {
            var args = new List<string>();
            foreach (var param in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(param.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(param.Type, Config.NativeList))
                    {
                        args.Add($"{param.Name}.GetListData()");
                    }
                    else
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(param.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        string getter = NativeTranspiler.IsReadOnlyNativeArray(param.Type) ? "GetUnsafeReadOnlyPtr" : "GetUnsafePtr";
                        args.Add($"({csElementType}*){param.Name}.{getter}(), {param.Name}.Length");
                    }
                }
                else if (param.Type is IPointerTypeSymbol)
                {
                    args.Add(param.Name);
                }
                else if (param.RefKind == RefKind.Ref || param.RefKind == RefKind.Out)
                {
                    var csType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    args.Add($"({csType}*)Unsafe.AsPointer(ref {param.Name})");
                }
                else if (isIspc && param.RefKind == RefKind.In)
                {
                    var csType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    args.Add($"({csType}*)Unsafe.AsPointer(ref Unsafe.AsRef(in {param.Name}))");
                }
                else if (isIspc)
                {
                    args.Add($"&{param.Name}");
                }
                else
                {
                    // 按值参数：与 C++ 侧一致直接传值
                    args.Add(param.Name);
                }
            }
            return args;
        }

        private static List<string> BuildJobDllImportParams(INamedTypeSymbol jobStruct)
        {
            var parameters = new List<string>();
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod.Parameters.Length == 1 && executeMethod.Parameters[0].Type.SpecialType == SpecialType.System_Int32)
                parameters.Add($"int {executeMethod.Parameters[0].Name}");

            AppendFieldDllImportParams(jobStruct, parameters);
            return parameters;
        }

        private static void AppendFieldDllImportParams(INamedTypeSymbol jobStruct, List<string> parameters)
        {
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeList))
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(field.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        parameters.Add($"EntJoy.Collections.UnsafeList<{csElementType}>* {field.Name}_listData");
                    }
                    else
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(field.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        parameters.Add($"{csElementType}* {field.Name}_ptr, int {field.Name}_length");
                    }
                }
                else if (field.Type is IPointerTypeSymbol pointerField)
                {
                    // 此处生成的是托管 trampoline 的 C# 方法签名，不能用 C++ 类型名 ——
                    // `MapCSharpTypeToCpp` 对用户结构体会给出 `EntJoy::ECS::X*`，C# 侧解析为"别名"⇒ CS0432
                    //（基元指针 `int*`/`void*` 两语言同名，所以此前没有暴露）。
                    // 正确做法：取被指类型的 C# 限定名再加 `*`。
                    var csPointeeType = pointerField.PointedAtType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    parameters.Add($"{csPointeeType}* {field.Name}_ptr");
                }
                else
                {
                    var csType = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    parameters.Add($"{csType}* {field.Name}_ptr");
                }
            }
        }

        private static string GetCSharpParameterType(IParameterSymbol param)
        {
            var typeName = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return param.RefKind switch
            {
                RefKind.Ref => "ref " + typeName,
                RefKind.In => "in " + typeName,
                RefKind.Out => "out " + typeName,
                _ => typeName
            };
        }
    }
}
