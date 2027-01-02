using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Analyzer
{
    // 职责：保存 NativeTranspiler 面向用户源码的诊断契约；触发条件见校验实现。
    // 修改 ID、严重级别、消息或描述符时同步 AnalyzerReleases.Unshipped.md。
    public static partial class NativeTranspileValidator
    {
        public static readonly DiagnosticDescriptor InvalidReturnTypeError = new("NT001", "Invalid return type", "[NativeTranspile] method '{0}' return type '{1}' must be unmanaged or void", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidParameterTypeError = new("NT002", "Invalid parameter type", "[NativeTranspile] method '{0}' parameter '{1}' type '{2}' must be unmanaged", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidLocalVariableTypeError = new("NT003", "Invalid local variable type", "[NativeTranspile] method '{0}' local variable '{1}' type '{2}' must be unmanaged. 局部数组（含定长数组）与托管类型不支持：把临时缓冲改成 job 字段传入（NativeArray/UnsafeList），或放进 job 结构体字段后在体内取本地别名.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor DisallowedMethodCallError = new("NT004", "Disallowed method call", "[NativeTranspile] method '{0}' cannot call '{1}' because its signature contains non‑unmanaged types or it is not a static method in the same assembly", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedObjectCreationError = new("NT005", "Managed object creation", "[NativeTranspile] method '{0}' cannot create managed object of type '{1}'", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ReferenceTypeUsageError = new("NT006", "Reference type usage", "[NativeTranspile] method '{0}' uses reference type '{1}' which is not allowed. 引用类型静态字段（如 `static readonly int[]`）、`switch` 表达式、字符串、委托都无法转译：把常量表改成 job 的 NativeArray 字段由宿主传入，`switch` 表达式改成 if/else 或静态查表.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobTypeError = new("NT007", "Invalid Job type", "[NativeTranspile] can only be applied to structs. '{0}' is not a struct.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MissingJobInterfaceError = new("NT008", "Missing Job interface", "[NativeTranspile] struct '{0}' must implement IJob, IJobParallelFor, IJobParallelForBatch, IJobFor, IJobChunk, or IJobEntity", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobFieldError = new("NT009", "Invalid Job field", "[NativeTranspile] struct '{0}' field '{1}' type '{2}' must be unmanaged", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MissingExecuteMethodError = new("NT010", "Missing Execute method", "[NativeTranspile] struct '{0}' must contain an Execute method", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor AmbiguousExecuteError = new("NT039", "Ambiguous Execute overload", "[NativeTranspile] struct '{0}' has multiple Execute overloads with component parameters; keep one component Execute signature or implement an explicit Execute contract", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InstancePropertyNotSupportedError = new("NT040", "Job instance properties are not supported", "[NativeTranspile] struct '{0}' declares instance property '{1}'; use a field so the value has an explicit native layout", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ExpressionBodiedJobError = new("NT034", "Execute requires a block body",
            "[NativeTranspile] struct '{0}' uses an expression-bodied Execute. Use a block body for native job translation.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor RelationshipWriteError = new("NT036", "Relationship columns are read-only",
            "[NativeTranspile] '{0}' cannot request writable access to relationship '{1}'. Use in/value parameters or GetComponentReadOnlyDataNativeArray/GetComponentReadOnlyDataSpan; submit changes through ECB.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor DisallowedChunkDataAccessError = new("NT012", "Disallowed chunk data access", "[NativeTranspile] IJobChunk method '{0}' cannot call '{1}'. Use ArchetypeChunk.GetComponentDataNativeArray<T>() for native chunk data access.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor InvalidJobEntityError = new("NT013", "Invalid IJobEntity", "[NativeTranspile] IJobEntity struct '{0}' requires C++/ISPC and unmanaged ref/in components, by-value relationships, or Entity parameters", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedSharedComponentError = new("NT014", "Managed shared component access", "[NativeTranspile] GetSharedComponent<{0}>() cannot access managed shared component type. Only blittable shared components can be accessed in [NativeTranspile] jobs. Use C# main thread or job struct field capture instead.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor ManagedEventTypeError = new("NT015", "Managed event type", "[NativeTranspile] SendEvent<{0}>(): event type must be unmanaged (blittable). Managed types are not supported in native jobs. Use a blittable signal struct instead.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeLayoutError = new("NT016", "Unsupported native layout",
            "[NativeTranspile] '{0}' cannot be translated: type '{1}' uses {2}, which the native backend does not support",
            "NativeTranspiler", DiagnosticSeverity.Error, true, customTags: WellKnownDiagnosticTags.NotConfigurable);
        public static readonly DiagnosticDescriptor MultiRelationAccessError = new("NT017", "Multi-relation access in native job", "[NativeTranspile] '{0}' cannot access [RelationshipComponent(Multiple = true)] relation type '{1}'. Multi-relation data is stored in managed lists on the main thread and is not readable from native jobs. Use main-thread APIs, an owned target copy, or a fixed-capacity relationship column.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor AutoSimdRequiresCppBackendError = new("NT019", "AutoSIMD requires Cpp backend", "[NativeTranspile] struct '{0}' sets AutoSIMD = Enabled together with Target = Ispc; the ISPC backend never reads AutoSIMD (it vectorizes via foreach/gang), so the flag is silently dropped. Drop AutoSIMD, or switch Target to Cpp.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor MathPrecisionRequiresCppBackendError = new("NT020", "MathPrecision requires Cpp backend", "[NativeTranspile] struct '{0}' sets MathPrecision for the ISPC backend. Use MathLib to select ISPC math kernels.", "NativeTranspiler", DiagnosticSeverity.Error, true);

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
        public static readonly DiagnosticDescriptor CppMathLibRequiresCppBackendError = new("NT021", "CppMathLib requires Cpp backend", "[NativeTranspile] struct '{0}' sets CppMathLib = fast but Target is not Cpp; that flag only controls the /fp:fast compilation unit split for C++ jobs", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UseIspcMtRequiresIspcBackendError = new("NT022", "UseISPC_MT requires Ispc backend", "[NativeTranspile] struct '{0}' sets UseISPC_MT but Target is not Ispc; the multi-task ISPC variant is only generated for the ISPC backend", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor IspcMtEntityUnsupportedError = new("NT037", "IJobEntity does not support UseISPC_MT", "[NativeTranspile] struct '{0}' is an IJobEntity with UseISPC_MT: the multi-task ISPC variant is not generated for entity jobs, so the job registers symbols that never exist and fails at load time. Drop UseISPC_MT, or convert the job to IJobChunk.", "NativeTranspiler", DiagnosticSeverity.Error, true);
        /// <summary>chunk 级作业已弃用 UseISPC_MT。</summary>
        public static readonly DiagnosticDescriptor IspcMtChunkUnsupportedError = new("NT038", "IJobChunk does not support UseISPC_MT", "[NativeTranspile] struct '{0}' is an IJobChunk with UseISPC_MT, which is deprecated: chunk-level parallelism already comes from the scheduler across chunks, and a single chunk (16 KiB, hundreds of entities) is far below a sensible ISPC task grain — nesting a second thread pool inside each chunk both risks deadlock and measured 70-80x slower. Drop UseISPC_MT; for more parallelism use ScheduleWithWorkerCapAndRangeSize and let the scheduler split ranges.", "NativeTranspiler", DiagnosticSeverity.Error, true);

        /// <summary>NT031：显式请求的 AutoSIMD 组合在该 Job 类型上不可用（IJobEntity 启用 AutoSIMD，
        /// 或 IJobChunk 启用 AutoSIMD 同时显式访问 ChunkEnabledMask）。其它 StraightLine 未覆盖的形态直接发射标量代码。</summary>
        public static readonly DiagnosticDescriptor AutoSimdFallsBackToPerLaneError = new("NT031", "AutoSIMD cannot vectorize this job shape", "[NativeTranspile] struct '{0}' sets AutoSIMD = {1}, but its body or job kind is outside the vectorized path ({2}). Use AutoSIMD = Disabled for scalar C++.", "NativeTranspiler", DiagnosticSeverity.Error, true);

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


        public static readonly DiagnosticDescriptor IspcSyntaxNotSupportedError = new("NT035", "Unsupported ISPC syntax",
            "[NativeTranspile] ISPC method '{0}' does not support {1}", "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor NativeReferenceWriteError = new("NT041", "NativeReference writes are not supported in native job",
            "[NativeTranspile] method '{0}' cannot write NativeReference.Value; native jobs support reading the value only",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeHashMapOperationError = new("NT043", "Unsupported NativeHashMap operation in native job",
            "[NativeTranspile] method '{0}' uses unsupported NativeHashMap operation '{1}'. Supported read-only members: Count, Capacity, ContainsKey(key), TryGetValue(key, out existingLocal).",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeHashSetOperationError = new("NT045", "Unsupported NativeHashSet operation in native job",
            "[NativeTranspile] method '{0}' uses unsupported NativeHashSet operation '{1}'. Supported read-only members: Count, Capacity, Contains(item).",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeQueueOperationError = new("NT047", "Unsupported NativeQueue operation in native job",
            "[NativeTranspile] method '{0}' uses unsupported queue operation '{1}'. NativeQueue<T>/NativeRingQueue<T> are read-only views: supported members are Count, Capacity, IsCreated, IsEmpty, NativeRingQueue.IsFull, and TryPeek(out existingLocal).",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedNativeListOperationError = new("NT048", "Unsupported NativeList operation in native job",
            "[NativeTranspile] method '{0}' uses unsupported list operation '{1}'. NativeList<T> native operations: Add, Insert, RemoveAt, RemoveAtSwapBack, Clear, Resize, EnsureCapacity, TrimExcess, GetUnsafePtr, Length, Capacity and indexing. Dispose, Array/Span views and GetListData remain managed-only.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsupportedContainerAbiError = new("NT049", "Unsupported container ABI shape",
            "[NativeTranspile] method '{0}' cannot use container '{1}' as a return type or ref/out parameter; pass resource containers by value or in",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor SendEventRequiresChunkJobError = new("NT050", "SendEvent requires an IJobChunk job",
            "[NativeTranspile] '{0}' uses SendEvent<T>(), but event-buffer bindings and World dispatch exist only for IJobChunk jobs; ordinary IJob/IJobParallelFor/IJobEntity/static methods have no event binding. Move this work to an IJobChunk, or call SendEvent on the main thread.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
        public static readonly DiagnosticDescriptor UnsafeListNotSupportedError = new("NT051", "UnsafeList is not supported in native jobs",
            "[NativeTranspile] '{0}' uses UnsafeList<T> '{1}'; UnsafeList fields, parameters and locals have no native write binding (only NativeList<T> exposes writable list bindings and NativeArray<T> exposes the read-only view). Use NativeList<T> for writable lists.",
            "NativeTranspiler", DiagnosticSeverity.Error, true);
    }
}
