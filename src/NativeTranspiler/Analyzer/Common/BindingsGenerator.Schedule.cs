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

        private static void GenerateJobScheduleMethod(StringBuilder sb, INamedTypeSymbol jobStruct, Compilation compilation,
            JobFacts facts, bool managedOnly = false)
        {
            if (facts.IsChunk)
            {
                GenerateChunkDispatch(sb, jobStruct, facts, managedOnly);
                return;
            }

            string jobTypeName = jobStruct.ToDisplayString();
            bool hasRange = facts.IsRange;
            bool indexed = CppJobGenerator.IsParallelForJob(jobStruct);
            var parameters = new List<string> { $"ref {jobTypeName} job" };
            if (hasRange)
            {
                parameters.Add("int arrayLength");
                parameters.Add("int innerBatchCount = 0");
            }
            parameters.Add("JobHandle dependsOn = default");
            if (facts.IsRange) parameters.Add("ClaimPolicy claim = ClaimPolicy.Auto");

            AppendAt(sb, 2, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
            AppendAt(sb, 2, $"public static JobHandle Schedule_{BindingsNames.Token(jobStruct)}({string.Join(", ", parameters)})");
            AppendAt(sb, 2, "{");
            AppendAt(sb, 3, "JobScheduler.EnsureInitialized();");
            if (hasRange)
            {
                string batchSize = facts.UsesIspcMT ? "innerBatchCount > 0 ? innerBatchCount : arrayLength" : "innerBatchCount";
                AppendAt(sb, 3, $"int actualBatchSize = {batchSize};");
            }
            string fallback = facts.IsFor ? "JobScheduler.ScheduleFor(ref job, arrayLength, dependsOn)"
                : indexed ? "JobScheduler.ScheduleParallelFor(ref job, arrayLength, actualBatchSize, dependsOn, claim)"
                : hasRange ? "JobScheduler.ScheduleBatch(ref job, arrayLength, actualBatchSize, dependsOn, claim)"
                : "JobScheduler.Schedule(ref job, dependsOn)";
            if (managedOnly)
            {
                AppendAt(sb, 3, $"return {fallback};");
                AppendAt(sb, 2, "}");
                return;
            }
            string nativeAvailable = AppendIspcScope(sb, 3, facts.IsIspc);
            AppendAt(sb, 3, $"if (!{nativeAvailable}) return {fallback};");
            if (!facts.IsIspc) AppendAt(sb, 3, "using var __exports = NativeJobScheduler.EnterNativeExports();");
            AppendAt(sb, 3, "ApplyRegistrations();");
            string function = facts.IsFor
                ? BindingsNames.IndexAdapterGetter(jobStruct) + "()"
                : hasRange ? BindingsNames.BatchFuncPtr(jobStruct) : BindingsNames.JobFuncPtr(jobStruct);
            AppendAt(sb, 3, $"IntPtr execute = {function};");
            bool copiedContext = false;
            var (_, explicitOk, totalSize) = ComputeJobFieldMarshal(jobStruct);
            if (explicitOk)
            {
            AppendAt(sb, 3, $"int size = {BindingsNames.ContextSize(jobStruct)};");
                copiedContext = !facts.IsFor && totalSize <= MaxCopiedContextStackBytes;
                if (copiedContext)
                {
                    AppendAt(sb, 3, "nint* __dst = stackalloc nint[(size + sizeof(nint) - 1) / sizeof(nint)];");
                    AppendAt(sb, 3, "IntPtr nativePtr = (IntPtr)__dst;");
            AppendAt(sb, 3, $"{BindingsNames.WriteJobFields(jobStruct)}((byte*)__dst, ref job);");
                }
                else
                {
                    AppendAt(sb, 3, "IntPtr nativePtr = NativeJobScheduler.RentJobContext(size);");
                    AppendAt(sb, 3, "try");
                    AppendAt(sb, 3, "{");
            AppendAt(sb, 4, $"{BindingsNames.WriteJobFields(jobStruct)}((byte*)nativePtr, ref job);");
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
                AppendAt(sb, 3, $"int size = sizeof({jobTypeName});");
                AppendAt(sb, 3, "IntPtr nativePtr = NativeJobScheduler.RentJobContext(size);");
                AppendAt(sb, 3, "void* originalPtr = Unsafe.AsPointer(ref job);");
                AppendAt(sb, 3, "Unsafe.CopyBlockUnaligned((void*)nativePtr, originalPtr, (uint)size);");
                sb.AppendLine();
            }

            if (facts.IsFor)
            {
                if (copiedContext)
                {
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleForCopiedRaw(");
                    AppendAt(sb, 4, $"execute, nativePtr, size, arrayLength, dependsOn._nativeHandle);");
                }
                else
                {
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleForRaw(");
                    AppendAt(sb, 4, $"execute, nativePtr, NativeJobScheduler.PooledJobContextCleanupPtr, arrayLength, dependsOn._nativeHandle);");
                }
            }
            else if (hasRange)
            {
                string claimValue = facts.IsRange ? "claim" : "ClaimPolicy.Auto";
                if (copiedContext)
                {
                    AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleParallelForCopiedRaw(");
                    AppendAt(sb, 4, $"execute, nativePtr, size, arrayLength, actualBatchSize, dependsOn._nativeHandle, {claimValue}, {(indexed ? "true" : "false")});");
                }
                else
                {
                    string schedule = indexed ? "ScheduleParallelForRangeRaw" : "ScheduleParallelForBatchRaw";
                    string claimArg = facts.IsRange ? ", claim" : "";
                    AppendAt(sb, 3, $"NativeJobHandle nativeHandle = NativeJobScheduler.{schedule}(");
                    AppendAt(sb, 4, $"execute, nativePtr, NativeJobScheduler.PooledJobContextCleanupPtr, arrayLength, actualBatchSize, dependsOn._nativeHandle{claimArg});");
                }
            }
            else if (copiedContext)
            {
                AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleCopiedRaw(execute, nativePtr, size, dependsOn._nativeHandle);");
            }
            else
            {
                AppendAt(sb, 3, "NativeJobHandle nativeHandle = NativeJobScheduler.ScheduleRaw(execute, nativePtr, NativeJobScheduler.PooledJobContextCleanupPtr, dependsOn._nativeHandle);");
            }
            AppendAt(sb, 3, $"NativeJobScheduler.RegisterScheduledJob(nativeHandle, \"{jobStruct.Name}\");");
            AppendAt(sb, 3, "return new JobHandle(nativeHandle);");
            AppendAt(sb, 2, "}");
            sb.AppendLine();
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
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{BindingsNames.Token(jobStruct)}(ref job, query, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, $"public static JobHandle ScheduleWithWorkerCap(this {jobTypeName} job, QueryBuilder query, int workerCap, JobHandle dependsOn = default)");
                AppendAt(sb, 1, "{");
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCap_{BindingsNames.Token(jobStruct)}(ref job, query, workerCap, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, $"public static JobHandle ScheduleWithWorkerCapAndRangeSize(this {jobTypeName} job, QueryBuilder query, int workerCap, int rangeSize, JobHandle dependsOn = default)");
                AppendAt(sb, 1, "{");
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.ScheduleWithWorkerCapAndRangeSize_{BindingsNames.Token(jobStruct)}(ref job, query, workerCap, rangeSize, dependsOn);");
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
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{BindingsNames.Token(jobStruct)}(ref job, arrayLength, innerBatchCount, dependsOn{claimArgE});");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
            }
            else
            {
                // IJob: generate two overloads (no-arg and dependsOn) to beat existing Schedule<T>(this T job)
                AppendAt(sb, 1, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
                AppendAt(sb, 1, $"public static JobHandle Schedule(this {jobTypeName} job)");
                AppendAt(sb, 1, "{");
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{BindingsNames.Token(jobStruct)}(ref job, default);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
                AppendAt(sb, 1, "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]");
                AppendAt(sb, 1, $"public static JobHandle Schedule(this {jobTypeName} job, JobHandle dependsOn)");
                AppendAt(sb, 1, "{");
            AppendAt(sb, 2, $"return NativeTranspiler.Bindings.NativeExports.Schedule_{BindingsNames.Token(jobStruct)}(ref job, dependsOn);");
                AppendAt(sb, 1, "}");
                sb.AppendLine();
            }
        }

        private static void GenerateJobRunMethod(StringBuilder sb, INamedTypeSymbol jobStruct, JobFacts facts, bool managedOnly = false)
        {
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
            if (!isChunk)
            {
                string managedRun = CppJobGenerator.IsParallelForBatchJob(jobStruct)
                    ? "if (arrayLength > 0) ((EntJoy.JobSystem.IJobParallelForBatch)job).Execute(0, arrayLength);"
                    : $"EntJoy.JobSystem.JobExtensions.Run(job{(isParallelFor || isFor ? ", arrayLength" : "")});";
                if (managedOnly)
                {
                    AppendAt(sb, 2, managedRun);
                    AppendAt(sb, 1, "}");
                    return;
                }
                string nativeAvailable = AppendIspcScope(sb, 2, facts.IsIspc);
                AppendAt(sb, 2, $"if (!{nativeAvailable})");
                AppendAt(sb, 2, "{");
                AppendAt(sb, 3, managedRun);
                AppendAt(sb, 3, "return;");
                AppendAt(sb, 2, "}");
            }
            if (isChunk)
            {
                // ImmediateNative：主线程同步执行，零 worker 唤醒、无 handle 往返
            AppendAt(sb, 2, $"NativeTranspiler.Bindings.NativeExports.RunImmediate_{BindingsNames.Token(jobStruct)}(ref job, query);");
            }
            else if (isParallelFor || isFor)
            {
                // 与派发同一条缓存指针：`Run` 不再每次做一次字符串查找，
                // 换 DLL 后的代次刷新也与调度路径一致（同一份 `__NativeExportSlot`）。
                AppendAt(sb, 2, "unsafe");
                AppendAt(sb, 2, "{");
                if (!facts.IsIspc) AppendAt(sb, 3, "using var __exports = NativeJobScheduler.EnterNativeExports();");
                AppendAt(sb, 3, "NativeTranspiler.Bindings.NativeExports.ApplyRegistrations();");
                var (_, explicitOk, size) = ComputeJobFieldMarshal(jobStruct);
                const string exports = "NativeTranspiler.Bindings.NativeExports";
                string call = facts.UsesIspcMT
                ? $"{exports}.{BindingsNames.BatchFuncDelegate(jobStruct)}((IntPtr)jobPtr, 0, arrayLength);"
                    : $"NativeJobScheduler.RunNativeBatch({exports}.{BindingsNames.BatchFuncPtr(jobStruct)}, jobPtr, arrayLength);";
                if (explicitOk && size <= MaxCopiedContextStackBytes)
                {
            AppendAt(sb, 3, $"const int size = {exports}.{BindingsNames.ContextSize(jobStruct)};");
                    AppendAt(sb, 3, "nint* jobPtr = stackalloc nint[(size + sizeof(nint) - 1) / sizeof(nint)];");
            AppendAt(sb, 3, $"{exports}.{BindingsNames.WriteJobFields(jobStruct)}((byte*)jobPtr, ref job);");
                    AppendAt(sb, 3, call);
                }
                else if (explicitOk)
                {
            AppendAt(sb, 3, $"void* jobPtr = (void*)NativeJobScheduler.RentJobContext({exports}.{BindingsNames.ContextSize(jobStruct)});");
                    AppendAt(sb, 3, "try");
                    AppendAt(sb, 3, "{");
            AppendAt(sb, 4, $"{exports}.{BindingsNames.WriteJobFields(jobStruct)}((byte*)jobPtr, ref job);");
                    AppendAt(sb, 4, call);
                    AppendAt(sb, 3, "}");
                    AppendAt(sb, 3, "finally { ((delegate* unmanaged[Cdecl]<IntPtr, void>)NativeJobScheduler.PooledJobContextCleanupPtr)((IntPtr)jobPtr); }");
                }
                else
                {
                    AppendAt(sb, 3, $"{jobTypeName}* jobPtr = &job;");
                    AppendAt(sb, 3, call);
                }
                AppendAt(sb, 2, "}");
            }
            else
            {
                AppendAt(sb, 2, $"unsafe");
                AppendAt(sb, 2, $"{{");
                AppendAt(sb, 3, $"{jobTypeName}* jobPtr = &job;");
                AppendAt(sb, 3, $"{{");
                var args = BuildJobExecuteArgsForFixed(jobStruct);
            AppendAt(sb, 4, $"NativeTranspiler.Bindings.NativeExports.{BindingsNames.ExecuteMethod(jobStruct)}({string.Join(", ", args)});");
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
        private static void GenerateChunkDispatch(StringBuilder sb, INamedTypeSymbol jobStruct, JobFacts facts, bool managedOnly)
        {
            string jobName = BindingsNames.Token(jobStruct);
            string jobType = jobStruct.ToDisplayString();
            string queryParameters = $"ref {jobType} job, QueryBuilder query";
            const string optionalParameters = "JobHandle dependsOn = default, World world = null";
            string dispatch = $"ScheduleChunk_{jobName}";
            AppendAt(sb, 2, $"public static JobHandle Schedule_{jobName}({queryParameters}, {optionalParameters})");
            AppendAt(sb, 3, $"=> {dispatch}(ref job, query, 0, 0, dependsOn, world);");
            AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCap_{jobName}({queryParameters}, int workerCap, {optionalParameters})");
            AppendAt(sb, 3, $"=> {dispatch}(ref job, query, workerCap, 0, dependsOn, world);");
            AppendAt(sb, 2, $"public static JobHandle ScheduleWithWorkerCapAndRangeSize_{jobName}({queryParameters}, int workerCap, int rangeSize, {optionalParameters})");
            AppendAt(sb, 3, $"=> {dispatch}(ref job, query, workerCap, rangeSize, dependsOn, world);");
            sb.AppendLine();

            string extensions = jobStruct.ContainingNamespace.IsGlobalNamespace
                ? "global::JobExtensions"
                : $"global::{jobStruct.ContainingNamespace.ToDisplayString()}.JobExtensions";
            bool usesChunkRange = facts.UsesChunkRange;
            string function = usesChunkRange ? BindingsNames.ChunkRangeFuncPtr(jobStruct) : BindingsNames.ChunkEntityBatchFuncPtr(jobStruct);
            string requiredTypes = BindingsNames.RequiredComponentTypeIds(jobStruct);

            AppendAt(sb, 2, $"private static JobHandle {dispatch}({queryParameters}, int workerCap, int rangeSize, JobHandle dependsOn, World world)");
            AppendAt(sb, 2, "{");
            AppendChunkWorldCheck(sb);
            AppendAt(sb, 3, "JobScheduler.EnsureInitialized();");
            string scheduleFallback = facts.IsEntity
                ? $"{extensions}.ScheduleManaged(job, query, workerCap, rangeSize, world, dependsOn)"
                : "ChunkJobScheduler.ScheduleChunkWithWorkerCapAndRangeSize(ref job, world.EntityManager, query, workerCap, rangeSize, dependsOn, world: world)";
            if (managedOnly)
                AppendAt(sb, 3, $"return {scheduleFallback};");
            else
            {
                string nativeScheduleAvailable = AppendIspcScope(sb, 3, facts.IsIspc);
                AppendAt(sb, 3, $"if (!{nativeScheduleAvailable}) return {scheduleFallback};");
                if (!facts.IsIspc) AppendAt(sb, 3, "using var __exports = NativeJobScheduler.EnterNativeExports();");
                AppendAt(sb, 3, "ApplyRegistrations();");
                string schedule = usesChunkRange ? "ScheduleEntityRangeRawWithWorkerCapAndRangeSize"
                    : "ScheduleChunkEntityBatchRawWithWorkerCapAndRangeSize";
                AppendAt(sb, 3, $"return new JobHandle(ChunkJobScheduler.{schedule}(");
                AppendAt(sb, 4, $"ref job, world.EntityManager, query, {function}, {requiredTypes}, workerCap, rangeSize, dependsOn._nativeHandle, world));");
            }
            AppendAt(sb, 2, "}");
            sb.AppendLine();

            AppendAt(sb, 2, $"public static void RunImmediate_{jobName}({queryParameters}, World world = null)");
            AppendAt(sb, 2, "{");
            AppendChunkWorldCheck(sb);
            string runFallback = facts.IsEntity ? $"{extensions}.RunManaged" : "ChunkJobExtensions.Run";
            if (managedOnly)
            {
                AppendAt(sb, 3, $"{runFallback}(job, query, world);");
                AppendAt(sb, 2, "}");
                return;
            }
            string nativeAvailable = AppendIspcScope(sb, 3, facts.IsIspc);
            AppendAt(sb, 3, $"if (!{nativeAvailable})");
            AppendAt(sb, 3, "{");
            AppendAt(sb, 4, $"{runFallback}(job, query, world);");
            AppendAt(sb, 4, "return;");
            AppendAt(sb, 3, "}");
            if (!facts.IsIspc) AppendAt(sb, 3, "using var __exports = NativeJobScheduler.EnterNativeExports();");
            AppendAt(sb, 3, "ApplyRegistrations();");
            string run = usesChunkRange ? "RunChunkRangeImmediate" : "RunChunkImmediate";
            AppendAt(sb, 3, $"ChunkJobScheduler.{run}(ref job, world.EntityManager, query, {function}, {requiredTypes}, world);");
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }

        private static void AppendChunkWorldCheck(StringBuilder sb)
        {
            AppendAt(sb, 3, "world ??= World.DefaultWorld;");
            AppendAt(sb, 3, "if (world == null) throw new InvalidOperationException(\"No active World found.\");");
        }

        private static string AppendIspcScope(StringBuilder sb, int indent, bool isIspc)
        {
            if (!isIspc) return "NativeJobScheduler.CanUseTranspiledJobs";
            // 在固定的模块上检查 ISPC 可用性，避免检查与调用之间切换模块。
            AppendAt(sb, indent, "using var __exports = NativeJobScheduler.EnterNativeExports();");
            return "NativeJobScheduler.CanUseIspcJobs";
        }

    }
}
