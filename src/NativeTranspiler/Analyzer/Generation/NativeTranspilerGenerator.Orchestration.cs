using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public partial class NativeTranspilerGenerator
    {
        /// <summary>
        /// 单次生成的全部发射序列：校验 → 结构体/ISPC helper → 各 job 翻译 → CMake/bat → 自检与提交 → bindings。
        /// 阶段顺序与事务边界都在这里；Roslyn 管线见 <c>NativeTranspilerGenerator.cs</c>。
        /// </summary>
        private static void EmitAll(SourceProductionContext spc, NativeTranspilerContext ctx)
        {
            // 生成器自身异常的诊断出口：
            // 没有这层保护时，任何 NRE 只会变成 Roslyn 的
            //   `CS8785: 生成器"NativeTranspilerGenerator"未能生成源 … NullReferenceException`
            // —— 只有异常类型名、没有行号，定位只能靠二分（实测代价：一整轮）。
            // 这里捕获后上报 NT026（含异常消息 + 调用栈），并落盘一份完整 ToString()。
            try
            {
                ctx.Options.GlobalOptions.TryGetValue("build_property.EntJoyNativeCodeGenDir", out var configuredOutput);
                bool deterministicFloatingPoint = ctx.Options.GlobalOptions.TryGetValue(
                        "build_property.EntJoyDeterministicFloatingPoint", out var deterministicOption)
                    && (deterministicOption == "1"
                        || string.Equals(deterministicOption, "true", StringComparison.OrdinalIgnoreCase));
                // 阶段：0) 空集短路 → 1) 校验（收集依赖 + NativeTranspileValidator，出错即停）→ 2) 发射产物。
                if (ctx.MethodSymbols.IsEmpty && ctx.JobStructSymbols.IsEmpty)
                {
                    // 即使一个 job 都没标属性，也要跑意图检查：`strict` 策略下"整包都忘了属性"正是要抓的形态。
                    JobIntentChecker.Report(spc, ctx.Compilation, ctx.Options.GlobalOptions, ctx.JobStructSymbols);
                    if (!string.IsNullOrWhiteSpace(configuredOutput))
                        CodeGenIo.DeleteIfExists(Path.Combine(configuredOutput!, "CMakeLists.txt"));
                    return;
                }

                // NT032：把"漏写 [NativeTranspile]"从静默降级变成可判定的第三种状态（判据与策略见 JobIntentChecker）。
                JobIntentChecker.Report(spc, ctx.Compilation, ctx.Options.GlobalOptions, ctx.JobStructSymbols);

                var rootLayouts = new Dictionary<ISymbol, HashSet<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
                if (!TryCollectNativeLayouts(spc, ctx, rootLayouts))
                    return;

                if (UsesManagedAbi(ctx))
                {
                    if (!string.IsNullOrWhiteSpace(configuredOutput))
                        CodeGenIo.DeleteIfExists(Path.Combine(configuredOutput!, "CMakeLists.txt"));
                    spc.AddSource("NativeTranspiler.Bindings.g.cs", BindingsGenerator.GenerateBindingsClass(
                        Array.Empty<IMethodSymbol>(), Array.Empty<INamedTypeSymbol>(), ctx.Compilation,
                        managedMethods: ctx.MethodSymbols.OfType<IMethodSymbol>().ToArray(),
                        managedJobs: ctx.JobStructSymbols.OfType<INamedTypeSymbol>().ToArray()));
                    return;
                }

                // 阶段 1：收集依赖 + 校验。有 error 级诊断时直接返回，不产生任何产物。
                if (!TryCollectAndValidate(spc, ctx, out var methodsToGenerate, out var invalidJobs))
                    return;

                var outputDir = string.IsNullOrWhiteSpace(configuredOutput)
                    ? Path.Combine(ctx.GetProjectDirectory(), "NativeTranspiler_Generated")
                    : configuredOutput!;
                Directory.CreateDirectory(outputDir);
                // D1：录制本次写出的全部产物文件名（含"内容未变跳过写入"的）
                CodeGenIo.BeginOutputTracking();
                // 两阶段提交：本次生成的全部写入/删除只入账，校验通过后由 CommitTransaction 统一发布。
                // 中途抛异常或被取消时磁盘保持生成前的状态，不留新旧混杂的半套产物。
                CodeGenIo.BeginTransaction();

                var cppFiles = new List<string>();
                var preciseCppFiles = new HashSet<string>();
                var ispcFiles = new List<(string fileName, NativeTranspiler.IspcMathLib mathLib)>();
                var attrSymbol = ctx.Compilation.GetTypeByMetadataName($"{RuntimeApi.AttributeNamespace}.{RuntimeApi.AttributeName}Attribute");

                // 收集被标记的方法和 Job 结构体（校验失败的 job 已排除，见上）
                var validMarkedMethods = ctx.MethodSymbols.Where(m => m != null).Cast<IMethodSymbol>();
                var validJobs = ctx.JobStructSymbols.Where(j => j != null && !invalidJobs.Contains(j!)).Cast<INamedTypeSymbol>();
                if (invalidJobs.Count > 0)
                    spc.ReportDiagnostic(Diagnostic.Create(NativeTranspileValidator.PartialBindingsWarning,
                        invalidJobs.First().Locations.FirstOrDefault(), invalidJobs.Count,
                        string.Join(", ", invalidJobs.Select(j => j!.Name))));

                // 收集用户自定义结构体（用于生成 ISPC 头文件）
                var userStructs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                foreach (var root in validMarkedMethods.Cast<ISymbol>().Concat(validJobs))
                    userStructs.UnionWith(rootLayouts[root]);

                // SendEvent 元数据：Job 全名 → 事件类型全名列表
                var allJobEventTypes = new Dictionary<string, List<string>>();

                bool anyIspc = validMarkedMethods.Any(m => AttributeHelper.UsesIspc(m, attrSymbol, ctx.Compilation))
                             || validJobs.Any(j => AttributeHelper.UsesIspc(j, attrSymbol, ctx.Compilation));

                // 用户自定义结构体全部合并在一个 C++ 头 / 一个 ISPC 文件里。
                // 定义顺序由 OrderStructsForDefinition 保证：字段类型先定义（合并后没有 per-file include 兜底）。
                var orderedStructs = NativeTranspiler.OrderStructsForDefinition(userStructs);
                string componentLayouts = "";
                if (orderedStructs.Count > 0)
                {
                    var componentsBase = NativeTranspiler.GeneratedComponentsBaseName;
                    componentLayouts = NativeTranspiler.GenerateCppStructDefinitions(orderedStructs);
                    CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{componentsBase}.h"), componentLayouts);
                    if (anyIspc)
                    {
                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{componentsBase}.ispc"),
                            NativeTranspiler.GenerateIspcStructDefinitions(orderedStructs));
                    }
                    // 每 struct 一个文件的旧布局产物：按当前 struct 集合删掉，避免与合并文件并存。
                    foreach (var userStruct in orderedStructs)
                    {
                        var legacy = NativeTranspiler.GetStructHeaderFileName(userStruct);
                        CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{legacy}.h"));
                        CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{legacy}.ispc"));
                    }
                }

                if (anyIspc)
                {
                    CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, "EntJoyCommon.ispc"), IspcCommonSource.Generate());
                }

                // ISPC helper（lane 可调用）：ISPC job/方法体内调用的静态方法在 ISPC 侧
                // 没有可链接符号，必须在同一翻译单元内提供 ISPC 版本。这些文件只被调用方
                // .ispc 以 #include 引入，不加入 ispcFiles（不单独编译）。
                if (anyIspc)
                {
                    var ispcHelperSeen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
                    var ispcHelperMethods = new List<IMethodSymbol>();
                    void CollectHelpers(IEnumerable<IMethodSymbol> deps)
                    {
                        foreach (var dep in deps)
                            if (ispcHelperSeen.Add(dep)) ispcHelperMethods.Add(dep);
                    }

                    foreach (var job in validJobs)
                        if (AttributeHelper.UsesIspc(job, attrSymbol, ctx.Compilation))
                            CollectHelpers(IspcGenerator.CollectIspcHelperClosure(job, ctx.Compilation));
                    foreach (var method in validMarkedMethods)
                        if (AttributeHelper.UsesIspc(method, attrSymbol, ctx.Compilation))
                            CollectHelpers(IspcGenerator.CollectIspcHelperClosure(method, ctx.Compilation));

                    foreach (var helper in ispcHelperMethods)
                        CodeGenIo.WriteAllTextWithRetry(
                            Path.Combine(outputDir, $"{IspcGenerator.GetIspcHelperFileName(helper)}.ispc"),
                            IspcGenerator.GenerateIspcHelperSource(helper, ctx.Compilation));
                }

                // 处理静态方法：按生成名排序发射，使同一输入的产物顺序可复现
                //（HashSet 迭代顺序不保证稳定 ⇒ 否则 CMakeLists 的 ISPC 段每次都可能不同）
                EmitMethodSources(spc, ctx, outputDir, attrSymbol, cppFiles, ispcFiles, methodsToGenerate, userStructs, preciseCppFiles);

                // 处理 Job 结构：每个 job 只产出一个编译单元（实现与 adapter 同文件，批入口才能内联）。
                void EmitIspcJob(INamedTypeSymbol job, string ispcBase, string plainBase, NativeTranspiler.IspcMathLib mathLib, JobEmitResult emit)
                {
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}.h"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}.cpp"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}.abi.inl"));

                    bool useIspcMt = AttributeHelper.UsesIspcTasks(job, attrSymbol, ctx.Compilation);
                    bool mtProvidesScheduledAdapter = useIspcMt && CppJobGenerator.IsChunkScheduledJob(job);

                    if (!mtProvidesScheduledAdapter)
                    {
                        var ispcSource = IspcGenerator.GenerateIspcSource(job, ctx.Compilation, userStructs);
                        var cppWrapper = IspcGenerator.GenerateCppWrapper(job, ctx.Compilation);

                        // chunk 形态的 adapter 由 chunk wrapper 自带，不重复追加。
                        if (!CppJobGenerator.IsChunkScheduledJob(job))
                        {
                            var (adapterCode, evtTypes, adapterDiagnostics) = CppJobGenerator.GenerateJobAdapter(job, ctx.Compilation);
                            emit.Diagnostics.AddRange(adapterDiagnostics);
                            if (!AttributeHelper.UsesIspc(job, attrSymbol, ctx.Compilation))
                                cppWrapper += adapterCode;
                            if (evtTypes.Count > 0)
                                emit.EventTypes.Add(new KeyValuePair<string, List<string>>(job.ToDisplayString(), evtTypes));
                        }

                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{ispcBase}.ispc"), ispcSource);
                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{ispcBase}_wrapper.cpp"), cppWrapper);

                        emit.IspcFiles.Add(($"{ispcBase}.ispc", mathLib));
                        emit.CppFiles.Add($"{ispcBase}_wrapper.cpp");
                    }
                    else
                    {
                        CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}.ispc"));
                        CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}_wrapper.cpp"));
                    }

                    if (useIspcMt)
                    {
                        var mtIspcSource = IspcGenerator.GenerateIspcMTSource(job, ctx.Compilation, userStructs);
                        var mtCppWrapper = IspcGenerator.GenerateCppWrapperMT(job, ctx.Compilation);

                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{ispcBase}_mt.ispc"), mtIspcSource);
                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{ispcBase}_mt_wrapper.cpp"), mtCppWrapper);
                        emit.IspcFiles.Add(($"{ispcBase}_mt.ispc", mathLib));
                        emit.CppFiles.Add($"{ispcBase}_mt_wrapper.cpp");
                    }
                }

                void EmitCppJob(INamedTypeSymbol job, string plainBase, string ispcBase, JobEmitResult emit)
                {
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}.h"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}_Adapter.cpp"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}.ispc"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}_wrapper.cpp"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}_mt.ispc"));
                    CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{ispcBase}_mt_wrapper.cpp"));

                    var jobAutoSIMD = AttributeHelper.GetEffectiveAutoSimd(job, attrSymbol, ctx.Compilation);

                    using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(ctx.Compilation);
                    var impl = CppJobGenerator.GenerateJobImplementation(job, ctx.Compilation);
                    var (adapterCode, evtTypes, adapterDiagnostics) = CppJobGenerator.GenerateJobAdapter(job, ctx.Compilation);
                    emit.Diagnostics.AddRange(adapterDiagnostics);

                    var cppFile = plainBase + ".cpp";
                    CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, cppFile), impl + adapterCode);
                    var abiCode = CppJobGenerator.GenerateJobAbiInl(job);
                    if (abiCode.Length > 0)
                        CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{plainBase}.abi.inl"), abiCode);
                    else
                        CodeGenIo.DeleteIfExists(Path.Combine(outputDir, $"{plainBase}.abi.inl"));
                    emit.CppFiles.Add(cppFile);
                    if (deterministicFloatingPoint
                        || jobAutoSIMD == NativeTranspiler.AutoSIMD.Enabled || !HasFastCppMathLib(job, attrSymbol)
                        || SystemMathCall.RequiresScalar(job, ctx.Compilation))
                        emit.PreciseCppFiles.Add(cppFile);

                    // SendEvent: 收集事件类型元数据
                    if (evtTypes.Count > 0)
                        emit.EventTypes.Add(new KeyValuePair<string, List<string>>(job.ToDisplayString(), evtTypes));
                }

                // 其余校验失败但可翻译的 job 仍产出诊断用源码；含实例属性的 job 不能泄漏
                // 编译器生成的 backing field 标识符，必须从发射集中排除。
                var jobList = ctx.JobStructSymbols
                    .Where(j => j != null && SymbolHelper.FindExecuteMethod(j) != null
                        && !j.GetMembers().OfType<IPropertySymbol>().Any(p => !p.IsStatic))
                    .ToArray();
                var jobResults = new JobEmitResult[jobList.Length];
                var jobScope = CodeGenIo.CurrentScope;
                Parallel.For(0, jobList.Length, new ParallelOptions { CancellationToken = spc.CancellationToken }, i =>
                {
                    var job = jobList[i]!;
                    var emit = new JobEmitResult();
                    jobResults[i] = emit;
                    // worker 线程挂到本次生成的事务上：入账与产物登记都落到同一个 scope。
                    // ⚠ 必须恢复进入本次迭代前的值：Parallel.For 会用调用线程执行迭代，
                    //    无条件清空会把父线程的事务一并抹掉，后续自检与提交就看不见已入账内容。
                    var previousScope = CodeGenIo.CurrentScope;
                    CodeGenIo.AttachScope(jobScope);
                    try
                    {
                        var ispcBase = IspcGenerator.GetIspcBaseName(job);
                        var plainBase = CppJobGenerator.GetCppJobFunctionName(job);
                        if (AttributeHelper.UsesIspc(job, attrSymbol, ctx.Compilation))
                            EmitIspcJob(job, ispcBase, plainBase, GetMathLib(job, attrSymbol), emit);
                        else
                            EmitCppJob(job, plainBase, ispcBase, emit);
                    }
                    finally
                    {
                        CodeGenIo.AttachScope(previousScope);
                    }
                });

                // 按索引顺序合并：发射顺序与串行时逐项一致（CMake 清单与 bindings 都依赖这个顺序）
                foreach (var emit in jobResults)
                {
                    cppFiles.AddRange(emit.CppFiles);
                    ispcFiles.AddRange(emit.IspcFiles);
                    preciseCppFiles.UnionWith(emit.PreciseCppFiles);
                    foreach (var kv in emit.EventTypes) allJobEventTypes[kv.Key] = kv.Value;
                    // 发射期收集到的诊断（如 NT015 托管事件类型）在这里上报：
                    // 之前这些 Diagnostic 被构造后丢弃，chunk job 里的托管 SendEvent 只能等 C++ 编译报错。
                    foreach (var diagnostic in emit.Diagnostics) spc.ReportDiagnostic(diagnostic);
                }

                const string abiFile = "NativeTranspiledAbi.cpp";
                cppFiles.Add(abiFile);
                var bindingsCode = BindingsGenerator.GenerateBindingsClass(validMarkedMethods, validJobs, ctx.Compilation,
                    orderedStructs);
                var contract = new StringBuilder(bindingsCode).AppendLine().AppendLine(componentLayouts);
                foreach (var type in orderedStructs)
                    contract.Append(type.ContainingAssembly.Identity).Append('|').AppendLine(type.ToDisplayString());
                foreach (var entry in allJobEventTypes.OrderBy(e => e.Key, StringComparer.Ordinal))
                    contract.Append(entry.Key).Append(':').AppendLine(string.Join(",", entry.Value));
                using var sha = System.Security.Cryptography.SHA256.Create();
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(contract.ToString().Replace("\r\n", "\n")));
                string fingerprint = BitConverter.ToString(hash, 0, sizeof(ulong)).Replace("-", "");
                bindingsCode = bindingsCode.Replace(BindingsGenerator.FingerprintPlaceholder, $"0x{fingerprint}UL");
                CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, abiFile),
                    "#include <cstdint>\n#include \"NativeEcsLayouts.h\"\n"
