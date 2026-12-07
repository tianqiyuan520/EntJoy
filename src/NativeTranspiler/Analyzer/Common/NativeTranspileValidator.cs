using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using EntJoy.Analyzer;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public static class NativeTranspileValidator
    {
        public static readonly DiagnosticDescriptor InvalidReturnTypeError = new("NT001", "Invalid return type", "[NativeTranspile] method '{0}' return type '{1}' must be unmanaged or void", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidParameterTypeError = new("NT002", "Invalid parameter type", "[NativeTranspile] method '{0}' parameter '{1}' type '{2}' must be unmanaged", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidLocalVariableTypeError = new("NT003", "Invalid local variable type", "[NativeTranspile] method '{0}' local variable '{1}' type '{2}' must be unmanaged. 局部数组（含定长数组）与托管类型不支持：把临时缓冲改成 job 字段传入（NativeArray/UnsafeList），或放进 job 结构体字段后在体内取本地别名。", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor DisallowedMethodCallError = new("NT004", "Disallowed method call", "[NativeTranspile] method '{0}' cannot call '{1}' because its signature contains non‑unmanaged types or it is not a static method in the same assembly", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedObjectCreationError = new("NT005", "Managed object creation", "[NativeTranspile] method '{0}' cannot create managed object of type '{1}'", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ReferenceTypeUsageError = new("NT006", "Reference type usage", "[NativeTranspile] method '{0}' uses reference type '{1}' which is not allowed. 引用类型静态字段（如 `static readonly int[]`）、`switch` 表达式、字符串、委托都无法转译：把常量表改成 job 的 NativeArray 字段由宿主传入，`switch` 表达式改成 if/else 或静态查表。", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobTypeError = new("NT007", "Invalid Job type", "[NativeTranspile] can only be applied to structs. '{0}' is not a struct.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MissingJobInterfaceError = new("NT008", "Missing Job interface", "[NativeTranspile] struct '{0}' must implement IJob, IJobParallelFor, IJobParallelForBatch, IJobFor, IJobChunk, or IJobEntity.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobFieldError = new("NT009", "Invalid Job field", "[NativeTranspile] struct '{0}' field '{1}' type '{2}' must be unmanaged.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MissingExecuteMethodError = new("NT010", "Missing Execute method", "[NativeTranspile] struct '{0}' must contain an Execute method.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor AmbiguousExecuteError = new("NT039", "Ambiguous Execute overload", "[NativeTranspile] struct '{0}' has multiple Execute overloads with component parameters; keep one component Execute signature or implement an explicit Execute contract.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InstancePropertyNotSupportedError = new("NT040", "Job instance properties are not supported", "[NativeTranspile] struct '{0}' declares instance property '{1}'; use a field so the value has an explicit native layout.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ExpressionBodiedJobError = new("NT034", "Execute requires a block body",
            "[NativeTranspile] struct '{0}' uses an expression-bodied Execute. Use a block body for native job translation.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor RelationshipWriteError = new("NT036", "Relationship columns are read-only",
            "[NativeTranspile] '{0}' cannot request writable access to relationship '{1}'. Use in/value parameters or GetComponentReadOnlyDataNativeArray/GetComponentReadOnlyDataSpan; submit changes through ECB.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor DisallowedChunkDataAccessError = new("NT012", "Disallowed chunk data access", "[NativeTranspile] IJobChunk method '{0}' cannot call '{1}'. Use ArchetypeChunk.GetComponentDataNativeArray<T>() for native chunk data access.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobEntityError = new("NT013", "Invalid IJobEntity", "[NativeTranspile] IJobEntity struct '{0}' requires C++/ISPC and unmanaged ref/in components, by-value relationships, or Entity parameters.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedSharedComponentError = new("NT014", "Managed shared component access", "[NativeTranspile] GetSharedComponent<{0}>() cannot access managed shared component type. Only blittable shared components can be accessed in [NativeTranspile] jobs. Use C# main thread or job struct field capture instead.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedEventTypeError = new("NT015", "Managed event type", "[NativeTranspile] SendEvent<{0}>(): event type must be unmanaged (blittable). Managed types are not supported in native jobs. Use a blittable signal struct instead.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeLayoutError = new("NT016", "Unsupported native layout",
            "[NativeTranspile] '{0}' cannot be translated: type '{1}' uses {2}, which the native backend does not support.",
            "NativeTranspiler", DiagnosticSeverity.Error, true, customTags: WellKnownDiagnosticTags.NotConfigurable);
        public static readonly DiagnosticDescriptor MultiRelationAccessError = new("NT017", "Multi-relation access in native job", "[NativeTranspile] '{0}' cannot access [RelationshipComponent(Multiple = true)] relation type '{1}'. Multi-relation data is stored in managed lists on the main thread and is not readable from native jobs. Use main-thread APIs, an owned target copy, or a fixed-capacity relationship column.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor AutoSimdRequiresCppBackendError = new("NT019", "AutoSIMD requires Cpp backend", "[NativeTranspile] struct '{0}' sets AutoSIMD = Enabled together with Target = Ispc; the ISPC backend never reads AutoSIMD (it vectorizes via foreach/gang), so the flag is silently dropped. Drop AutoSIMD, or switch Target to Cpp.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MathPrecisionRequiresCppBackendError = new("NT020", "MathPrecision requires Cpp backend", "[NativeTranspile] struct '{0}' sets MathPrecision for the ISPC backend. Use MathLib to select ISPC math kernels", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>
        /// 生成器不变量：编译中出现了 chunk/entity（ECS）job，却检测不到 EntJoy.ECS 引用。
        /// 正常不可能发生（IJobChunk/IJobEntity 的类型定义在 EntJoy.ECS 内）；一旦出现即说明
        /// job 种类判定与类型可见性不一致，必须修生成器而不是让用户看 CS0234。
        /// </summary>
        public static readonly DiagnosticDescriptor EcsRequiredButMissingError = new("NT029", "ECS required but not referenced", "[NativeTranspile] this compilation contains IJobChunk/IJobEntity jobs, which require a reference to EntJoy.ECS, but EntJoy.ECS was not found. The generator's job-kind detection disagrees with type visibility.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>
        /// 生成器不变量："Jobs-only 解耦"的自校验。编译未引用 EntJoy.ECS，但生成的 bindings
        /// 仍出现 ECS 符号 ⇒ 某个 ECS 相关发射点漏了条件化（新增代码路径的常见回归）。
        /// 消费者此时本来也会撞上 CS0234/CS0246，本诊断把原因直接指向生成器。
        /// 若这些名字是用户自己的类型，可改名或忽略（词边界匹配，MyWorldJob 之类不会误报）。
        /// </summary>
        public static readonly DiagnosticDescriptor GeneratedEcsCouplingWarning = new("NT030", "Generated bindings couple to EntJoy.ECS", "NativeTranspiler generated bindings reference ECS symbols ({0}) while this compilation does not reference EntJoy.ECS. Either a generator emission point lost its conditional guard, or your own types use these names.", "NativeTranspiler", DiagnosticSeverity.Warning, true);
        public static readonly DiagnosticDescriptor CppMathLibRequiresCppBackendError = new("NT021", "CppMathLib requires Cpp backend", "[NativeTranspile] struct '{0}' sets CppMathLib = fast but Target is not Cpp; that flag only controls the /fp:fast compilation unit split for C++ jobs.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UseIspcMtRequiresIspcBackendError = new("NT022", "UseISPC_MT requires Ispc backend", "[NativeTranspile] struct '{0}' sets UseISPC_MT but Target is not Ispc; the multi-task ISPC variant is only generated for the ISPC backend.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor IspcMtEntityUnsupportedError = new("NT037", "IJobEntity does not support UseISPC_MT", "[NativeTranspile] struct '{0}' is an IJobEntity with UseISPC_MT: the multi-task ISPC variant is not generated for entity jobs, so the job registers symbols that never exist and fails at load time. Drop UseISPC_MT, or convert the job to IJobChunk.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        /// <summary>chunk 级作业已弃用 UseISPC_MT。</summary>
        public static readonly DiagnosticDescriptor IspcMtChunkUnsupportedError = new("NT038", "IJobChunk does not support UseISPC_MT", "[NativeTranspile] struct '{0}' is an IJobChunk with UseISPC_MT, which is deprecated: chunk-level parallelism already comes from the scheduler across chunks, and a single chunk (16 KiB, hundreds of entities) is far below a sensible ISPC task grain — nesting a second thread pool inside each chunk both risks deadlock and measured 70-80x slower. Drop UseISPC_MT; for more parallelism use ScheduleWithWorkerCapAndRangeSize and let the scheduler split ranges.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// 由 EntJoy.Jobs.props 的 CompilerVisibleProperty 传入）。原来只是 warning ⇒ 用户照样能开一个
        /// 实测慢 ~10% 的模式，且"没有 SIMD 收益"这件事只以警告出现、容易被忽略。</summary>

        /// <summary>B3：body 命中"不可向量化"判据 ⇒ 整段退回 per-lane 标量循环（产物正确但完全没有
        /// SIMD）。原先这条退化是静默的 ⇒ 现在报 error，让"以为开了向量化、实际跑标量"在构建期暴露。
        /// 判据与发射侧共用同一份实现（SimdVectorizability.HasNonVectorizableCall）。</summary>
        public static readonly DiagnosticDescriptor AutoSimdFallsBackToPerLaneError = new("NT031", "AutoSIMD falls back to per-lane scalar", "[NativeTranspile] struct '{0}' sets AutoSIMD = {1}, but its body contains a construct the vectorizer cannot handle ({2}) ⇒ the whole body falls back to a **per-lane scalar loop** (no SIMD at all). Remove the construct, or set AutoSIMD = Disabled to state that scalar is intended.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>F-5：IJobParallelForBatch 目前只有 Cpp 后端 + 标量代码生成路径（ISPC/AutoSIMD 未实现）。</summary>
        public static readonly DiagnosticDescriptor ParallelForBatchRequiresCppBackendError = new("NT025", "IJobParallelForBatch requires the Cpp backend without AutoSIMD", "[NativeTranspile] struct '{0}' implements IJobParallelForBatch, which is only implemented for Target = Cpp with AutoSIMD = Disabled (the ISPC/AutoSIMD paths only know the per-index Execute(int) shape). Drop Target = Ispc / AutoSIMD, or use IJobParallelFor instead.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>
        /// E-1：部分生成告知。某个 job 校验失败（如 NT008）时，生成器不再中止整批产物，
        /// 而是把该 job 排除后继续为其余 job 产出 Bindings.g.cs；本 Warning 说明"哪些 job 没有产物"。
        /// 目的：把"缺绑定"这件事明确说出来。
        /// </summary>
        public static readonly DiagnosticDescriptor PartialBindingsWarning = new("NT028", "Bindings generated without some jobs", "{0} 个 [NativeTranspile] job 未通过校验、已从本批绑定生成中排除：{1}。其余 job 的绑定照常产出；上述 job 不会生成 Schedule 绑定（调用点会报 CS0103，而不是整包 CS0234）。", "NativeTranspiler", DiagnosticSeverity.Warning, true);

        /// <summary>
        /// 定位只能靠二分（实测代价：一整轮）。本诊断给出异常消息 + 调用栈前 6 帧，
        /// 完整 ToString() 落盘到 <c>%TEMP%/entjoy-native-transpiler-crash.txt</c>。
        /// </summary>
        public static readonly DiagnosticDescriptor GeneratorCrashError = new("NT026", "NativeTranspiler generator crashed", "[NativeTranspile] 生成器抛出 {0}: {1}｜调用栈（前 6 帧；完整版见 %TEMP%/entjoy-native-transpiler-crash.txt）：{2}", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>
        /// 原生 job 不支持 `ref` 局部（`ref T x = ref expr;`）。
        /// 而在可空注解上下文（`Nullable=enable`）下更会因类型解析返回 null 而打崩生成器。
        /// 正确写法：指针局部 `T* p = &amp;arr[i];`。
        /// </summary>
        public static readonly DiagnosticDescriptor RefLocalNotSupportedError = new("NT027", "ref local element type cannot be resolved", "[NativeTranspile] 方法 '{0}' 的 `ref` 局部（`ref T x = ref …`）**元素类型无法解析**：无法生成 `T& x = …`。请显式写出元素类型（避免 `ref var`），或改用指针局部 `T* p = &arr[i];`。", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>NT032：托管 job 清点 —— 列出实现了 job 接口但没有 `[NativeTranspile]` 的 struct。
        /// 默认关闭（`EntJoyJobIntent` = off）；`warn` 只在混合项目报一条，`strict` 一律报并升级为 error。</summary>
        public static readonly DiagnosticDescriptor ManagedJobsInventory = new("NT032", "Managed jobs inventory",
            "本编译单元有 {0} 个 job 实现接口但没有 [NativeTranspile]（= 托管内核）：{1}；另有 {2} 个原生 job。" +
            "若有本意原生却漏写属性的，补上属性 —— 漏写会静默走托管内核（语义正确，性能量级不同）。" +
            "用 <EntJoyJobIntent>（off 默认 | warn | strict）控制本诊断，当前 {3}。",
            "NativeTranspiler", DiagnosticSeverity.Warning, true);

        /// <summary>
        /// 解析局部声明的类型（修复）：优先类型语法节点的语义类型；为 null 时回退到声明符号的类型
        /// —— `ref T x = ref expr;` 在 `Nullable=enable` 下 `GetTypeInfo(Type).Type` 返回 null，
        /// </summary>
        private static ITypeSymbol? ResolveLocalType(SemanticModel model, LocalDeclarationStatementSyntax localDecl)
        {
            var t = model.GetTypeInfo(localDecl.Declaration.Type).Type;
            if (t != null) return t;
            foreach (var v in localDecl.Declaration.Variables)
                if (model.GetDeclaredSymbol(v) is ILocalSymbol ls) return ls.Type;
            return null;
        }

        /// <summary>是否为 `ref` 局部（初始化器是 `ref expr`）。</summary>
        private static bool IsRefLocal(LocalDeclarationStatementSyntax localDecl)
        {
            foreach (var v in localDecl.Declaration.Variables)
                if (v.Initializer?.Value is RefExpressionSyntax) return true;
            return false;
        }

        public static readonly DiagnosticDescriptor IspcSyntaxNotSupportedError = new("NT035", "Unsupported ISPC syntax",
            "[NativeTranspile] ISPC method '{0}' does not support {1}.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        // 白名单见 NativeApiSurface。

        public static bool ValidateMethod(IMethodSymbol method, Compilation compilation, out List<Diagnostic> diagnostics)
        {
            diagnostics = new List<Diagnostic>();

            var attrSym = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            if (attrSym != null)
            {
                // GPU/CUDA 后端已拆分至 feature/gpu-offload 分支，此处仅校验 Cpp/Ispc。
            }

            if (!IsUnmanagedTypeOrVoid(method.ReturnType))
                diagnostics.Add(Diagnostic.Create(InvalidReturnTypeError, method.Locations.FirstOrDefault(), method.Name, method.ReturnType.ToDisplayString()));

            foreach (var p in method.Parameters)
                if (!IsUnmanagedType(p.Type))
                    diagnostics.Add(Diagnostic.Create(InvalidParameterTypeError, p.Locations.FirstOrDefault(), method.Name, p.Name, p.Type.ToDisplayString()));

            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            SyntaxNode? body = (SyntaxNode?)methodSyntax?.Body ?? methodSyntax?.ExpressionBody?.Expression;
            if (body == null || methodSyntax == null)
                return diagnostics.Count == 0;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case LocalDeclarationStatementSyntax localDecl:
                        if (IsRefLocal(localDecl) && AttributeHelper.GetBackendTarget(method, attrSym) == NativeTranspiler.BackendTarget.Ispc)
                        {
                            diagnostics.Add(Diagnostic.Create(IspcSyntaxNotSupportedError, localDecl.GetLocation(), method.Name, "ref locals; use a pointer local"));
                            break;
                        }
                        if (IsRefLocal(localDecl) && ResolveLocalType(semanticModel, localDecl) == null)
                        {
                            diagnostics.Add(Diagnostic.Create(RefLocalNotSupportedError, localDecl.GetLocation(), method.Name));
                            break;
                        }
                        var localType = ResolveLocalType(semanticModel, localDecl);
                        if (localType != null && !IsUnmanagedType(localType))
                            foreach (var v in localDecl.Declaration.Variables)
                                diagnostics.Add(Diagnostic.Create(InvalidLocalVariableTypeError, v.GetLocation(), method.Name, v.Identifier.Text, localType.ToDisplayString()));
                        break;

                    case InvocationExpressionSyntax invocation:
                        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                        if (symbolInfo.Symbol is IMethodSymbol calledMethod)
                        {
                            var disallowed = GetDisallowedCall(calledMethod, invocation, semanticModel);
                            if (disallowed != null)
                                diagnostics.Add(Diagnostic.Create(DisallowedMethodCallError, invocation.GetLocation(), method.Name, disallowed));
                        }
                        break;

                    case ObjectCreationExpressionSyntax objCreation:
                        // GetTypeInfo(objCreation) 优先：VS/MSBuild 的 Roslyn 对嵌套类型
                        // （如 NativeEventJobTest.DeathSignal）+ object-initializer 的 .Type
                        // 解析会返回 null，导致漏检 managed 类型；对整个表达式取类型两种引擎都可靠。
                        var createdType = semanticModel.GetTypeInfo(objCreation).Type
                                       ?? semanticModel.GetTypeInfo(objCreation.Type).Type;
                        if (createdType != null && !IsUnmanagedType(createdType))
                            diagnostics.Add(Diagnostic.Create(ManagedObjectCreationError, objCreation.GetLocation(), method.Name, createdType.ToDisplayString()));
                        break;

                    case IdentifierNameSyntax identifier:
                        var typeInfo = semanticModel.GetTypeInfo(identifier);
                        var idSymbolInfo = semanticModel.GetSymbolInfo(identifier);
                        if (idSymbolInfo.Symbol is ITypeSymbol || idSymbolInfo.Symbol is IMethodSymbol)
                            break;
                        if (typeInfo.Type != null && typeInfo.Type.IsReferenceType && typeInfo.Type.SpecialType != SpecialType.System_String)
                        {
                            // SendEvent 链中的任何标识符都特放（World.DefaultWorld.SendEvent 等）
                            if (IsInSendEventChain(identifier))
                                break;
                            diagnostics.Add(Diagnostic.Create(ReferenceTypeUsageError, identifier.GetLocation(), method.Name, typeInfo.Type.ToDisplayString()));
                        }
                        break;
                }
            }

            // NT-05：只有 error 才算校验失败。NT028/NT032（事实告知类 warning）不得把 job 判成
            // "无效" —— 文档 末尾承诺「warning 不阻断生成」，而调用方（NativeTranspilerGenerator）
            // 用返回值决定是否把 job 摘出 validJobs，返回 true 却被摘掉会直接吞掉 Schedule 绑定（CS0103 + NT028）。
            return !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        }

        public static bool ValidateJobStruct(INamedTypeSymbol structSymbol, Compilation compilation, out List<Diagnostic> diagnostics)
        {
            diagnostics = new List<Diagnostic>();

            if (!structSymbol.IsValueType)
                diagnostics.Add(Diagnostic.Create(InvalidJobTypeError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));

            bool isChunkJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk));
            bool isEntityJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity));
            bool isBatchJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch));
            bool implementsJob = structSymbol.AllInterfaces.Any(i =>
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJob) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelFor) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity));
            if (!implementsJob)
                diagnostics.Add(Diagnostic.Create(MissingJobInterfaceError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));

            foreach (var property in structSymbol.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic))
                diagnostics.Add(Diagnostic.Create(InstancePropertyNotSupportedError,
                    property.Locations.FirstOrDefault(), structSymbol.Name, property.Name));

            foreach (var field in structSymbol.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && f.CanBeReferencedByName && !f.IsImplicitlyDeclared))
            {
                if (!IsUnmanagedType(field.Type))
                    diagnostics.Add(Diagnostic.Create(InvalidJobFieldError, field.Locations.FirstOrDefault(), structSymbol.Name, field.Name, field.Type.ToDisplayString()));
            }

            var executeSelection = ExecuteMethodSelector.Select(structSymbol, Config.Execute);
            var executeMethod = executeSelection.Method;
            if (executeMethod == null)
            {
                diagnostics.Add(Diagnostic.Create(MissingExecuteMethodError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                return diagnostics.Count == 0;
            }
            if (executeSelection.Ambiguous)
            {
                diagnostics.Add(Diagnostic.Create(AmbiguousExecuteError, executeMethod.Locations.FirstOrDefault(), structSymbol.Name));
            }

            var executeSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (executeSyntax?.ExpressionBody != null)
            {
                diagnostics.Add(Diagnostic.Create(ExpressionBodiedJobError, executeSyntax.ExpressionBody.GetLocation(), structSymbol.Name));
                return false;
            }

            if (isEntityJob)
            {
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                var target = AttributeHelper.GetBackendTarget(structSymbol, attrSymbol);
                if ((target != NativeTranspiler.BackendTarget.Cpp && target != NativeTranspiler.BackendTarget.Ispc) ||
                    executeMethod.Parameters.Length == 0 ||
                    executeMethod.Parameters.Any(p => IsInvalidEntityParam(p)))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidJobEntityError, executeMethod.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // 托管列表模式多值关系（[RelationshipComponent(Multiple = true)] 无 MaxTargets）不占 chunk 列 → IJobEntity 无法读取；
                // 定长多槽列模式（[RelationshipComponent(MaxTargets=N)]）占列，Job 可读，不拦截。
                foreach (var p in executeMethod.Parameters)
                {
                    if (IsManagedMultiRelationType(p.Type, compilation))
                        diagnostics.Add(Diagnostic.Create(MultiRelationAccessError, p.Locations.FirstOrDefault(), executeMethod.Name, p.Type.ToDisplayString()));
                    else if (IsRelationComponentType(p.Type) && (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out))
                        diagnostics.Add(Diagnostic.Create(RelationshipWriteError, p.Locations.FirstOrDefault(), executeMethod.Name, p.Type.ToDisplayString()));
                }
                // IJobEntity 的 ISPC 路径按 chunk 级调度只发一次实体循环，没有多任务变体：
                // 组合 UseISPC_MT 会绑定到不存在的导出，等到加载期才报符号缺失，这里提前拒掉。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(IspcMtEntityUnsupportedError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
            }
            else
            {
                // 属性组合校验（C2）
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                var target = AttributeHelper.GetBackendTarget(structSymbol, attrSymbol);
                var autoSimd = AttributeHelper.GetAutoSIMD(structSymbol, attrSymbol);

                // AutoSIMD.Enabled 是 Cpp 后端专有：ISPC 路径用 foreach/gang 自带向量化，
                // 该标志在 ISPC 下无任何读取点（静默丢弃）。
                if (autoSimd == NativeTranspiler.AutoSIMD.Enabled && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(AutoSimdRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                if (target == NativeTranspiler.BackendTarget.Ispc
                    && AttributeHelper.GetExplicitMathPrecision(structSymbol, attrSymbol).HasValue)
                {
                    diagnostics.Add(Diagnostic.Create(MathPrecisionRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // CppMathLib.fast 只对 Cpp 后端生效（控制 /fp:fast 单元分组）。
                if (AttributeHelper.HasFastCppMathLib(structSymbol, attrSymbol)
                    && target != NativeTranspiler.BackendTarget.Cpp)
                {
                    diagnostics.Add(Diagnostic.Create(CppMathLibRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // UseISPC_MT 只对 ISPC 后端生效。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && target != NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(UseIspcMtRequiresIspcBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // chunk 级并行度由调度器提供；chunk 内再开 ISPC 任务只会与外层线程池嵌套。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && isChunkJob && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(IspcMtChunkUnsupportedError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // F-5：IJobParallelForBatch 的代码生成只有 Cpp 标量一条路径。
                if (isBatchJob && (target != NativeTranspiler.BackendTarget.Cpp || autoSimd != NativeTranspiler.AutoSIMD.Disabled))
                {
                    diagnostics.Add(Diagnostic.Create(ParallelForBatchRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
            }

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

                foreach (var node in methodSyntax.Body.DescendantNodes())
                {
                    switch (node)
                    {
                        case LocalDeclarationStatementSyntax localDecl:
                            if (IsRefLocal(localDecl) && AttributeHelper.GetBackendTarget(structSymbol,
                                compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute")) == NativeTranspiler.BackendTarget.Ispc)
                            {
                                diagnostics.Add(Diagnostic.Create(IspcSyntaxNotSupportedError, localDecl.GetLocation(), executeMethod.Name, "ref locals; use a pointer local"));
                                break;
                            }
                            if (IsRefLocal(localDecl) && ResolveLocalType(semanticModel, localDecl) == null)
                            {
                                diagnostics.Add(Diagnostic.Create(RefLocalNotSupportedError, localDecl.GetLocation(), executeMethod.Name));
                                break;
                            }
                            var localType = ResolveLocalType(semanticModel, localDecl);
                            if (localType != null && !IsUnmanagedType(localType) && !(isChunkJob && IsAllowedChunkSpanLocal(localDecl, semanticModel)))
                                foreach (var v in localDecl.Declaration.Variables)
                                    diagnostics.Add(Diagnostic.Create(InvalidLocalVariableTypeError, v.GetLocation(), executeMethod.Name, v.Identifier.Text, localType.ToDisplayString()));
                            break;

                        case InvocationExpressionSyntax invocation:
                            var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                            if (symbolInfo.Symbol is IMethodSymbol calledMethod)
                            {
                                if (isChunkJob && IsDisallowedChunkDataAccess(calledMethod))
                                    diagnostics.Add(Diagnostic.Create(DisallowedChunkDataAccessError, invocation.GetLocation(), executeMethod.Name, calledMethod.ToDisplayString()));
                                else if (isChunkJob && calledMethod.Name == Config.GetSharedComponent && calledMethod.TypeArguments.Length == 1)
                                {
                                    // Managed shared component 在 NativeTranspile job 中不允许访问（validator 编译期拦截）
                                    var sharedType = calledMethod.TypeArguments[0];
                                    bool isManagedShared = sharedType.IsReferenceType || (sharedType.TypeKind == TypeKind.Struct && !IsUnmanagedType(sharedType));
                                    if (isManagedShared)
                                        diagnostics.Add(Diagnostic.Create(ManagedSharedComponentError, invocation.GetLocation(), sharedType.ToDisplayString()));
                                }
                                else if (isChunkJob && calledMethod.IsGenericMethod && calledMethod.TypeArguments.Length == 1 &&
                                         (Config.IsChunkArrayAccess(calledMethod.Name) || calledMethod.Name == Config.GetComponentDataPtr) &&
                                         IsManagedMultiRelationType(calledMethod.TypeArguments[0], compilation))
                                {
                                    // 托管列表模式多值关系不占 chunk 列 → IJobChunk 无法按列读取；定长多槽列模式可读，不拦截
                                    diagnostics.Add(Diagnostic.Create(MultiRelationAccessError, invocation.GetLocation(), executeMethod.Name, calledMethod.TypeArguments[0].ToDisplayString()));
                                }
                                else if (isChunkJob && calledMethod.ContainingType?.ToDisplayString() == Config.TypeArchetypeChunk
                                    && Config.IsChunkArrayAccess(calledMethod.Name) && calledMethod.TypeArguments.Length == 1
                                    && IsRelationComponentType(calledMethod.TypeArguments[0]) && !Config.IsReadOnlyChunkArrayAccess(calledMethod.Name))
                                    diagnostics.Add(Diagnostic.Create(RelationshipWriteError, invocation.GetLocation(), executeMethod.Name, calledMethod.TypeArguments[0].ToDisplayString()));
                                else if (GetDisallowedCall(calledMethod, invocation, semanticModel, isChunkJob) is string disallowed)
                                    diagnostics.Add(Diagnostic.Create(DisallowedMethodCallError, invocation.GetLocation(), executeMethod.Name, disallowed));
                            }
                            break;

                        case ObjectCreationExpressionSyntax objCreation:
                            // GetTypeInfo(objCreation) 优先（同 ValidateMethod 的注释）
                            var createdType = semanticModel.GetTypeInfo(objCreation).Type
                                           ?? semanticModel.GetTypeInfo(objCreation.Type).Type;
                            if (createdType != null && !IsUnmanagedType(createdType))
                                diagnostics.Add(Diagnostic.Create(ManagedObjectCreationError, objCreation.GetLocation(), executeMethod.Name, createdType.ToDisplayString()));
                            break;

                        case IdentifierNameSyntax identifier:
                            var typeInfo = semanticModel.GetTypeInfo(identifier);
                            var idSymbolInfo = semanticModel.GetSymbolInfo(identifier);
                            if (idSymbolInfo.Symbol is ITypeSymbol || idSymbolInfo.Symbol is IMethodSymbol)
                                break;
                            if (typeInfo.Type != null && typeInfo.Type.IsReferenceType && typeInfo.Type.SpecialType != SpecialType.System_String)
                            {
                                if (IsInSendEventChain(identifier))
                                    break;
                                diagnostics.Add(Diagnostic.Create(ReferenceTypeUsageError, identifier.GetLocation(), executeMethod.Name, typeInfo.Type.ToDisplayString()));
                            }
                            break;
                    }
                }
            }

            if (methodSyntax?.Body != null && isEntityJob)
            {
                var attribute = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                if (AttributeHelper.GetBackendTarget(structSymbol, attribute) == NativeTranspiler.BackendTarget.Cpp
                    && AttributeHelper.GetAutoSIMD(structSymbol, attribute) == NativeTranspiler.AutoSIMD.Enabled)
                    diagnostics.Add(Diagnostic.Create(AutoSimdFallsBackToPerLaneError,
                        executeMethod.Locations.FirstOrDefault() ?? structSymbol.Locations.FirstOrDefault(),
                        structSymbol.Name, NativeTranspiler.AutoSIMD.Enabled,
                        "IJobEntity AutoSIMD.Enabled emits a scalar entity body; use Disabled"));
            }

            // B3（①）：AutoSIMD 开着、但 body 命中发射侧"不可向量化"判据 ⇒ 整个 body 退回 per-lane
            // 标量循环（产物正确但一点 SIMD 都没有）。原先这条退化是静默的，用户以为开了向量化。
            // 判据与发射侧共用同一份实现（SimdVectorizability），避免"两个真相"。
            if (methodSyntax?.Body != null && !isEntityJob)
            {
                var attrSymSimd = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                var autoSimdBody = AttributeHelper.GetAutoSIMD(structSymbol, attrSymSimd);
                var targetBody = AttributeHelper.GetBackendTarget(structSymbol, attrSymSimd);
                if (autoSimdBody != NativeTranspiler.AutoSIMD.Disabled
                    && targetBody == NativeTranspiler.BackendTarget.Cpp)
                {
                    try
                    {
                        var semanticModelSimd = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                        var varAnalyzer = new SimdVariableAnalyzer(
                            semanticModelSimd, structSymbol, executeMethod.Parameters.FirstOrDefault()?.Name ?? "index");
                        varAnalyzer.Analyze(methodSyntax);
                        if (isChunkJob && autoSimdBody == NativeTranspiler.AutoSIMD.Enabled
                            && methodSyntax.Body.DescendantNodes().OfType<IdentifierNameSyntax>().Any(identifier =>
                                semanticModelSimd.GetSymbolInfo(identifier).Symbol is IParameterSymbol parameter
                                && parameter.Type.ToDisplayString() == Config.TypeChunkEnabledMask))
                            diagnostics.Add(Diagnostic.Create(AutoSimdFallsBackToPerLaneError, executeMethod.Locations.FirstOrDefault(),
                                structSymbol.Name, autoSimdBody, "explicit ChunkEnabledMask access is only supported on the scalar path; use AutoSIMD = Disabled"));
                        else if (SimdVectorizability.HasNonVectorizableCall(methodSyntax.Body, varAnalyzer, out var reason))
                        {
                            diagnostics.Add(Diagnostic.Create(AutoSimdFallsBackToPerLaneError,
                                executeMethod.Locations.FirstOrDefault() ?? structSymbol.Locations.FirstOrDefault(),
                                structSymbol.Name, autoSimdBody, reason ?? "unknown"));
                        }
                    }
                    catch
                    {
                        // 校验侧分析失败不报 NT031（发射侧该退还是会退，且已有 NT026 兜生成器崩溃）：
                        // 这里宁可漏报，不可把生成器打崩。
                    }
                }
            }

            // NT-05：同 ValidateMethod —— 只有 error 才算失败（warning 只上报、不阻断生成）。
            return !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        }

        /// <summary>IJobEntity Execute 参数校验：Entity 参数（DOTS 式，按值传）豁免 ref/in 要求。</summary>
        private static bool IsInvalidEntityParam(IParameterSymbol p)
        {
            if (NativeTranspiler.IsEntityType(p.Type))
                return false;   // Entity 参数按值传合法
            return (p.RefKind != RefKind.Ref && p.RefKind != RefKind.In
                && !(p.RefKind == RefKind.None && IsRelationComponentType(p.Type))) || !IsUnmanagedType(p.Type);
        }

        public static bool IsUnmanagedType(ITypeSymbol type)
        {
            if (type is IPointerTypeSymbol)
                return true;
            if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                return true;

            var fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (fullName == "EntJoy.Mathematics.float2" ||
                fullName == "EntJoy.Mathematics.int2" ||
                fullName == "EntJoy.Mathematics.uint2")
                return true;

            if (type.IsValueType && !type.IsReferenceType)
            {
                if (type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or
                    SpecialType.System_SByte or SpecialType.System_Byte or
                    SpecialType.System_Int16 or SpecialType.System_UInt16 or
                    SpecialType.System_Int32 or SpecialType.System_UInt32 or
                    SpecialType.System_Int64 or SpecialType.System_UInt64 or
                    SpecialType.System_Single or SpecialType.System_Double or
                    SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
                    return true;

                if (type.TypeKind == TypeKind.Enum)
                    return true;

                if (type.TypeKind == TypeKind.Struct)
                {
                    // System 命名空间下的值类型（Guid/decimal/DateTime/Int128/Half/Vector3 等）没有 C++ 映射。
                    if (type.ContainingNamespace is { } ns
                        && ns.ToDisplayString() is var nsName
                        && (nsName == "System" || nsName.StartsWith("System.", StringComparison.Ordinal)))
                        return false;
                    var namedType = (INamedTypeSymbol)type;
                    foreach (var field in namedType.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                    {
                        if (!IsUnmanagedType(field.Type))
                            return false;
                    }
                    return true;
                }
            }
            return false;
        }

        public static bool IsUnmanagedTypeOrVoid(ITypeSymbol type) =>
            type.SpecialType == SpecialType.System_Void || IsUnmanagedType(type);

        /// <summary>
        /// 判断关系声明是否通过 Multiple 或 MaxTargets 启用多目标。
        /// 分析器不引用 EntJoy.ECS 程序集，通过 MetadataName + 特性名匹配识别。
        /// </summary>
        public static bool IsMultiRelationType(ITypeSymbol type, Compilation compilation)
        {
            if (type is not INamedTypeSymbol namedType || namedType.TypeKind != TypeKind.Struct) return false;
            if (!namedType.AllInterfaces.Any(i => i.ToDisplayString() == Config.TypeIRelationComponent)) return false;
            return namedType.GetAttributes().Any(ad =>
                ad.AttributeClass?.ToDisplayString() == Config.TypeRelationshipComponentAttribute &&
                ad.NamedArguments.Any(arg => (arg.Key == "Multiple" && arg.Value.Value is true)
                    || (arg.Key == "MaxTargets" && arg.Value.Value is int capacity && capacity > 0)));
        }

        public static bool IsRelationComponentType(ITypeSymbol type) =>
            type.AllInterfaces.Any(value => value.ToDisplayString() == Config.TypeIRelationComponent);

        /// <summary>
        /// 判断是否为「托管列表模式」多值关系（[RelationshipComponent(Multiple = true)] 且未指定 MaxTargets 或 MaxTargets &lt; 2）。
        /// 托管模式数据在 EntityManager 托管列表，不进 chunk 列 → Job 不可读，需 NT017 拦截。
        /// 定长多槽列模式（MaxTargets ≥ 2）占 chunk 列，Job 可读，不拦截。
        /// </summary>
        public static bool IsManagedMultiRelationType(ITypeSymbol type, Compilation compilation)
        {
            if (!IsMultiRelationType(type, compilation)) return false;
            foreach (var attr in type.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() != Config.TypeRelationshipComponentAttribute) continue;
                foreach (var namedArg in attr.NamedArguments)
                {
                    if (namedArg.Key == "MaxTargets" && namedArg.Value.Value is int v && v >= 2)
                        return false;   // 定长多槽列模式 → Job 可读
                }
                return true;   // MaxTargets 缺失或 < 2 → 托管模式
            }
            return true;
        }

        private static string? GetDisallowedCall(IMethodSymbol method, InvocationExpressionSyntax invocation,
            SemanticModel model, bool allowChunkMethods = false)
        {
            if (!IsAllowedMethodCall(method, model.Compilation, allowChunkMethods))
                return method.ToDisplayString();
            if (SystemMathCall.IsMapped(method) && SystemMathCall.HasUnsupportedType(method))
                return method.ToDisplayString() + " (this numeric type has no shared native math implementation)";
            return null;
        }

        /// <summary>
        /// 检查方法调用是否被允许。
        /// </summary>
        private static bool IsAllowedMethodCall(IMethodSymbol method, Compilation compilation, bool allowChunkMethods = false)
        {
            // 0. SendEvent 入口（World / EntityManager / SystemAPI）：就地展开为 EventBuffer 写入。
            if (method.Name == Config.SendEvent && method.IsGenericMethod
                && NativeApiSurface.IsEmitEntryType(method.ContainingType, compilation))
                return true;

            // 1. 允许对容器类型的实例方法调用 (NativeList, NativeArray)
            if (!method.IsStatic)
            {
                var containingType = method.ContainingType;
                if (containingType != null && NativeTranspiler.IsEntJoyNativeContainerType(containingType))
                    return true;
                if (allowChunkMethods && NativeApiSurface.IsAllowedChunkMethod(method, compilation))
                    return true;
                return false;
            }

            // 2. 整类放行（Unsafe）。
            if (NativeApiSurface.IsMappedType(method.ContainingType?.ToDisplayString()))
                return true;

            // 3. 系统白名单。
            var fullName = method.ContainingType.ToDisplayString() + "." + method.Name;
            if (NativeApiSurface.TryGetMappedKind(fullName, out _))
                return true;

            // 4. 标记了 [NativeTranspile] 的方法
            if (method.GetAttributes().Any(ad => ad.AttributeClass?.Name == Config.NativeTranspileAttribute))
                return true;

            // 5. 同一程序集中的用户定义静态方法，且签名符合非托管要求
            if (SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly))
            {
                if (!IsUnmanagedTypeOrVoid(method.ReturnType))
                    return false;
                foreach (var p in method.Parameters)
                {
                    if (!IsUnmanagedType(p.Type))
                        return false;
                }
                return true;
            }

            return false;
        }

        private static bool IsDisallowedChunkDataAccess(IMethodSymbol method)
        {
            if (method.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk)
                return false;
            return method.Name == Config.GetComponentDataPtr;
        }

        private static bool IsAllowedChunkSpanLocal(LocalDeclarationStatementSyntax localDecl, SemanticModel semanticModel)
        {
            var localType = semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
            if (localType?.Name is not ("Span" or "ReadOnlySpan") || localType.ContainingNamespace?.ToDisplayString() != "System")
                return false;

            foreach (var variable in localDecl.Declaration.Variables)
            {
                if (variable.Initializer?.Value is not InvocationExpressionSyntax invocation)
                    return false;
                if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                    return false;
                if (method.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk
                    || (method.Name != Config.GetComponentDataSpan && method.Name != Config.GetComponentReadOnlyDataSpan))
                    return false;
            }

            return true;
        }

        /// <summary>bool 变体只对"循环体内条件"的字段发射：循环外的分支去掉特化没有热收益。</summary>
        public static List<IFieldSymbol> GetBoolVariantFields(INamedTypeSymbol jobStruct, SemanticModel semanticModel)
        {
            const int MaxVariantFields = 2;
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null) return new List<IFieldSymbol>();
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return new List<IFieldSymbol>();

            var loopConditionFields = new HashSet<IFieldSymbol>();
            foreach (var id in methodSyntax.Body.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (semanticModel.GetSymbolInfo(id).Symbol is not IFieldSymbol field) continue;
                if (!IsInConditionContext(id)) continue;
                if (!IsInsideLoopBody(id)) continue;
                loopConditionFields.Add(field);
            }

            return GetConditionalReadOnlyFields(jobStruct, semanticModel)
                .Where(f => f.Type.SpecialType == SpecialType.System_Boolean && loopConditionFields.Contains(f))
                .Take(MaxVariantFields)
                .ToList();
        }

        /// <summary>节点是否位于某个循环的循环体内部（对照 for 的声明/条件/增量部分排除）。</summary>
        private static bool IsInsideLoopBody(SyntaxNode node)
        {
            for (var parent = node.Parent; parent != null; parent = parent.Parent)
            {
                switch (parent)
                {
                    case ForStatementSyntax forStmt:
                        if (forStmt.Statement.Contains(node)) return true;
                        if (forStmt.Condition != null && forStmt.Condition.Contains(node)) return false;
                        if (forStmt.Declaration != null && forStmt.Declaration.Contains(node)) return false;
                        if (forStmt.Incrementors.Any(incrementor => incrementor.Contains(node))) return false;
                        break;
                    case ForEachStatementSyntax forEachStmt:
                        if (forEachStmt.Statement.Contains(node)) return true;
                        if (forEachStmt.Expression.Contains(node)) return false;
                        break;
                    case WhileStatementSyntax whileStmt:
                        if (whileStmt.Statement.Contains(node)) return true;
                        if (whileStmt.Condition.Contains(node)) return false;
                        break;
                    case DoStatementSyntax doStmt:
                        if (doStmt.Statement.Contains(node)) return true;
                        if (doStmt.Condition.Contains(node)) return false;
                        break;
                }
            }
            return false;
        }
        private static List<IFieldSymbol> GetConditionalReadOnlyFields(INamedTypeSymbol jobStruct, SemanticModel semanticModel)
        {
            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null)
                return new List<IFieldSymbol>();

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null)
                return new List<IFieldSymbol>();

            var fields = jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToList();

            var assignedFields = new HashSet<IFieldSymbol>();
            foreach (var node in methodSyntax.Body.DescendantNodes())
            {
                ISymbol? assignedSymbol = null;
                if (node is AssignmentExpressionSyntax assignment)
                    assignedSymbol = semanticModel.GetSymbolInfo(assignment.Left).Symbol;
                else if (node is PostfixUnaryExpressionSyntax postfix &&
                         (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
                    assignedSymbol = semanticModel.GetSymbolInfo(postfix.Operand).Symbol;
                else if (node is PrefixUnaryExpressionSyntax prefix &&
                         (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                    assignedSymbol = semanticModel.GetSymbolInfo(prefix.Operand).Symbol;

                if (assignedSymbol is IFieldSymbol field && fields.Contains(field))
                    assignedFields.Add(field);
            }

            var conditionalReadFields = new HashSet<IFieldSymbol>();
            foreach (var node in methodSyntax.Body.DescendantNodes())
            {
                if (node is IdentifierNameSyntax id)
                {
                    var symbol = semanticModel.GetSymbolInfo(id).Symbol;
                    if (symbol is IFieldSymbol field && fields.Contains(field))
                    {
                        if (IsInConditionContext(id))
                            conditionalReadFields.Add(field);
                    }
                }
            }

            return fields.Where(f => !assignedFields.Contains(f) && conditionalReadFields.Contains(f)).ToList();
        }

        private static bool IsInConditionContext(SyntaxNode node)
        {
            var parent = node.Parent;
            while (parent != null)
            {
                if (parent is IfStatementSyntax ifStmt && ifStmt.Condition.Contains(node)) return true;
                if (parent is WhileStatementSyntax whileStmt && whileStmt.Condition.Contains(node)) return true;
                if (parent is DoStatementSyntax doStmt && doStmt.Condition.Contains(node)) return true;
                if (parent is ForStatementSyntax forStmt && forStmt.Condition != null && forStmt.Condition.Contains(node)) return true;
                if (parent is ConditionalExpressionSyntax cond && cond.Condition.Contains(node)) return true;
                if (parent is BinaryExpressionSyntax binary &&
                    (binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression)))
                    return true;
                parent = parent.Parent;
            }
            return false;
        }

        /// <summary>检查标识符是否在 SendEvent 调用链中（如 World.DefaultWorld.SendEvent / 裸 SendEvent）。</summary>
        private static bool IsInSendEventChain(IdentifierNameSyntax identifier)
        {
            // 情况 1：裸调用 SendEvent(...) — identifier 本身就是被调用的方法名
            if (identifier.Identifier.Text == Config.SendEvent)
            {
                if (identifier.Parent is InvocationExpressionSyntax inv && inv.Expression == identifier)
                    return true;
            }

            // 情况 2：MemberAccess 链（World.DefaultWorld.SendEvent / ECS.SendEvent）
            SyntaxNode? current = identifier;
            while (current != null)
            {
                if (current is MemberAccessExpressionSyntax mac
                    && mac.Name.Identifier.Text == Config.SendEvent)
                    return true;
                current = current.Parent;
            }
            return false;
        }
    }
}
