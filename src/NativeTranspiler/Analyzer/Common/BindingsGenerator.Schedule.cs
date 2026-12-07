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

        // Job Schedule 方法
        private static void GenerateJobScheduleMethod(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var facts = JobFacts.ForShape(jobStruct);
            bool isChunk = facts.IsChunk;
            bool isParallelFor = facts.IsRange;
            bool isFor = facts.IsFor;
            string jobTypeName = jobStruct.ToDisplayString();

            var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            var fullFacts = JobFacts.For(jobStruct, compilation, attrSymbol);
            bool useMT = fullFacts.UsesIspcMT;

            var parameters = new List<string>();
            // Use 'ref' for the internal Schedule_XXX method (caller already has a reference)
            parameters.Add($"ref {jobTypeName} job");
            if (isChunk)
            {
                parameters.Add("QueryBuilder query");
            }
            else if (isParallelFor || isFor)
            {
                parameters.Add("int arrayLength");
            // IJobFor 也允许指定 innerBatchCount，保持接口统一。
                parameters.Add("int innerBatchCount = 0");
            }
            parameters.Add("JobHandle dependsOn = default");
            // 调用点声明的认领几何必须能透到原生。
            //   此前生成的重载里没有任何几何形参 ⇒ 调用点写成 `job.Schedule(len, 0, h, ClaimPolicy.Spread)`
            //   时 C# 重载解析绑不到原生重载，静默落到托管的 `JobExtensions.Schedule<T>`：
            //   键从"模块内 RVA"变成堆地址（批表/[JOBPERKEY] 全部对不上）、`applied` 15→12、
            //   该 pass 慢 2.4×（宿主注释实测 place 2.2→5.3 ms）。
            //   位置与扩展方法保持一致（跟在 dependsOn 之后）且带默认值 ⇒ 既有调用点逐位不变。
            if (isParallelFor) parameters.Add("ClaimPolicy claim = ClaimPolicy.Auto");
            if (isChunk)
            {
                // 多 World 支持：显式指定 World（默认 DefaultWorld）。
                // 数组类 job（IJobFor/IJobParallelFor/Batch）无 World 概念，不发射该参数
                // ——它会让 Jobs-only 项目因 World 类型缺失而编译失败。
                parameters.Add("World world = null");
            }

            // 公开签名直接承载调度体：不再生成只做转发的 `ScheduleNative_*` 薄包装。
            AppendAt(sb, 2, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
            AppendAt(sb, 2, $"public static JobHandle Schedule_{jobStruct.Name}({string.Join(", ", parameters)})");
            AppendAt(sb, 2, "{");
            bool copiedContext = false;
            if (!isChunk)
            {
                // Debug 下 NativeArray 带 GC 引用（DisposeSentinel）→ Job struct 非 blittable，裸拷贝布局不可靠；
                // 改为显式逐字段写入（与 C++ Adapter 偏移一致），Debug/Release 均正确。
                var (marshalled, explicitOk, totalSize) = ComputeJobFieldMarshal(jobStruct);
                if (explicitOk)
                {
                    EmitContextLayoutConstants(sb, marshalled, totalSize);
                    AppendAt(sb, 3, "int size = __ctx_Size;");
                    copiedContext = totalSize <= MaxCopiedContextStackBytes;
                    if (copiedContext)
                    {
                        if (totalSize == 0) sb.AppendLine("            IntPtr nativePtr = IntPtr.Zero;");
                        else
                        {
                            AppendAt(sb, 3, "byte* __dst = stackalloc byte[size];");
                            AppendAt(sb, 3, "IntPtr nativePtr = (IntPtr)__dst;");
                            EmitExplicitFieldWrites(sb, marshalled, "__dst", "job");
                        }
                    }
                    else
                    {
                        AppendAt(sb, 3, "IntPtr nativePtr = NativeJobScheduler.RentJobContext(size);");
                        AppendAt(sb, 3, "try");
                        AppendAt(sb, 3, "{");
                        AppendAt(sb, 3, "byte* __dst = (byte*)nativePtr;");
                        EmitExplicitFieldWrites(sb, marshalled, "__dst", "job");
                        AppendAt(sb, 3, "}");
                        AppendAt(sb, 3, "catch");
                        AppendAt(sb, 3, "{");
                        AppendAt(sb, 4, "((delegate* unmanaged[Cdecl]<IntPtr, void>)NativeJobScheduler.PooledJobContextCleanupPtr)(nativePtr);");
                        AppendAt(sb, 4, "throw;");
                        AppendAt(sb, 3, "}");
                    }
                    sb.AppendLine();
                }
                else
                {
                    // 含不支持字段（NativeList 等）：退回裸拷贝（Release 正确；Debug 由显式路径覆盖的场景外）
                    AppendAt(sb, 3, $"int size = sizeof({jobTypeName});");
                    AppendAt(sb, 3, "IntPtr nativePtr = NativeJobScheduler.RentJobContext(size);");
                    AppendAt(sb, 3, "void* originalPtr = Unsafe.AsPointer(ref job);");
                    AppendAt(sb, 3, "Unsafe.CopyBlockUnaligned((void*)nativePtr, originalPtr, (uint)size);");
                    sb.AppendLine();
                }
            }

            if (isChunk)
            {
                AppendAt(sb, 3, "world ??= World.DefaultWorld;");
                AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
                // SendEvent: 内联注册事件元数据
                var evtTypesInline = CppJobGenerator.CollectSendEventTypes(jobStruct, compilation);
                if (evtTypesInline.Count > 0)
                {
                    var evtTypeArgs = string.Join(", ", evtTypesInline.Select(t =>
                        $"typeof({t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})"));
                    AppendAt(sb, 3, $"ChunkJobScheduler.RegisterEventBufferMeta(typeof({jobTypeName}), new Type[] {{ {evtTypeArgs} }});");
                }
                // native IJobEntity 走 EntityBatch 路径（Unity 风格），
                // 使用 EntityBatchData 代替 ChunkJobData，消除 requiredComponentArrays 间接层。
                string funcPtrName;
                string extraArgs;
                string scheduleMethod;
                if (CppJobGenerator.IsEntityJob(jobStruct))
                {
            // IJobEntity 统一走 Chunk 级 range 调度。
                    scheduleMethod = "ScheduleChunkRangeRaw";
                    funcPtrName = $"{BindingsNames.ChunkRangeFuncPtr(jobStruct)}";
                    extraArgs = "";
                }
                else
                {
                    // ISPC 走 ChunkRange；AutoSIMD 和普通 C++ 走 EntityBatch（AutoSIMD adapter 已支持
                    // SimdControlFlowGenerator 真 SIMD，不再需要回退 ChunkRange）。
                    // 有 shared 组件时 EntityBatchAdapter 不存在（shared 值 per-chunk），走 ChunkRange 回退。
                    bool isIspc = fullFacts.IsIspc;
                    bool hasShared = CppJobGenerator.CollectSharedComponentTypes(jobStruct, compilation).Count > 0;
                    if (isIspc || hasShared)
                    {
                        scheduleMethod = "ScheduleChunkRangeRaw";
                        funcPtrName = $"{BindingsNames.ChunkRangeFuncPtr(jobStruct)}";
                        extraArgs = "";
                    }
                    else
                    {
                        scheduleMethod = "ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize";
                        funcPtrName = $"{BindingsNames.ChunkEntityBatchFuncPtr(jobStruct)}";
                        extraArgs = $", 0, 0";
                    }
                }
                AppendAt(sb, 3, $"NativeJobHandle nativeHandle = ChunkJobScheduler.{scheduleMethod}(");
                AppendAt(sb, 4, $"ref job, world.EntityManager, query, {funcPtrName}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}{extraArgs}, dependsOn._nativeHandle, world);");
                AppendAt(sb, 3, $"return new JobHandle(nativeHandle);");
            }
            else if (isParallelFor || isFor)
            {
                // 自适应批次大小
                if (useMT)
                {
                    AppendAt(sb, 3, $"int actualBatchSize = innerBatchCount > 0 ? innerBatchCount : arrayLength;");
                }
                else
                {
                    // 0 = 直通原生 ResolveChunkSize（tiles/worker 通用化粒度）；非 0 显式 batch 原样传。
                    AppendAt(sb, 3, $"int actualBatchSize = innerBatchCount;");
                }

                // 几何只在真并行批上有意义（IJobFor 是单线程串行语义）⇒ 只在 isParallelFor 时透传。
                string claimArg = isParallelFor ? ", claim" : "";
                string rangeSchedule = CppJobGenerator.IsParallelForJob(jobStruct)
                    ? "ScheduleParallelForRangeRaw" : "ScheduleParallelForBatchRaw";
                if (copiedContext)
                {
                    string claimValue = isParallelFor ? "claim" : "ClaimPolicy.Auto";
                    string indexed = CppJobGenerator.IsParallelForJob(jobStruct) ? "true" : "false";
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleParallelForCopiedRaw(");
                    AppendAt(sb, 4, $"{BindingsNames.BatchFuncPtr(jobStruct)}, nativePtr, size, arrayLength, actualBatchSize, dependsOn._nativeHandle, {claimValue}, {indexed});");
                }
                else
                {
                    AppendAt(sb, 3, $"NativeJobHandle nativeHandle = NativeJobScheduler.{rangeSchedule}(");
                    AppendAt(sb, 4, $"{BindingsNames.BatchFuncPtr(jobStruct)}, nativePtr, EntJoy.JobSystem.NativeJobScheduler.PooledJobContextCleanupPtr, arrayLength, actualBatchSize, dependsOn._nativeHandle{claimArg});");
                }
                AppendAt(sb, 3, $"NativeJobScheduler.RegisterScheduledJob(nativeHandle, \"{jobStruct.Name}\");");
                AppendAt(sb, 3, "return new JobHandle(nativeHandle);");
            }
            else
            {
                if (copiedContext)
                {
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleCopiedRaw(");
                    AppendAt(sb, 4, $"{BindingsNames.JobFuncPtr(jobStruct)}, nativePtr, size, dependsOn._nativeHandle);");
                }
                else
                {
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleRaw(");
                    AppendAt(sb, 4, $"{BindingsNames.JobFuncPtr(jobStruct)}, nativePtr, EntJoy.JobSystem.NativeJobScheduler.PooledJobContextCleanupPtr, dependsOn._nativeHandle);");
                }
                AppendAt(sb, 3, $"NativeJobScheduler.RegisterScheduledJob(nativeHandle, \"{jobStruct.Name}\");");
                AppendAt(sb, 3, "return new JobHandle(nativeHandle);");
            }
            AppendAt(sb, 2, "}");
            sb.AppendLine();

            if (isChunk)
            {
                // 确定后端是否为 ISPC（ScheduleWithWorkerCap 与 ScheduleWithWorkerCapAndRangeSize 共用）
                var attrSymCap = AttributeHelper.GetAttributeSymbol(compilation);
                bool isIspcCap = AttributeHelper.IsIspcBackend(jobStruct, attrSymbol);

                AppendChunkCapSchedules(sb, jobStruct, compilation, jobTypeName, isIspcCap);
            }
        }

        private static string BuildRequiredComponentTypeIdsInitializer(IEnumerable<INamedTypeSymbol> requiredTypes)
        {
            var ids = string.Join(", ", requiredTypes.Select(t => $"ComponentTypeManager.GetComponentType(typeof({t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})).Id"));
            return string.IsNullOrWhiteSpace(ids) ? "Array.Empty<int>()" : $"new int[] {{ {ids} }}";
        }

        private static void GenerateJobExtensionMethod(StringBuilder sb, INamedTypeSymbol jobStruct)
        {
            var facts = JobFacts.ForShape(jobStruct);
            bool isChunk = facts.IsChunk;
            bool isParallelFor = facts.IsRange;
            bool isFor = facts.IsFor;
            string jobTypeName = jobStruct.ToDisplayString();

            if (isChunk)
            {
                AppendAt(sb, 1, $"public static JobHandle Schedule(this {jobTypeName} job, QueryBuilder query, JobHandle dependsOn = default)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{jobStruct.Name}(ref job, query, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, $"public static JobHandle ScheduleWithWorkerCap(this {jobTypeName} job, QueryBuilder query, int workerCap, JobHandle dependsOn = default)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCap_{jobStruct.Name}(ref job, query, workerCap, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, $"public static JobHandle ScheduleWithWorkerCapAndRangeSize(this {jobTypeName} job, QueryBuilder query, int workerCap, int rangeSize, JobHandle dependsOn = default)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCapAndRangeSize_{jobStruct.Name}(ref job, query, workerCap, rangeSize, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();

            }
            else if (isParallelFor || isFor)
            {
                // ParallelFor/For: keep optional dependsOn (existing generic Schedule<T> has arrayLength params, no collision)
                var parameters = new List<string>
                {
                    $"this {jobTypeName} job",
                    "int arrayLength",
                    "int innerBatchCount = 0",
                    "JobHandle dependsOn = default"
                };
                // 调用点透传认领几何（仅在真并行批上；IJobFor 是单线程串行语义）。
                // 末尾 + 默认值 ⇒ 既有调用点不变，且不会与托管 `JobExtensions.Schedule<T>` 产生歧义
                // （具体扩展方法优先于泛型）。
                string claimParam = isParallelFor ? ", ClaimPolicy claim = ClaimPolicy.Auto" : "";
                string claimArgE = isParallelFor ? ", claim" : "";
                AppendAt(sb, 1, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
                AppendAt(sb, 1, $"public static JobHandle Schedule({string.Join(", ", parameters)}{claimParam})");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{jobStruct.Name}(ref job, arrayLength, innerBatchCount, dependsOn{claimArgE});");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
            }
            else
            {
                // IJob: generate two overloads (no-arg and dependsOn) to beat existing Schedule<T>(this T job)
                AppendAt(sb, 1, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
                AppendAt(sb, 1, $"public static JobHandle Schedule(this {jobTypeName} job)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{jobStruct.Name}(ref job, default);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
                AppendAt(sb, 1, $"public static JobHandle Schedule(this {jobTypeName} job, JobHandle dependsOn)");
                AppendAt(sb, 1, "{");
                AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{jobStruct.Name}(ref job, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
            }
        }

        private static void GenerateJobRunMethod(StringBuilder sb, INamedTypeSymbol jobStruct)
        {
            var facts = JobFacts.ForShape(jobStruct);
            bool isChunk = facts.IsChunk;
            bool isParallelFor = facts.IsRange;
            bool isFor = facts.IsFor;
            string jobTypeName = jobStruct.ToDisplayString();

            var parameters = new List<string>();
            // Must match existing JobExtensions signature (this T job) to take precedence in overload resolution
            parameters.Add($"this {jobTypeName} job");
            if (isChunk)
            {
                parameters.Add("QueryBuilder query");
            }
            else if (isParallelFor || isFor)
            {
                parameters.Add("int arrayLength");
            }

            AppendAt(sb, 1, $"public static void Run({string.Join(", ", parameters)})");
            AppendAt(sb, 1, "{");
            if (isChunk)
            {
                // ImmediateNative：主线程同步执行，零 worker 唤醒、无 handle 往返
                AppendAt(sb, 2, $"NativeTranspiler.Bindings.NativeExports.RunImmediate_{jobStruct.Name}(ref job, query);");
            }
            else if (isParallelFor || isFor)
            {
                // 与派发同一条缓存指针：`Run` 不再每次做一次字符串查找，
                // 换 DLL 后的代次刷新也与调度路径一致（同一份 `__NativeExportSlot`）。
                AppendAt(sb, 2, "unsafe");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, $"{jobTypeName}* jobPtr = &job;");
                AppendAt(sb, 3, $"var execute = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeTranspiler.Bindings.NativeExports.{BindingsNames.BatchFuncPtr(jobStruct)};");
                AppendAt(sb, 3, "execute(jobPtr, 0, arrayLength);");
                AppendAt(sb, 2, "}");
            }
            else
            {
                AppendAt(sb, 2, $"unsafe");
                AppendAt(sb, 2, $"{{");
                AppendAt(sb, 3, $"{jobTypeName}* jobPtr = &job;");
                AppendAt(sb, 3, $"{{");
                var args = BuildJobExecuteArgsForFixed(jobStruct);
                AppendAt(sb, 4, $"NativeTranspiler.Bindings.NativeExports.{jobStruct.Name}_Execute({string.Join(", ", args)});");
                AppendAt(sb, 3, $"}}");
                AppendAt(sb, 2, $"}}");
            }
            AppendAt(sb, 1, "}");
            sb.AppendLine();
        }

        private static List<string> BuildJobExecuteArgsForFixed(INamedTypeSymbol jobStruct)
        {
            var args = new List<string>();
            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
            {
                if (NativeTranspiler.IsEntJoyNativeContainerType(field.Type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.NativeList))
                    {
                        args.Add($"jobPtr->{field.Name}.GetListData()");
                    }
                    else
                    {
                        var elementType = NativeTranspiler.GetContainerElementType(field.Type);
                        var csElementType = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        string getter = NativeTranspiler.IsReadOnlyNativeArray(field.Type) ? "GetUnsafeReadOnlyPtr" : "GetUnsafePtr";
                        args.Add($"({csElementType}*)jobPtr->{field.Name}.{getter}(), jobPtr->{field.Name}.Length");
                    }
                }
                else
                {
                    if (field.Type is IPointerTypeSymbol)
                        args.Add($"jobPtr->{field.Name}");
                    else
                        args.Add($"&jobPtr->{field.Name}");
                }
            }
            return args;
        }

        /// <summary>chunk 级调度的两个带 workerCap 入口与主线程同步入口（ISPC / EntityBatch / Range 三种取址）。
        /// 仅在 <c>isChunk</c> 成立时发射。</summary>
        private static void AppendChunkCapSchedules(StringBuilder sb, INamedTypeSymbol jobStruct,
            Compilation compilation, string jobTypeName, bool isIspcCap)
        {
            if (isIspcCap)
            {
                // ISPC entity jobs use EntityBatch, ISPC chunk jobs use fallback
                bool isEntityJob = CppJobGenerator.IsEntityJob(jobStruct);
                // IJobEntity ISPC 使用 chunk 级 range 调度
                string ispcFuncPtr;
                string ispcScheduleMethod;
                if (isEntityJob)
                {
                    ispcFuncPtr = $"{BindingsNames.ChunkRangeFuncPtr(jobStruct)}";
                    ispcScheduleMethod = "ScheduleChunkRangeRaw";
                }
                else
                {
                    ispcFuncPtr = $"{BindingsNames.ChunkFuncPtr(jobStruct)}";
                    ispcScheduleMethod = "ScheduleChunkRawWithWorkerCap";
                }

                AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCap_{jobStruct.Name}(ref {jobTypeName} job, QueryBuilder query, int workerCap, JobHandle dependsOn = default, World world = null)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, "world ??= World.DefaultWorld;");
                AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
                AppendAt(sb, 3, $"NativeJobHandle nativeHandle = ChunkJobScheduler.{ispcScheduleMethod}(");
                sb.AppendLine(isEntityJob
                    ? $"                ref job, world.EntityManager, query, {ispcFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, dependsOn._nativeHandle, world);"
                    : $"                ref job, world.EntityManager, query, {ispcFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, workerCap, dependsOn._nativeHandle, world);");
                AppendAt(sb, 3, $"return new JobHandle(nativeHandle);");
                AppendAt(sb, 2, "}");
                sb.AppendLine();

                // ScheduleChunkRawWithWorkerCapAndRangeSize for chunk ISPC, EntityBatch for entity ISPC
                string ispcScheduleMethod2 = isEntityJob ? "ScheduleChunkRangeRaw" : "ScheduleChunkRawWithWorkerCapAndRangeSize";
                AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCapAndRangeSize_{jobStruct.Name}(ref {jobTypeName} job, QueryBuilder query, int workerCap, int rangeSize, JobHandle dependsOn = default, World world = null)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, "world ??= World.DefaultWorld;");
                AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
                AppendAt(sb, 3, $"NativeJobHandle nativeHandle = ChunkJobScheduler.{ispcScheduleMethod2}(");
                sb.AppendLine(isEntityJob
                    ? $"                ref job, world.EntityManager, query, {ispcFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, dependsOn._nativeHandle, world);"
                    : $"                ref job, world.EntityManager, query, {ispcFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, workerCap, rangeSize, dependsOn._nativeHandle, world);");
                AppendAt(sb, 3, $"return new JobHandle(nativeHandle);");
                AppendAt(sb, 2, "}");
                sb.AppendLine();
            }
            else
            {
                // AutoSIMD/普通 C++：无 shared → EntityBatch；有 shared → ChunkRaw 回退
                // （与 ISPC chunk 分支一致用 ChunkFuncPtr + ScheduleChunkRawWithWorkerCap*，
                //   EntityBatch 指针在 shared 时不生成，避免传 IntPtr.Zero）
                bool hasSharedCap = CppJobGenerator.CollectSharedComponentTypes(jobStruct, compilation).Count > 0;
                bool isEntityJobCap = CppJobGenerator.IsEntityJob(jobStruct);
                string capFuncPtr = (isEntityJobCap || hasSharedCap)
                    ? (isEntityJobCap ? $"{BindingsNames.ChunkRangeFuncPtr(jobStruct)}" : $"{BindingsNames.ChunkFuncPtr(jobStruct)}")
                    : $"{BindingsNames.ChunkEntityBatchFuncPtr(jobStruct)}";
                string capMethod = isEntityJobCap
                    ? "ScheduleEntityRangeRawWithWorkerCapAndRangeSize"
                    : hasSharedCap
                        ? "ScheduleChunkRawWithWorkerCapAndRangeSize"
                        : "ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize";

                AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCap_{jobStruct.Name}(ref {jobTypeName} job, QueryBuilder query, int workerCap, JobHandle dependsOn = default, World world = null)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, "world ??= World.DefaultWorld;");
                AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
                AppendAt(sb, 3, $"NativeJobHandle nativeHandle = ChunkJobScheduler.{capMethod}(");
                AppendAt(sb, 4, $"ref job, world.EntityManager, query, {capFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, workerCap, 0, dependsOn._nativeHandle, world);");
                AppendAt(sb, 3, $"return new JobHandle(nativeHandle);");
                AppendAt(sb, 2, "}");
                sb.AppendLine();

                AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCapAndRangeSize_{jobStruct.Name}(ref {jobTypeName} job, QueryBuilder query, int workerCap, int rangeSize, JobHandle dependsOn = default, World world = null)");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, "world ??= World.DefaultWorld;");
                AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
                AppendAt(sb, 3, $"NativeJobHandle nativeHandle = ChunkJobScheduler.{capMethod}(");
                AppendAt(sb, 4, $"ref job, world.EntityManager, query, {capFuncPtr}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, workerCap, rangeSize, dependsOn._nativeHandle, world);");
                AppendAt(sb, 3, $"return new JobHandle(nativeHandle);");
                AppendAt(sb, 2, "}");
                sb.AppendLine();
            }

            AppendAt(sb, 2, $"public static void RunImmediate_{jobStruct.Name}(ref {jobTypeName} job, QueryBuilder query, World world = null)");
            AppendAt(sb, 2, "{");
            // ImmediateNative：主线程同步执行，零 worker 唤醒、无 handle 往返
            AppendAt(sb, 3, "world ??= World.DefaultWorld;");
            AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
            // SendEvent: 内联注册事件元数据
            var runEvtTypes = CppJobGenerator.CollectSendEventTypes(jobStruct, compilation);
            if (runEvtTypes.Count > 0)
            {
                var evtTypeArgs = string.Join(", ", runEvtTypes.Select(t =>
                    $"typeof({t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})"));
                AppendAt(sb, 3, $"ChunkJobScheduler.RegisterEventBufferMeta(typeof({jobTypeName}), new Type[] {{ {evtTypeArgs} }});");
            }
            if (isIspcCap)
                AppendAt(sb, 3, $"ChunkJobScheduler.RunChunkRangeImmediate(ref job, world.EntityManager, query, {BindingsNames.ChunkRangeFuncPtr(jobStruct)}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, world);");
            else if (CppJobGenerator.IsEntityJob(jobStruct))
                AppendAt(sb, 3, $"ChunkJobScheduler.RunChunkRangeImmediate(ref job, world.EntityManager, query, {BindingsNames.ChunkRangeFuncPtr(jobStruct)}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, world);");
            else
            {
                // 有 shared 组件时 EntityBatchAdapter 不存在（shared 值 per-chunk），走 ChunkRange 回退
                bool hasShared = CppJobGenerator.CollectSharedComponentTypes(jobStruct, compilation).Count > 0;
                if (hasShared)
                    AppendAt(sb, 3, $"ChunkJobScheduler.RunChunkRangeImmediate(ref job, world.EntityManager, query, {BindingsNames.ChunkRangeFuncPtr(jobStruct)}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, world);");
                else
                    AppendAt(sb, 3, $"ChunkJobScheduler.RunChunkImmediate(ref job, world.EntityManager, query, {BindingsNames.ChunkEntityBatchFuncPtr(jobStruct)}, {BindingsNames.RequiredComponentTypeIds(jobStruct)}, world);");
            }
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }

    }
}