+ "\nGENERATED_API uint32_t CALLINGCONVENTION NativeTranspiled_GetAbiVersion() { return 10u; }\n"
                    + "GENERATED_API int CALLINGCONVENTION NativeTranspiled_GetChunkContextHeaderSize() { return (int)sizeof(__EntJoyChunkContextHeader); }\n"
                    + "GENERATED_API uint64_t CALLINGCONVENTION NativeTranspiled_GetChunkContextHeaderLayoutFingerprint() { return __EntJoyChunkContextHeaderFingerprint(); }\n"
                    + "GENERATED_API uint64_t CALLINGCONVENTION NativeTranspiled_GetEcsLayout(int index) { return EntJoy::EcsLayouts::fingerprint(index); }\n"
                    + "#ifdef ENTJOY_HAS_ISPC\nGENERATED_API uint32_t CALLINGCONVENTION NativeTranspiled_HasIspc() { return 1u; }\n#endif\n"
                    + $"GENERATED_API uint64_t CALLINGCONVENTION NativeTranspiled_GetBindingsFingerprint() {{ return 0x{fingerprint}ull; }}\n");
                // run_ispc.bat 由 CMake 的 ISPC 规则取代：同一条 ispc 命令行不再生成两遍。
                CodeGenIo.DeleteIfExists(Path.Combine(outputDir, "run_ispc.bat"));

                // prebuilt-native 模式：包消费时由 props 注入（NativeDll 预编译 + 头 + tasksys 所在目录）。
                // 提升到方法作用域：CMakeLists 生成与 run_clangcl.bat 生成两处都要用。
                string? prebuiltNativeDir = null;
                if (ctx.Options.GlobalOptions.TryGetValue("build_property.EntJoyPrebuiltNativeDir", out var configuredPrebuilt) && !string.IsNullOrWhiteSpace(configuredPrebuilt))
                {
                    prebuiltNativeDir = Path.GetFullPath(configuredPrebuilt);
                }

                // 只在内容变化时写入 CMakeLists.txt，避免触发 CMake reconfigure
                EmitCmakeLists(ctx, outputDir, cppFiles, ispcFiles, preciseCppFiles, prebuiltNativeDir);
                EmitClangBuildScript(ctx, outputDir, prebuiltNativeDir);

                // D1：清理陈旧生成物（见 PruneStaleGeneratedFiles 注释）
                // "本次产物" 直接取自 CodeGenIo 录制到的写入集合 —— 不靠手写文件名推导，
                // ⚠ 位置必须在 所有 CodeGenIo 写入之后（含 run_clangcl.bat / CMakeLists.txt）。
                var trackedOutputs = CodeGenIo.EndOutputTracking();
                if (trackedOutputs != null && cppFiles.Count + ispcFiles.Count > 0)
                {
                    var expected = new HashSet<string>(trackedOutputs, StringComparer.OrdinalIgnoreCase);
                    foreach (var f in cppFiles) expected.Add(f);
                    foreach (var f in ispcFiles) expected.Add(f.fileName);
                    PruneStaleGeneratedFiles(outputDir, expected);
                }

                // 生成器版本戳（F-11）
                // 记录"这批产物是哪个内容的生成器生成的"。NativeCompileTask 用它判定
                // "生成器改了但产物没重新生成"（Roslyn 内容哈希门控会让这条静默发生），并据此报 warning。
                // ⚠ 不要把它加进 native 依赖哈希（内容含时间戳，会让每次构建都重编 CMake）。
                WriteGeneratorStamp(outputDir);

                // 阶段 3：发布产物（自检 + 两阶段提交）并发射 C# 侧生成物。
                PublishOutputs(spc, ctx, outputDir, cppFiles, ispcFiles, validMarkedMethods, validJobs,
                    allJobEventTypes, methodsToGenerate, bindingsCode);
            }
            catch (OperationCanceledException)
            {
                // 取消不是失败：丢弃事务后原样抛出，不产出半套产物。
                throw;
            }
            catch (AggregateException aex) when (aex.InnerException != null)
            {
                // 并行段抛出的异常被包成 AggregateException：报告首个内层异常，保留 NT026 的定位价值
                ReportGeneratorCrash(spc, aex.InnerException);
            }
            catch (Exception ex)
            {
                ReportGeneratorCrash(spc, ex);
            }
            finally
            {
                // 正常路径已提交 ⇒ 空操作；异常/取消路径 ⇒ 丢弃全部入账内容。
                CodeGenIo.AbortTransaction();
            }
        }

        private static bool UsesManagedAbi(NativeTranspilerContext ctx)
        {
            ctx.Options.GlobalOptions.TryGetValue("build_property.RuntimeIdentifier", out var rid);
            var platform = (ctx.Compilation.Options as CSharpCompilationOptions)?.Platform;
            return platform is Platform.X86 or Platform.Arm or Platform.AnyCpu32BitPreferred
                || rid != null && (TextScan.HasSuffix(rid, "-x86", ignoreCase: true)
                    || TextScan.HasSuffix(rid, "-arm", ignoreCase: true));
        }

        private static bool TryCollectNativeLayouts(SourceProductionContext spc, NativeTranspilerContext ctx,
            Dictionary<ISymbol, HashSet<INamedTypeSymbol>> rootLayouts)
        {
            bool valid = true;
            foreach (var root in ctx.MethodSymbols.OfType<ISymbol>().Concat(ctx.JobStructSymbols.OfType<ISymbol>()))
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var layouts = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                if (root is IMethodSymbol method)
                    CollectFromMethod(method, ctx.Compilation, layouts, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
                else
                {
                    var job = (INamedTypeSymbol)root;
                    CollectFromJobStruct(job, ctx.Compilation, layouts);
                    ReportUnsupportedLayout(job);
                }
                foreach (var type in layouts.OrderBy(type => type.ToDisplayString(), StringComparer.Ordinal))
                {
                    if (!SymbolEqualityComparer.Default.Equals(root, type))
                        ReportUnsupportedLayout(type);
                }
                rootLayouts[root] = layouts;

                void ReportUnsupportedLayout(INamedTypeSymbol type)
                {
                    if (NativeTranspiler.GetNativeLayoutLimitation(type) is not { } limitation) return;
                    spc.ReportDiagnostic(Diagnostic.Create(NativeTranspileValidator.UnsupportedNativeLayoutError,
                        root.Locations.FirstOrDefault(), root.ToDisplayString(), type.ToDisplayString(), limitation));
                    valid = false;
                }
            }
            return valid;
        }

        /// <summary>阶段 3：发布本次产物并发射 C# 侧生成物（绑定、事件类型、确定性标记）。</summary>
        private static void PublishOutputs(
            SourceProductionContext spc, NativeTranspilerContext ctx, string outputDir,
            List<string> cppFiles, List<(string fileName, NativeTranspiler.IspcMathLib mathLib)> ispcFiles,
            IEnumerable<IMethodSymbol> validMarkedMethods, IEnumerable<INamedTypeSymbol> validJobs,
            Dictionary<string, List<string>> allJobEventTypes, HashSet<IMethodSymbol> methodsToGenerate, string bindingsCode)
        {
                // 发布前自检 + 两阶段提交：任一产物缺失或为空则整体放弃，磁盘保持生成前状态。
                VerifyGeneratedOutputs(outputDir, cppFiles, ispcFiles);
                CodeGenIo.CommitTransaction();

                spc.AddSource("NativeTranspiler.Bindings.g.cs", bindingsCode);

                // 不变量自校验：生成物与"是否引用 EntJoy.ECS"必须一致（NT029 / NT030）
                // 背景：bindings 的 ECS 相关发射（using EntJoy.ECS、ChunkJobFuncDelegate、World 形参）
                // 由 job 种类条件化，使只引用 EntJoy.Collections/Jobs 的项目也能用 [NativeTranspile]。
                // 这条不变量把"解耦"从经验保证升级为生成器自校验：
                //   · 有 chunk/entity job 却没有 ECS → NT029（Error，说明 job 种类判定与类型可见性不一致）
                //   · 无 ECS 但生成物仍出现 ECS 符号 → NT030（Warning，生成器新增发射点漏了条件化；
                //     消费者此时本来也会看到 CS0234/CS0246，这条诊断负责把原因指到生成器）
                {
                    bool ecsReferenced = ctx.Compilation.GetTypeByMetadataName(Config.TypeWorld) != null;
                    bool needsEcs = validJobs.Any(CppJobGenerator.IsChunkScheduledJob);
                    if (needsEcs && !ecsReferenced)
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(
                            NativeTranspileValidator.EcsRequiredButMissingError, Location.None));
                    }
                    else if (!ecsReferenced)
                    {
                        var leaked = EcsCouplingTokens(bindingsCode);
                        if (leaked.Count > 0)
                        {
                            spc.ReportDiagnostic(Diagnostic.Create(
                                NativeTranspileValidator.GeneratedEcsCouplingWarning, Location.None,
                                string.Join(", ", leaked)));
                        }
                    }
                }

                // csproj 显式设置 EntJoyDumpBindings=<path> 时把绑定源码落盘。
                // 用途：Unity 工程无法跑 MSBuild 源生成器管线，需要离线 dump 绑定后直接编译
                // 未设置该属性时完全无副作用。
                try
                {
                    ctx.Options.GlobalOptions.TryGetValue("build_property.EntJoyDumpBindings", out var dumpPath);
                    if (!string.IsNullOrEmpty(dumpPath))
                    {
                        var dumpDir = Path.GetDirectoryName(dumpPath);
                        if (!string.IsNullOrEmpty(dumpDir)) Directory.CreateDirectory(dumpDir);
                        CodeGenIo.WriteAllTextWithRetry(dumpPath, bindingsCode);
                        Console.WriteLine($"[NativeTranspiler] Bindings dumped to {dumpPath}");
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[NativeTranspiler] Failed to dump bindings: {ex.Message}");
                }

                // SendEvent 元数据：供 BindingsGenerator 注册到 ChunkJobScheduler
                if (allJobEventTypes.Count > 0)
                {
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("using System;");
                    sb.AppendLine("using System.Collections.Generic;");
                    sb.AppendLine("namespace NativeTranspiler.Generated {");
                    AppendAt(sb, 1, "internal static class NativeEventTypes {");
                    AppendAt(sb, 2, "public static readonly Dictionary<string, Type[]> Types = new();");
                    AppendAt(sb, 2, "static NativeEventTypes() {");
                    foreach (var kv in allJobEventTypes)
                    {
                        sb.Append($"            Types[\"{kv.Key}\"] = new Type[] {{ ");
                        for (int i = 0; i < kv.Value.Count; i++)
                        {
                            if (i > 0) sb.Append(", ");
                            sb.Append($"typeof({kv.Value[i]})");
                        }
                        sb.AppendLine(" };");
                    }
                    AppendAt(sb, 2, "}");
                    AppendAt(sb, 1, "}");
                    sb.AppendLine("}");
                    spc.AddSource("NativeTranspiler.EventTypes.g.cs", sb.ToString());
                }

                // ⚠ 不得把时间戳写进生成产物：源生成器的输出是编译器输入，
                //   一旦含 DateTime.UtcNow，每次构建输入都变 ⇒ 增量构建恒定失效、
                //   可复现构建不可能成立、产物 diff 永远非空（实测 EmitSnapshot 里唯一差异就是这一行）。
                spc.AddSource("NativeTranspiler_GeneratedMarker.g.cs",
                    $"// NativeTranspiler generated marker (deterministic)\n// {validMarkedMethods.Count()} methods, {methodsToGenerate.Count - validMarkedMethods.Count()} deps, {validJobs.Count()} jobs transpiled.");
        }

        /// <summary>阶段 2a：逐个静态方法发射 cpp/ispc 源码（方法名排序，保证产物顺序可复现）。</summary>
        private static void EmitMethodSources(
            SourceProductionContext spc, NativeTranspilerContext ctx, string outputDir, INamedTypeSymbol attrSymbol,
            List<string> cppFiles, List<(string fileName, NativeTranspiler.IspcMathLib mathLib)> ispcFiles,
            IEnumerable<IMethodSymbol> methodsToGenerate, HashSet<INamedTypeSymbol> userStructs, HashSet<string> preciseCppFiles)
        {
            foreach (var method in methodsToGenerate
                .OrderBy(m => CppGenerator.GetCppFunctionName(m), StringComparer.Ordinal))
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var baseName = CppGenerator.GetCppFunctionName(method);
                var mathLib = GetMathLib(method, attrSymbol);

                if (AttributeHelper.UsesIspc(method, attrSymbol, ctx.Compilation))
                {
                    var ispcSource = IspcGenerator.GenerateIspcSource(method, ctx.Compilation, userStructs);
                    var cppWrapper = IspcGenerator.GenerateCppWrapper(method);
                    CodeGenIo.WriteAllTextWithRetry(Path.Combine(outputDir, $"{baseName}.h"),
                        CppGenerator.GenerateInlineHelperHeader(method, ctx.Compilation, userStructs));

                    string ispcSrcPath = Path.Combine(outputDir, $"{baseName}.ispc");
                    string wrapperCppPath = Path.Combine(outputDir, $"{baseName}_wrapper.cpp");

                    CodeGenIo.WriteAllTextWithRetry(ispcSrcPath, ispcSource);
                    CodeGenIo.WriteAllTextWithRetry(wrapperCppPath, cppWrapper);
                    ispcFiles.Add(($"{baseName}.ispc", mathLib));
                    cppFiles.Add($"{baseName}_wrapper.cpp");

                    if (AttributeHelper.UsesIspcTasks(method, attrSymbol, ctx.Compilation))
                    {
                        var mtIspcSource = IspcGenerator.GenerateIspcMTSource(method, ctx.Compilation, userStructs);
                        var mtCppWrapper = IspcGenerator.GenerateCppWrapperMT(method);

                        string mtIspcPath = Path.Combine(outputDir, $"{baseName}_mt.ispc");
                        string mtWrapperPath = Path.Combine(outputDir, $"{baseName}_mt_wrapper.cpp");

                        CodeGenIo.WriteAllTextWithRetry(mtIspcPath, mtIspcSource);
                        CodeGenIo.WriteAllTextWithRetry(mtWrapperPath, mtCppWrapper);
                        ispcFiles.Add(($"{baseName}_mt.ispc", mathLib));
                        cppFiles.Add($"{baseName}_mt_wrapper.cpp");
                    }
                }
                else
                {
                    var methodAutoSIMD = AttributeHelper.GetEffectiveAutoSimd(method, attrSymbol, ctx.Compilation);
                    bool fastMath = HasFastCppMathLib(method, attrSymbol);
                    using var viewPrefix = NativeArrayViewAccess.UseCollisionSafePrefix(ctx.Compilation);

                    string hPath = Path.Combine(outputDir, $"{baseName}.h");
                    string cppPath = Path.Combine(outputDir, $"{baseName}.cpp");

                    // 纯助手（非 [NativeTranspile] 入口）= 被入口/job 体调用的静态方法。
                    // 它们不需要被 C# 通过 GetExport 解析 ⇒ 不得发 dllexport（clang 对 dllexport 不内联，
                    // 实测 7 处 callq 即使在单 TU 下也保留）⇒ 改为 .h 内 static inline。
                    bool isHelper = !ctx.MethodSymbols.Contains(method)
                        && methodAutoSIMD != NativeTranspiler.AutoSIMD.Enabled
                        && !fastMath;

                    if (isHelper)
                    {
                        var inlineHeader = CppGenerator.GenerateInlineHelperHeader(
                            method, ctx.Compilation, userStructs, methodAutoSIMD);
                        CodeGenIo.WriteAllTextWithRetry(hPath, inlineHeader);
                        // 不再发独立 dllexport TU：删掉陈旧 .cpp（否则它能被旧列表里的路径编进去）
                        CodeGenIo.DeleteIfExists(cppPath);
                    }
                    else
                    {
                        CodeGenIo.WriteAllTextWithRetry(hPath, CppGenerator.GenerateHeader(method));
                        CodeGenIo.WriteAllTextWithRetry(cppPath,
                            CppGenerator.GenerateImplementation(method, ctx.Compilation, userStructs, methodAutoSIMD));
                        var cppFile = baseName + ".cpp";
                        cppFiles.Add(cppFile);
                        bool deterministicFloatingPoint = ctx.Options.GlobalOptions.TryGetValue(
                                "build_property.EntJoyDeterministicFloatingPoint", out var deterministicOption)
                            && (deterministicOption == "1"
                                || string.Equals(deterministicOption, "true", StringComparison.OrdinalIgnoreCase));
                        if (deterministicFloatingPoint
                            || methodAutoSIMD == NativeTranspiler.AutoSIMD.Enabled || !fastMath
                            || SystemMathCall.RequiresScalar(method, ctx.Compilation))
                            preciseCppFiles.Add(cppFile);
                    }
                }
            }
        }

        /// <summary>阶段 1：并行展开依赖 + 校验方法与 job。返回 false 表示有 error 级诊断，调用方终止生成。</summary>
        /// <param name="methodsToGenerate">入口方法及其传递依赖（生成顺序的输入）。</param>
        /// <param name="invalidJobs">校验失败的 job；它们仍会被绑定生成排除，只在产物里缺失。</param>
        private static bool TryCollectAndValidate(
            SourceProductionContext spc, NativeTranspilerContext ctx,
            out HashSet<IMethodSymbol> methodsToGenerateOut, out HashSet<INamedTypeSymbol> invalidJobsOut)
        {
            var methodsToGenerate = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var invalidJobs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var allErrors = new List<Diagnostic>();

            // 两个根集合并行展开：去重集合与诊断列表各自加锁，每个方法仍然只分析一次。
            var depMethodRoots = ctx.MethodSymbols.Where(m => m != null).ToArray();
            var depJobRoots = ctx.JobStructSymbols.Where(j => j != null).ToArray();
            var collectOptions = new ParallelOptions { CancellationToken = spc.CancellationToken };
            Parallel.For(0, depMethodRoots.Length + depJobRoots.Length, collectOptions, i =>
            {
                if (i < depMethodRoots.Length)
                    CollectMethodDependencies(depMethodRoots[i]!, ctx.Compilation, methodsToGenerate, allErrors);
                else
                    CollectJobExecuteDependencies(depJobRoots[i - depMethodRoots.Length]!, ctx.Compilation, methodsToGenerate, allErrors);
            });

            // 校验逐符号独立且只读：并行跑，诊断按原索引顺序拼接，报告顺序与串行时一致。
            var methodList = ctx.MethodSymbols.Where(m => m != null).ToArray();
            var methodDiags = new List<Diagnostic>[methodList.Length];
            Parallel.For(0, methodList.Length, collectOptions, i =>
            {
                // NT-05：诊断一律收（含 warning）；是否"校验失败"只看 error，见 invalidJobs 的判定。
                NativeTranspileValidator.ValidateMethod(methodList[i]!, ctx.Compilation, out var diags);
                methodDiags[i] = diags;
            });
            foreach (var diags in methodDiags) allErrors.AddRange(diags);

            invalidJobs = ValidateJobStructsAndReport(spc, ctx, allErrors, collectOptions, out int fatalErrorCount);
            methodsToGenerateOut = methodsToGenerate;
            invalidJobsOut = invalidJobs;
            return fatalErrorCount == 0;
        }

        /// <summary>校验全部 job struct 并上报诊断；返回校验失败的 job 集合。</summary>
        /// <remarks><paramref name="fatalErrorCount"/> 为排除 job 级错误后的致命错误数，&gt;0 时调用方终止生成。</remarks>
        private static HashSet<INamedTypeSymbol> ValidateJobStructsAndReport(
            SourceProductionContext spc, NativeTranspilerContext ctx, List<Diagnostic> allErrors,
            ParallelOptions prepOptions, out int fatalErrorCount)
        {
            var invalidJobs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            int jobLevelErrorCount = 0;
            // （由 EntJoy.Jobs.props 的 CompilerVisibleProperty 传到编译期）。
            var jobListForValidation = ctx.JobStructSymbols.Where(j => j != null).ToArray();
            var jobValidationDiags = new List<Diagnostic>[jobListForValidation.Length];
            Parallel.For(0, jobListForValidation.Length, prepOptions, i =>
            {
                NativeTranspileValidator.ValidateJobStruct(jobListForValidation[i]!, ctx.Compilation, out var diags);
                jobValidationDiags[i] = diags;
            });
            for (int i = 0; i < jobListForValidation.Length; i++)
            {
                // NT-05：只有 error 才把 job 排除出生成集（warning 不阻断生成）。
                var diags = jobValidationDiags[i];
                allErrors.AddRange(diags);
                int jobErrors = diags.Count(d => d.Severity == DiagnosticSeverity.Error);
                if (jobErrors > 0)
                {
                    jobLevelErrorCount += jobErrors;
                    invalidJobs.Add(jobListForValidation[i]!);
                }
            }
            // 诊断一律上报；只有 Error 才终止生成。
            // （NT028/NT032 是"事实告知"类 Warning —— 既不能憋着不报，也不能因为它们而整个项目不生成产物。）
            foreach (var diag in allErrors) spc.ReportDiagnostic(diag);
            // E-1（DX 修复）：单个 job 的校验错误不再终止整批生成。
            // 旧行为是"只要有 job 校验失败 → 整个 NativeTranspiler.Bindings.g.cs 不产出"，
            // 下游表现为几十条 CS0234「找不到 NativeTranspiler.Bindings」，把唯一有用的 NT008
            // （例如漏写 `using EntJoy.JobSystem;` 导致 job 没实现任何接口）埋在噪声里。
            // 现在：把校验失败的 job 排除出生成集，其余 job 照常产出绑定；Error 仍然让编译失败，
            // 但错误信息只剩 NT008/NT028 这一组，且不再有 CS0234 级联。
            fatalErrorCount = allErrors.Count(d => d.Severity == DiagnosticSeverity.Error) - jobLevelErrorCount;
            return invalidJobs;
        }
    }
}
