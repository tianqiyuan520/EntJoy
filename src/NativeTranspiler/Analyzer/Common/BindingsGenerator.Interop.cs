using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;


using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class BindingsGenerator
    {

        private static void GenerateMethodDllImportMT(StringBuilder sb, IMethodSymbol method)
        {
            var cppFunctionName = CppGenerator.GetCppFunctionName(method) + "_mt";
            var returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var methodName = method.Name + "_mt_Native";
            var parameters = BuildMethodDllImportParams(method);
            parameters.Add("int numTasks");
            AppendAt(sb, 2, $"[DllImport(\"{NativeLibraryName}\", EntryPoint = \"{cppFunctionName}\", CallingConvention = CallingConvention.Cdecl)]");
            AppendAt(sb, 2, $"private static extern {returnType} {methodName}({string.Join(", ", parameters)});");
            sb.AppendLine();
        }

        private static void GenerateMethodWrapper(StringBuilder sb, IMethodSymbol method, bool useMT)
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

            if (useMT)
            {
                sb.Append($"{methodName}_mt_Native(");
                var args = BuildMethodCallArgs(method);
                args.Add("Environment.ProcessorCount");
                sb.Append(string.Join(", ", args));
            }
            else
            {
                sb.Append($"{methodName}_Native(");
                var args = BuildMethodCallArgs(method);
                sb.Append(string.Join(", ", args));
            }
            sb.AppendLine(");");
            AppendAt(sb, 3, "}");
            AppendAt(sb, 3, "finally { NativeJobScheduler.EndDirectCall(__dbgId); }");
            AppendAt(sb, 3, "}");
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }

        private static void GenerateJobDllImport(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation)
        {
            // ⚠ 边界（有意如此）：adapter getter 走 `GetNativeExportPtr`（可刷新），但内核本体
            //   `X_Execute` / `X_Execute_Batch[..]` 这些 void 入口仍是 `[DllImport]` —— 它们是 C# 9 + unsafe
            //   ⇒ `Schedule*` 路径重载后即生效；`Run()` 仍会打进旧模块（不崩，跑旧逻辑）。


            var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            var facts = JobFacts.For(jobStruct, compilation, attrSymbol);
            bool isChunk = facts.IsChunk;
            bool isParallelFor = facts.IsRange;
            bool isFor = facts.IsFor;
            bool useMT = facts.UsesIspcMT;

            if (isChunk)
            {
                // chunk 形态不需要 adapter getter：调度器按 `s_*_Chunk*FuncPtr` 的缓存指针直调。
            }
            else if (isParallelFor || isFor)
            {
                // 非 MT：批量入口只经 `s_*_BatchFuncPtr` 的函数指针直调（bool 变体由原生侧按掩码选择），
                // 因此不再发射 `[DllImport] ..._Execute_Batch[..]`——生成代码里没有调用点。
                // MT：`_mt` 变体是托管 thunk 的目标，必须保留声明。
                if (useMT)
                {
                    var batchFuncName = CppJobGenerator.GetCppJobFunctionName(jobStruct, isBatch: true);
                    var batchParams = BuildBatchJobDllImportParams(jobStruct);

                    var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
                    var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
                    var boolFields = methodSyntax == null ? new List<IFieldSymbol>()
                        : NativeTranspileValidator.GetConditionalReadOnlyFields(jobStruct, compilation.GetSemanticModel(methodSyntax.SyntaxTree))
                            .Where(field => field.Type.SpecialType == SpecialType.System_Boolean).ToList();

                    foreach (var (_, values) in BoolVariants.Enumerate(boolFields.Count))
                    {
                        string suffix = BoolVariants.Suffix(values);
                        AppendAt(sb, 2, $"[DllImport(\"{NativeLibraryName}\", EntryPoint = \"{batchFuncName}{suffix}_mt\", CallingConvention = CallingConvention.Cdecl)]");
                        AppendAt(sb, 2, $"private static extern void {jobStruct.Name}_Execute_Batch{suffix}_mt({string.Join(", ", batchParams)});");
                    }
                }
                else if (CppJobGenerator.IsForJob(jobStruct))
                {
                    // `IJobFor` 的 index 形 adapter getter
                    //（`void(void*, int)`，供 `ScheduleFor` 的单线程串行语义直调）。
                    EmitAdapterGetter(sb, BindingsNames.IndexAdapterGetter(jobStruct), CppJobGenerator.GetIndexAdapterPtrGetterName(jobStruct));
                }
            }
            else
            {
                var singleFuncName = CppJobGenerator.GetCppJobFunctionName(jobStruct);
                var singleParams = BuildJobDllImportParams(jobStruct);
                AppendAt(sb, 2, $"[DllImport(\"{NativeLibraryName}\", EntryPoint = \"{singleFuncName}\", CallingConvention = CallingConvention.Cdecl)]");
                AppendAt(sb, 2, $"public static extern void {jobStruct.Name}_Execute({string.Join(", ", singleParams)});");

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
        private static List<string> BuildMethodDllImportParams(IMethodSymbol method)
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
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(param.Type);  // 杩斿洖 "int*"
                    parameters.Add($"{cppType} {param.Name}_ptr");
                }
                else if (param.RefKind == RefKind.Ref || param.RefKind == RefKind.Out)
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

        private static List<string> BuildMethodCallArgs(IMethodSymbol method)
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
            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            if (executeMethod.Parameters.Length == 1 && executeMethod.Parameters[0].Type.SpecialType == SpecialType.System_Int32)
                parameters.Add($"int {executeMethod.Parameters[0].Name}");

            AppendFieldDllImportParams(jobStruct, parameters);
            return parameters;
        }

        private static List<string> BuildBatchJobDllImportParams(INamedTypeSymbol jobStruct)
        {
            // 批入口只收 job 结构体地址（与 native adapter 的 context 同布局）。
            return new List<string> { "IntPtr __job", "int __startIndex", "int __count" };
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
