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

        private static bool HasUseISPC_MT(ISymbol symbol, INamedTypeSymbol? attrSymbol)
            => AttributeHelper.HasUseISPC_MT(symbol, attrSymbol);

        // 方法 DllImport
        private static void GenerateMethodDllImport(StringBuilder sb, IMethodSymbol method)
        {
            var cppFunctionName = CppGenerator.GetCppFunctionName(method);
            var returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var methodName = method.Name + "_Native";
            var parameters = BuildMethodDllImportParams(method);
            AppendAt(sb, 2, $"[DllImport(\"{NativeLibraryName}\", EntryPoint = \"{cppFunctionName}\", CallingConvention = CallingConvention.Cdecl)]");
            AppendAt(sb, 2, $"private static extern {returnType} {methodName}({string.Join(", ", parameters)});");
            sb.AppendLine();
        }

        // Job 委托字段
        /// <summary>
        /// 按 job 并行发射到各自缓冲，再按索引顺序拼接：输出与串行逐字节一致。
        /// job 很少时并行反而更慢（线程开销 &gt; 收益），直接串行。
        /// </summary>
        private static void AppendPerJob(StringBuilder sb, List<INamedTypeSymbol> jobs, Compilation compilation,
            System.Action<StringBuilder, INamedTypeSymbol, Compilation> emit)
        {
            if (jobs.Count == 0) return;
            if (jobs.Count < 8)
            {
                foreach (var job in jobs) emit(sb, job, compilation);
                return;
            }
            var parts = new StringBuilder[jobs.Count];
            System.Threading.Tasks.Parallel.For(0, jobs.Count, i =>
            {
                var buffer = new StringBuilder();
                emit(buffer, jobs[i], compilation);
                parts[i] = buffer;
            });
            foreach (var part in parts) sb.Append(part);
        }

        private static void GenerateStaticDelegateFields(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var attrSymbolDeleg = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            var facts = JobFacts.For(jobStruct, compilation, attrSymbolDeleg);
            bool isChunk = facts.IsChunk;
            bool isParallelFor = facts.IsRange;
            bool isFor = facts.IsFor;
            bool useMTDeleg = facts.UsesIspcMT;

            if (isChunk)
            {
                var sharedTypes = facts.SharedTypes;
                bool hasShared = facts.HasShared;
                bool isIspc = facts.IsIspc;
                // 两种 chunk 形态都要这两个指针，差别只在是否额外声明 EntityBatch。
                EmitRefreshablePtrField(sb, $"{BindingsNames.ChunkFuncPtr(jobStruct)}", CppJobGenerator.GetAdapterPtrGetterName(jobStruct));
                EmitRefreshablePtrField(sb, $"{BindingsNames.ChunkRangeFuncPtr(jobStruct)}", CppJobGenerator.GetRangeAdapterPtrGetterName(jobStruct));
                if (!CppJobGenerator.IsEntityJob(jobStruct))
                {
                    // EntityBatch 指针仅对无 shared 的 C++ job 声明（shared 时 adapter 不生成，
                    // 与初始化/调度分流一致）
                    if (!isIspc && !hasShared)
                        EmitRefreshablePtrField(sb, $"{BindingsNames.ChunkEntityBatchFuncPtr(jobStruct)}", CppJobGenerator.GetEntityBatchAdapterPtrGetterName(jobStruct));
                }
                var requiredTypes = CppJobGenerator.CollectChunkNativeArrayTypes(jobStruct, compilation);
                string requiredIds = BuildRequiredComponentTypeIdsInitializer(requiredTypes);
                AppendAt(sb, 2, $"private static readonly int[] {BindingsNames.RequiredComponentTypeIds(jobStruct)} = {requiredIds};");
                // SharedComponent 类型 ID 数组（per-chunk 值指针，blittable only）
                string sharedIds = BuildRequiredComponentTypeIdsInitializer(sharedTypes);
                AppendAt(sb, 2, $"private static readonly int[] {BindingsNames.RequiredSharedTypeIds(jobStruct)} = {sharedIds};");
            }
            else if (isParallelFor || isFor)
            {
                if (useMTDeleg)
                {
                    // MT（task 内部自己调度）保留托管 delegate：原生 Adapter 只生成非 MT 变体
                    // ⇒ 这个指针不是"从 native 取来的"，不受热重载影响。delegate 字段只有这条路径用。
                    AppendAt(sb, 2, $"private static readonly BatchJobFuncDelegate s_{jobStruct.Name}_BatchFunc;");
                    // 批表绑名在 NativeExports 里引用该指针，成员可见性需覆盖同程序集。
                    AppendAt(sb, 2, $"internal static readonly IntPtr {BindingsNames.BatchFuncPtr(jobStruct)};");
                }
                else
                {
                    // 非 MT 走原生 adapter 直调 ⇒ 只需指针（可刷新属性），不发射没人用的 delegate 字段
                    EmitRefreshablePtrField(sb, $"{BindingsNames.BatchFuncPtr(jobStruct)}", CppJobGenerator.GetAdapterPtrGetterName(jobStruct));
                }
            }
            else
            {
                // 单任务 job 走原生 adapter 直调 ⇒ 不需要托管
                // `JobFuncDelegate` 字段（顺带消掉 CS0169）。只保留指针（可按代次刷新的属性）。
                EmitRefreshablePtrField(sb, $"{BindingsNames.JobFuncPtr(jobStruct)}", CppJobGenerator.GetAdapterPtrGetterName(jobStruct));
            }
            // per-job 的 cleanup 字段不发射：统一使用框架池化上下文的 cleanup。
            sb.AppendLine();
        }

        /// <summary>
        /// 发射一个可按代次刷新的函数指针属性（不能是 `static readonly`：值指向某个具体模块的导出，
        /// 换 DLL 后必须能重取）。缓存逻辑收在 `__NativeExportSlot` 里，每个入口只占两行。
        /// </summary>
        private static void EmitRefreshablePtrField(StringBuilder sb, string fieldName, string entryPointName)
        {
            AppendAt(sb, 2, $"private static __NativeExportSlot {fieldName}_slot;");
            // internal：同程序集内的 `Run(...)` 扩展方法复用它，避免再走一次未缓存的字符串查找。
            AppendAt(sb, 2, $"internal static IntPtr {fieldName} => {fieldName}_slot.Get(\"{entryPointName}\");");
        }

        private static void GenerateStaticConstructorInitialization(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation)
        {
            string jobTypeFullName = jobStruct.ToDisplayString();
            bool isParallelFor = CppJobGenerator.IsRangeScheduledJob(jobStruct);
            bool isFor = CppJobGenerator.IsForJob(jobStruct);
            bool isChunk = CppJobGenerator.IsChunkScheduledJob(jobStruct);

            int lenBefore = sb.Length;

            var executeMethod = jobStruct.GetMembers().OfType<IMethodSymbol>().First(m => m.Name == Config.Execute);
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            bool hasMultiVersion = false;
            List<IFieldSymbol> boolFields = new List<IFieldSymbol>();

            var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            bool useMT = HasUseISPC_MT(jobStruct, attrSymbol);

            if (methodSyntax != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                var conditionalFields = NativeTranspileValidator.GetConditionalReadOnlyFields(jobStruct, semanticModel);
                boolFields = conditionalFields.Where(f => f.Type.SpecialType == SpecialType.System_Boolean).ToList();
                hasMultiVersion = boolFields.Count > 0;
            }

            if (isChunk)
            {
                // chunk 系的 `s_X_Chunk*FuncPtr` 是可刷新属性（读时按代次取导出）⇒ 本分支什么都不发。
            }
            else if (isParallelFor || isFor)
            {
                if (useMT)
                {
            // MT（task 内部自己调度）仍用托管 delegate：原生 Adapter 只生成非 MT 变体。
                string mtSuffix = "_mt";

                AppendAt(sb, 3, $"s_{jobStruct.Name}_BatchFunc = (IntPtr context, int startIndex, int count) =>");
                AppendAt(sb, 3, "{");
                AppendAt(sb, 4, $"var jobPtr = ({jobTypeFullName}*)context;");

                if (hasMultiVersion)
                {
                    // 生成所有 2^n 个 bool 组合的 if-else 链，与 C++ 端命名一致。
                    int totalVariants = 1 << boolFields.Count;

                    foreach (var (mask, values) in BoolVariants.Enumerate(boolFields.Count))
                    {

                        string suffix = BoolVariants.Suffix(values);

                        bool isLast = (mask == totalVariants - 1);
                        if (mask == 0)
                        {
                            string condition = string.Join(" && ", boolFields.Select((f, i) => values[i] ? $"jobPtr->{f.Name}" : $"!jobPtr->{f.Name}"));
                            AppendAt(sb, 4, $"if ({condition})");
                        }
                        else if (!isLast)
                        {
                            string condition = string.Join(" && ", boolFields.Select((f, i) => values[i] ? $"jobPtr->{f.Name}" : $"!jobPtr->{f.Name}"));
                            AppendAt(sb, 4, $"else if ({condition})");
                        }
                        else
                        {
                            AppendAt(sb, 4, "else");
                        }

                        AppendAt(sb, 5, $"{jobStruct.Name}_Execute_Batch{suffix}{mtSuffix}(context, startIndex, count);");
                    }
                }
                else
                {
                    AppendAt(sb, 4, $"{jobStruct.Name}_Execute_Batch{mtSuffix}(context, startIndex, count);");
                }
                AppendAt(sb, 3, "};");
                AppendAt(sb, 3, $"{BindingsNames.BatchFuncPtr(jobStruct)} = Marshal.GetFunctionPointerForDelegate(s_{jobStruct.Name}_BatchFunc);");
                }
                // 非 MT：`s_X_BatchFuncPtr` 是可刷新属性，指针按代次从原生 getter
                // `X_Execute_Adapter` 取 ⇒ 这里什么都不发。
            }
            // chunk 系与单任务 IJob 同理：它们的 `s_X_*FuncPtr` 也是可刷新属性 ⇒ 本函数
            // 对这两种形态不发射任何东西（指针在首次读取时取，取的是"当前句柄"的导出）。
            //
            // per-job 的 cleanup lambda + `Marshal.GetFunctionPointerForDelegate` 也不发射：
            // 使用框架共享的池化上下文 cleanup（见 Schedule 发射点）。
            if (sb.Length != lenBefore) sb.AppendLine();   // 只在真发射了内容时留空行（别攒出连续空行）
        }
    }
}
