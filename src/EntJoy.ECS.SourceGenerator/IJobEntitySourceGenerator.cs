#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using EntJoy.Analyzer;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>
    /// IJobEntity → IJobChunk 适配器生成器（由总入口 <see cref="ECSSourceGenerator"/> 调度加载，不直接注册）。
    /// </summary>
    internal sealed class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        private const string JobAdapterSuffix = "_IJobEntityAdapter.g.cs";
        private static readonly DiagnosticDescriptor WritableRelationship = new(
            "EJ2021", "Relationship parameters must be read-only",
            "Relationship parameter '{0}' must be passed by value or in; use an ECB to change relationships.",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        private static readonly DiagnosticDescriptor GenericJobEntity = new(
            "EJ2023", "IJobEntity must not be generic",
            "Type '{0}' implements IJobEntity but has type parameters; the generated adapter cannot reference an open type. Make it non-generic or close it at the call site.",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        private static readonly DiagnosticDescriptor WritesReadOnlyParameter = new(
            "EJ2022", "Read-only parameters must not be written",
            "Parameter '{0}' is read-only (in / ref readonly); writing it inside Execute would mutate a column through a read-only path. Use a writable parameter or an EntityCommandBuffer.",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        private static readonly DiagnosticDescriptor AmbiguousExecute = new(
            "EJ2024", "IJobEntity Execute overload is ambiguous",
            "Type '{0}' has multiple Execute overloads with component parameters; keep one component Execute signature or implement an explicit Execute contract.",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var jobProvider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => IsCandidate(node),
                    transform: static (ctx, ct) => GetJob(ctx, ct))
                .Where(static j => j != null);

            var collected = jobProvider.Collect();

            context.RegisterSourceOutput(collected, static (spc, jobs) =>
            {
                var seenJobs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                var seenHints = new HashSet<string>(StringComparer.Ordinal);
                foreach (var job in jobs)
                {
                    if (job is null || !seenJobs.Add(job.JobType)) continue;

                    var writableRelations = job.Execute.Parameters.Where(p => IsRelationParam(p)
                        && (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out)).ToArray();
                    if (writableRelations.Length > 0)
                    {
                        foreach (var parameter in writableRelations)
                            spc.ReportDiagnostic(Diagnostic.Create(WritableRelationship, parameter.Locations.FirstOrDefault(), parameter.Name));
                        continue;
                    }
                    if (job.JobType.TypeParameters.Length > 0)
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(GenericJobEntity,
                            job.JobType.Locations.FirstOrDefault(), job.JobType.Name));
                        continue;
                    }
                    if (job.AmbiguousExecute)
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(AmbiguousExecute,
                            job.JobType.Locations.FirstOrDefault(), job.JobType.Name));
                        continue;
                    }

                    bool reportedWrite = false;
                    foreach (var (name, location) in FindWritesToReadOnlyParameters(job.Execute))
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(WritesReadOnlyParameter, location, name));
                        reportedWrite = true;
                    }
                    if (reportedWrite) continue;

                    string source = Generate(job.JobType, job.Execute, job.SemanticModel, job.IsNativeTranspiled, job.IsEntityJob, job.DefensiveCopyParams);
                    string hintName = $"{HintNames.Sanitize(job.JobType.ToDisplayString())}{JobAdapterSuffix}";
                    if (!seenHints.Add(hintName)) continue;
                    spc.AddSource(
                        hintName,
                        SourceText.From(source, Encoding.UTF8));
                }
            });
        }

        /// <summary>
        /// 找出对只读参数（in / ref readonly）的写入。生成器把它们绑定成可写 ref，
        /// 因此 `p.Field = x` 在 C# 层面本应编译失败却会通过，并绕过可写列检查。
        /// 取赋值/自增/ref 实参目标表达式最左侧的标识符判断归属。
        /// </summary>
        private static IEnumerable<(string name, Location location)> FindWritesToReadOnlyParameters(IMethodSymbol execute)
        {
            var readOnly = new HashSet<string>(
                execute.Parameters
                    .Where(p => p.RefKind == RefKind.In || p.RefKind == RefKind.RefReadOnlyParameter)
                    .Select(p => p.Name));
            if (readOnly.Count == 0) yield break;

            foreach (var reference in execute.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is not MethodDeclarationSyntax method) continue;
                var nodes = method.Body?.DescendantNodes() ?? method.ExpressionBody?.DescendantNodes();
                if (nodes == null) continue;

                foreach (var node in nodes)
                {
                    ExpressionSyntax? target = node switch
                    {
                        AssignmentExpressionSyntax a => a.Left,
                        PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand,
                        PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand,
                        ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => arg.Expression,
                        _ => null,
                    };
                    if (target == null) continue;

                    IdentifierNameSyntax? root = LeftmostIdentifier(target);
                    if (root != null && readOnly.Contains(root.Identifier.Text))
                        yield return (root.Identifier.Text, root.GetLocation());
                }
            }
        }

        private static IdentifierNameSyntax? LeftmostIdentifier(ExpressionSyntax expression)
        {
            ExpressionSyntax current = expression;
            while (true)
            {
                switch (current)
                {
                    case IdentifierNameSyntax id:
                        return id;
                    case MemberAccessExpressionSyntax m:
                        current = m.Expression;
                        break;
                    case ElementAccessExpressionSyntax e:
                        current = e.Expression;
                        break;
                    case ParenthesizedExpressionSyntax p:
                        current = p.Expression;
                        break;
                    default:
                        return null;
                }
            }
        }

        private static bool IsCandidate(SyntaxNode node)
        {
            return node is TypeDeclarationSyntax s &&
                   (s is StructDeclarationSyntax || s is RecordDeclarationSyntax) &&
                   s.BaseList != null;
        }

        private static JobCandidate? GetJob(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax candidate)
                return null;

            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(candidate, ct) is not INamedTypeSymbol jobType)
                return null;
            if (jobType.TypeKind != TypeKind.Struct) return null;

            bool isEntity = jobType.AllInterfaces.Any(i => i.ToDisplayString() == Config.IJobEntityFullName);
            bool isChunk = jobType.AllInterfaces.Any(i => i.ToDisplayString() == Config.IJobChunkFullName);
            if (!isEntity && !isChunk)
                return null;

            // [NativeTranspile] 的 Job 路由到原生路径（NativeExports.Schedule_* / RunImmediate_*）
            // 非 [NativeTranspile] 的 IJobEntity 走托管路径（IJobChunk 适配器）；
            // 非 [NativeTranspile] 的 IJobChunk 无需生成（ChunkJobExtensions 直接可用）。
            var nativeTranspileAttr = jobType.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == Config.NativeTranspileAttributeFullName);
            bool isNativeTranspiled = nativeTranspileAttr != null;
            if (isChunk && !isNativeTranspiled)
                return null;

            var selection = ExecuteMethodSelector.Select(jobType, Config.Execute);
            var execute = selection.Method;
            if (execute == null || execute.Parameters.Length == 0)
                return null;

            var executeTree = execute.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree;
            if (executeTree != null && executeTree != model.SyntaxTree)
                model = model.Compilation.GetSemanticModel(executeTree);
            return new JobCandidate(jobType, execute, model, isNativeTranspiled, isEntity,
                AnalyzeDefensiveCopies(model, execute, ct), selection.Ambiguous);
        }

        /// <summary>
        /// 标记需要保留 <c>in</c> 参数防御性副本语义的参数下标：body 经只读参数调用非 readonly
        /// 成员（方法、属性、索引器）时，逐实体必须经 <c>ref readonly</c> 局部访问，副本才由编译器产生。
        /// 纯字段读取不产生副本，不受影响。
        /// </summary>
        private static bool[] AnalyzeDefensiveCopies(SemanticModel model, IMethodSymbol execute, CancellationToken ct)
        {
            var flags = new bool[execute.Parameters.Length];
            if (execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is not MethodDeclarationSyntax method)
                return flags;
            var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body == null) return flags;

            var readonlyParams = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter) || parameter.RefKind == RefKind.None || parameter.RefKind == RefKind.Ref)
                    continue;
                readonlyParams[parameter] = i;
            }
            if (readonlyParams.Count == 0) return flags;

            foreach (var node in body.DescendantNodes())
            {
                ISymbol? member;
                IParameterSymbol? receiver;
                switch (node)
                {
                    case MemberAccessExpressionSyntax access:
                        member = model.GetSymbolInfo(access, ct).Symbol;
                        receiver = ResolveRootParameter(model, access.Expression, ct);
                        break;
                    case ElementAccessExpressionSyntax element:
                        member = model.GetSymbolInfo(element, ct).Symbol;
                        receiver = ResolveRootParameter(model, element.Expression, ct);
                        break;
                    default:
                        continue;
                }
                if (receiver == null || !readonlyParams.TryGetValue(receiver, out int index)) continue;
                bool mutating = member switch
                {
                    IMethodSymbol m => !m.IsReadOnly,
                    IPropertySymbol p => !p.IsReadOnly,
                    _ => false,
                };
                if (mutating) flags[index] = true;
            }
            return flags;
        }

        /// <summary>沿 <c>a.b[c]</c> 链回溯到最内层标识符，返回其参数符号。</summary>
        private static IParameterSymbol? ResolveRootParameter(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
        {
            while (true)
            {
                switch (expression)
                {
                    case IdentifierNameSyntax:
                        return model.GetSymbolInfo(expression, ct).Symbol as IParameterSymbol;
                    case MemberAccessExpressionSyntax access:
                        expression = access.Expression;
                        break;
                    case ElementAccessExpressionSyntax element:
                        expression = element.Expression;
                        break;
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        break;
                    default:
                        return null;
                }
            }
        }

        private static string Generate(INamedTypeSymbol jobType, IMethodSymbol execute, SemanticModel semanticModel, bool isNativeTranspiled, bool isEntityJob, bool[] defensiveCopyParams)
        {
            // 表达式体 Execute 不被转译（NT034 由转译器报出）：此时原生绑定不会生成，
            // 这里按无内核算，避免引用未生成的 NativeExports 成员而连带报错。
            bool markedForTranspilation = isNativeTranspiled;
            isNativeTranspiled &= execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax md && md.ExpressionBody == null;
            if (!isEntityJob && !isNativeTranspiled) return string.Empty;
            string jobFullName = jobType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string jobToken = JobIdentifier.Token(jobType);
            string adapterName = $"__EntJoy_IJobEntityAdapter_{HintNames.Sanitize(jobType.ToDisplayString())}";
            string namespaceName = jobType.ContainingNamespace?.IsGlobalNamespace == false
                ? jobType.ContainingNamespace.ToDisplayString()
                : string.Empty;
            var entityParams = execute.Parameters.Where(p => IsEntityParam(p)).ToList();
            string prefix = CreateSyntheticPrefix(execute);
            // 列基址在 Chunk 级取一次，循环内只做索引偏移：逐实体重读 Span 基址会多出两次加载。
            // 只读列在边界处转成可写 ref：方法形参用 ref 传递是热路径性能的必要条件。
            var componentDeclsSb = new StringBuilder();
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter)) continue;
                string type = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                bool readOnly = IsRelationParam(parameter)
                    || parameter.RefKind == RefKind.None
                    || parameter.RefKind == RefKind.In
                    || parameter.RefKind == RefKind.RefReadOnlyParameter;
                string method = readOnly ? "GetComponentReadOnlyDataSpan" : "GetComponentDataSpan";
                string spanName = $"{prefix}Span{i}";
                componentDeclsSb.AppendLine($"            var {spanName} = {prefix}Chunk.{method}<{type}>();");
                componentDeclsSb.AppendLine(readOnly
                    ? $"            ref {type} {prefix}Base{i} = ref Unsafe.AsRef(in MemoryMarshal.GetReference({spanName}));"
                    : $"            ref {type} {prefix}Base{i} = ref MemoryMarshal.GetReference({spanName});");
            }
            // 写列在块级置位：与原生 adapter 的 changedColumnMask 语义一致（整块一次 OR）。
            var writableDeclsSb = new StringBuilder();
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter)) continue;
                bool readOnly = IsRelationParam(parameter)
                    || parameter.RefKind == RefKind.None
                    || parameter.RefKind == RefKind.In
                    || parameter.RefKind == RefKind.RefReadOnlyParameter;
                if (readOnly) continue;
                string writableType = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                writableDeclsSb.AppendLine($"        {prefix}Chunk.MarkColumnChanged<{writableType}>();");
            }
            string writableDecls = writableDeclsSb.ToString().TrimEnd('\r', '\n');
            string componentDecls = componentDeclsSb.ToString().TrimEnd('\r', '\n');
            string inlinedBody = BuildInlinedBody(jobType, execute, semanticModel, jobFullName, "Job", defensiveCopyParams, prefix);

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("using System;");
            sb.AppendLine("using EntJoy.ECS;");
            sb.AppendLine("using EntJoy.ECS.JobSystem;");
            sb.AppendLine("using EntJoy.JobSystem;");
            sb.AppendLine("using System.Runtime.CompilerServices;");
            sb.AppendLine("using System.Runtime.InteropServices;");
            sb.AppendLine();
            if (!string.IsNullOrEmpty(namespaceName))
            {
                sb.AppendLine($"namespace {namespaceName}");
                sb.AppendLine("{");
            }
            sb.AppendLine("public static partial class JobExtensions");
            sb.AppendLine("{");
            if (isNativeTranspiled)
            {
                const string exports = "NativeTranspiler.Bindings.NativeExports";
                sb.AppendLine($"    public static JobHandle Schedule(this {jobFullName} job, QueryBuilder query, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine($"        => {exports}.Schedule_{jobToken}(ref job, query, dependsOn, world);");
                sb.AppendLine();
                sb.AppendLine($"    public static JobHandle ScheduleWithWorkerCap(this {jobFullName} job, QueryBuilder query, int workerCap, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine($"        => {exports}.ScheduleWithWorkerCap_{jobToken}(ref job, query, workerCap, dependsOn, world);");
                sb.AppendLine();
                sb.AppendLine($"    public static JobHandle ScheduleWithWorkerCapAndRangeSize(this {jobFullName} job, QueryBuilder query, int workerCap, int rangeSize, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine($"        => {exports}.ScheduleWithWorkerCapAndRangeSize_{jobToken}(ref job, query, workerCap, rangeSize, dependsOn, world);");
                sb.AppendLine();
                sb.AppendLine($"    public static void Run(this {jobFullName} job, QueryBuilder query, World world = null)");
                sb.AppendLine($"        => {exports}.RunImmediate_{jobToken}(ref job, query, world);");
                if (isEntityJob)
                {
                    sb.AppendLine();
                    sb.AppendLine($"    public static JobHandle ScheduleManaged(this {jobFullName} job, QueryBuilder query, World world = null, JobHandle dependsOn = default)");
                    sb.AppendLine($"        => ChunkJobExtensions.Schedule(new {adapterName} {{ Job = job }}, query, world, dependsOn);");
                }
            }
            else
            {
                // 非 [NativeTranspile]：生成 IJobChunk 适配器 + 托管路径（world 默认 DefaultWorld）
                sb.AppendLine($"    public static JobHandle Schedule(this {jobFullName} job, QueryBuilder query, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine("    {");
                sb.AppendLine($"        return ChunkJobExtensions.Schedule(new {adapterName} {{ Job = job }}, query, world, dependsOn);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public static JobHandle ScheduleWithWorkerCap(this {jobFullName} job, QueryBuilder query, int workerCap, World world = null, JobHandle dependsOn = default)");
                sb.AppendLine("    {");
                sb.AppendLine($"        return ChunkJobExtensions.ScheduleWithWorkerCap(new {adapterName} {{ Job = job }}, query, workerCap, world, dependsOn);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    public static void Run(this {jobFullName} job, QueryBuilder query, World world = null)");
                sb.AppendLine("    {");
                sb.AppendLine($"        ChunkJobExtensions.Run(new {adapterName} {{ Job = job }}, query, world);");
                sb.AppendLine("    }");
            }
            if (isEntityJob && markedForTranspilation)
            {
                sb.AppendLine();
                sb.AppendLine($"    internal static JobHandle ScheduleManaged({jobFullName} job, QueryBuilder query, int workerCap, int rangeSize, World world, JobHandle dependsOn)");
                sb.AppendLine("    {");
                sb.AppendLine($"        var adapter = new {adapterName} {{ Job = job }};");
                sb.AppendLine("        return ChunkJobScheduler.ScheduleChunkWithWorkerCapAndRangeSize(ref adapter, world.EntityManager, query, workerCap, rangeSize, dependsOn, world: world);");
                sb.AppendLine("    }");
                sb.AppendLine();
                sb.AppendLine($"    internal static void RunManaged({jobFullName} job, QueryBuilder query, World world)");
                sb.AppendLine($"        => ChunkJobExtensions.Run(new {adapterName} {{ Job = job }}, query, world);");
            }
            sb.AppendLine("}");
            sb.AppendLine();

            // 适配器只对 IJobEntity 成立（IJobChunk 结构体自身就是执行体）；与是否转译无关。
            // 适配器遍历命中区间，作业体只生成一次。
            if (isEntityJob)
            {
                sb.AppendLine($"internal unsafe struct {adapterName} : IJobChunk");
                sb.AppendLine("{");
                sb.AppendLine($"    public {jobFullName} Job;");
                sb.AppendLine();
                sb.AppendLine($"    public void Execute(ArchetypeChunk {prefix}Chunk, in ChunkEnabledMask {prefix}EnabledMask)");
                sb.AppendLine("    {");
                sb.AppendLine(componentDecls);
                if (!string.IsNullOrEmpty(writableDecls))
                    sb.AppendLine(writableDecls);
                if (entityParams.Count != 0)
                {
                    sb.AppendLine($"        var {prefix}Entities = {prefix}Chunk.GetEntitySpan();");
                    sb.AppendLine($"        ref Entity {prefix}EntityBase = ref MemoryMarshal.GetReference({prefix}Entities);");
                }
                sb.AppendLine($"        int {prefix}Next = 0;");
                sb.AppendLine($"        while ({prefix}EnabledMask.TryGetNextRange(ref {prefix}Next, out int {prefix}First, out int {prefix}End))");
                sb.AppendLine("        {");
                sb.AppendLine($"            for (int {prefix}Idx = {prefix}First; {prefix}Idx < {prefix}End; {prefix}Idx++)");
                sb.AppendLine("            {");
                if (!string.IsNullOrEmpty(inlinedBody))
                    sb.Append(inlinedBody);
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }
            if (!string.IsNullOrEmpty(namespaceName))
            {
                sb.AppendLine("}");
            }
            return sb.ToString();
        }

        private static string BuildInlinedBody(INamedTypeSymbol jobType, IMethodSymbol execute, SemanticModel semanticModel,
            string jobTypeName, string jobRefName, bool[] defensiveCopyParams, string prefix)
        {
            // 取 Execute 方法体，执行"managed 源码级内联"：
            //   形参 p/v (in/ref 组件)  ->  __c{i}[__idx]
            //   Job 自定义字段 (DeltaTime) -> <jobRefName>.DeltaTime（内联后字段在适配器的 Job 字段里）
            //   this -> <jobRefName>；void return; -> 当前实体循环的末尾
            if (execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax ms)
                return "";
            var body = ms.Body ?? (ms.ExpressionBody != null
                ? SyntaxFactory.Block(ms.ExpressionBody.Expression is ThrowExpressionSyntax thrown
                    ? (StatementSyntax)SyntaxFactory.ThrowStatement(thrown.Expression)
                    : SyntaxFactory.ExpressionStatement(ms.ExpressionBody.Expression))
                : null);
            if (body == null) return "";

            // 表达式体 Execute 的语句是合成的，没有源位置：退回箭头表达式自身的行。
            var fallbackSpan = ms.ExpressionBody != null
                ? ms.ExpressionBody.GetLocation().GetLineSpan()
                : default;
            var paramMap = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter))
                    paramMap[parameter] = $"{prefix}Entity{i}";
                else
                    paramMap[parameter] = parameter.RefKind == RefKind.None
                        ? $"{prefix}Value{i}"
                        : defensiveCopyParams[i] ? $"{prefix}Ref{i}" : $"{prefix}Local{i}";
            }

            var endLabel = CreateEntityEndLabel(body, prefix);
            var rewriter = new InlineBodyRewriter(semanticModel, paramMap, jobType, jobTypeName, jobRefName, endLabel);
            // 对表达式体先改写原树节点，再包装语句，确保语义查询仍关联源语法树。
            var rewritten = ms.Body != null
                ? (BlockSyntax)rewriter.Visit(ms.Body)!
                : SyntaxFactory.Block(ms.ExpressionBody!.Expression is ThrowExpressionSyntax thrownExpression
                    ? (StatementSyntax)SyntaxFactory.ThrowStatement((ExpressionSyntax)rewriter.Visit(thrownExpression.Expression)!)
                    : SyntaxFactory.ExpressionStatement((ExpressionSyntax)rewriter.Visit(ms.ExpressionBody.Expression)!));

            var sb = new StringBuilder();
            const string indent = "                ";
            // 每个形参在循环内取一次 ref 局部，body 里按名字引用：
            //   与"每处使用都写 Unsafe.Add(ref __ejBase{i}, __idx)"生成的机器码一致（实测 p50 相同），
            //   但生成物更短，也不再把 body 的每个标识符替换成一个复合表达式。
            // 需要防御性副本语义的只读参数用 ref readonly 局部。
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter))
                    sb.Append(indent).AppendLine($"var {prefix}Entity{i} = Unsafe.Add(ref {prefix}EntityBase, {prefix}Idx);");
                else if (defensiveCopyParams[i])
                    sb.Append(indent).AppendLine($"ref readonly {parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {prefix}Ref{i} = ref Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
                else if (parameter.RefKind != RefKind.None)
                    sb.Append(indent).AppendLine($"ref {parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {prefix}Local{i} = ref Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
            }
            for (int i = 0; i < execute.Parameters.Length; i++)
                if (!IsEntityParam(execute.Parameters[i]) && execute.Parameters[i].RefKind == RefKind.None)
                    sb.Append(indent).AppendLine($"var {prefix}Value{i} = Unsafe.Add(ref {prefix}Base{i}, {prefix}Idx);");
            bool mapped = false;
            // 保留用户方法体的作用域，提前退出时也会离开 using 声明的资源作用域。
            sb.Append(indent).AppendLine("{");
            // 位置取自改写前的原始语句：改写会生成合成节点，合成节点不带源位置。
            var originalStatements = body.Statements;
            for (int si = 0; si < rewritten.Statements.Count; si++)
            {
                var stmt = rewritten.Statements[si];
                // 映射回用户的 Execute 语句行：内联后断点与异常栈仍指向用户代码。
                var span = si < originalStatements.Count ? originalStatements[si].GetLocation().GetLineSpan() : default;
                if (string.IsNullOrEmpty(span.Path) && !string.IsNullOrEmpty(fallbackSpan.Path)) span = fallbackSpan;
                string userPath = span.Path;
                int userLine = span.StartLinePosition.Line + 1;
                if (!string.IsNullOrEmpty(userPath) && userLine > 0)
                {
                    sb.Append(indent).AppendLine($"#line {userLine} \"{userPath}\"");
                    mapped = true;
                }
                var text = stmt.NormalizeWhitespace().ToFullString();
                foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
                    sb.Append(indent).AppendLine(line);
            }
            sb.Append(indent).AppendLine("}");
            if (rewriter.HasEntityReturn)
                sb.Append(indent).Append(endLabel).AppendLine(":;");
            if (mapped)
            {
                sb.Append(indent).AppendLine("#line default");
                sb.Append(indent).AppendLine("#line hidden");
            }
            return sb.ToString();
        }

        private sealed class InlineBodyRewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _semanticModel;
            private readonly Dictionary<ISymbol, string> _paramMap;
            private readonly INamedTypeSymbol _jobType;
            private readonly string _jobTypeName;
            private readonly string _jobRefName;
            private readonly string _endLabel;
            private int _nestedCallableDepth;

            public bool HasEntityReturn { get; private set; }

            public InlineBodyRewriter(SemanticModel semanticModel, Dictionary<ISymbol, string> paramMap,
                INamedTypeSymbol jobType, string jobTypeName, string jobRefName, string endLabel)
            {
                _semanticModel = semanticModel;
                _paramMap = paramMap;
                _jobType = jobType;
                _jobTypeName = jobTypeName;
                _jobRefName = jobRefName;
                _endLabel = endLabel;
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                // 跳过成员访问/绑定/命名实参的"名称"侧，避免把 .Value / 具名实参 误替换
                if (node.Parent is MemberAccessExpressionSyntax mem && ReferenceEquals(mem.Name, node)) return node;
                if (node.Parent is MemberBindingExpressionSyntax) return node;
                if (node.Parent is NameColonSyntax) return node;
                if (node.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, node)
                    && assignment.Parent is InitializerExpressionSyntax initializer
                    && (initializer.IsKind(SyntaxKind.ObjectInitializerExpression)
                        || initializer.IsKind(SyntaxKind.WithInitializerExpression)))
                    return node;
                var symbol = _semanticModel.GetSymbolInfo(node).Symbol;
                if (symbol != null && _paramMap.TryGetValue(symbol, out var repl))
                    return SyntaxFactory.ParseExpression(repl).WithTriviaFrom(node);

                if (symbol is (IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol or INamedTypeSymbol)
                    && symbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction }
                    && SymbolEqualityComparer.Default.Equals(
                        symbol is ITypeSymbol typeSymbol ? typeSymbol.ContainingType : symbol.ContainingType, _jobType))
                {
                    string owner = symbol.IsStatic || symbol is ITypeSymbol ? _jobTypeName : _jobRefName;
                    return SyntaxFactory.ParseExpression(owner + ".@" + symbol.Name).WithTriviaFrom(node);
                }

                return node;
            }

            public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
            {
                if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }
                    && node.ArgumentList.Arguments.Count == 1
                    && node.ArgumentList.Arguments[0].NameColon == null
                    && _semanticModel.GetSymbolInfo(node.ArgumentList.Arguments[0].Expression).Symbol is { } symbol
                    && _paramMap.ContainsKey(symbol))
                    return SyntaxFactory.LiteralExpression(
                        SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(symbol.Name)).WithTriviaFrom(node);
                return base.VisitInvocationExpression(node);
            }

            public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node) =>
                SyntaxFactory.ParseExpression(_jobRefName).WithTriviaFrom(node);

            public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
            {
                if (_nestedCallableDepth != 0)
                    return base.VisitReturnStatement(node);
                if (node.Expression == null)
                {
                    HasEntityReturn = true;
                    return SyntaxFactory.GotoStatement(SyntaxKind.GotoStatement, SyntaxFactory.IdentifierName(_endLabel)).WithTriviaFrom(node);
                }
                return node;
            }

            /// <summary>
            /// lambda / 局部函数参数在其体内遮蔽同名 Execute 参数（C# 作用域规则）：
            /// 语义模型会区分其符号与 Execute 参数，此处只需保留 callable 深度来识别 return。
            /// </summary>
            public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitSimpleLambdaExpression(node));

            public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitParenthesizedLambdaExpression(node));

            public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) =>
                VisitNestedCallable(() => base.VisitLocalFunctionStatement(node));

            public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) =>
                VisitNestedCallable(() => base.VisitAnonymousMethodExpression(node));

            private SyntaxNode? VisitNestedCallable(Func<SyntaxNode?> visit)
            {
                _nestedCallableDepth++;
                try { return visit(); }
                finally { _nestedCallableDepth--; }
            }

        }

        private static string CreateEntityEndLabel(BlockSyntax body, string prefix)
        {
            var identifiers = new HashSet<string>(body.DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText));
            string label = prefix + "EntityEnd";
            for (int suffix = 1; identifiers.Contains(label); suffix++)
                label = prefix + "EntityEnd" + suffix;
            return label;
        }

        private static string CreateSyntheticPrefix(IMethodSymbol execute)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax syntax)
                foreach (var token in syntax.DescendantTokens())
                    if (token.IsKind(SyntaxKind.IdentifierToken))
                        used.Add(token.ValueText);
            string prefix = "__ej";
            while (used.Any(name => name.StartsWith(prefix, StringComparison.Ordinal)))
                prefix += "_";
            return prefix;
        }

        /// <summary>DOTS 式 IJobEntity 的 Entity 参数（按值传，非组件列）。</summary>
        private static bool IsEntityParam(IParameterSymbol p) =>
            p.Type.ToDisplayString() == Config.EntityFullName;

        private static bool IsRelationParam(IParameterSymbol parameter) =>
            parameter.Type.AllInterfaces.Any(type => type.ToDisplayString() == "EntJoy.ECS.IRelationComponent");
        private sealed class JobCandidate
        {
            public JobCandidate(INamedTypeSymbol jobType, IMethodSymbol execute, SemanticModel semanticModel, bool isNativeTranspiled, bool isEntityJob, bool[] defensiveCopyParams, bool ambiguousExecute)
            {
                JobType = jobType;
                Execute = execute;
                SemanticModel = semanticModel;
                IsNativeTranspiled = isNativeTranspiled;
                IsEntityJob = isEntityJob;
                DefensiveCopyParams = defensiveCopyParams;
                AmbiguousExecute = ambiguousExecute;
            }

            public INamedTypeSymbol JobType { get; }
            public IMethodSymbol Execute { get; }
            public SemanticModel SemanticModel { get; }
            public bool IsNativeTranspiled { get; }
            public bool IsEntityJob { get; }
            public bool AmbiguousExecute { get; }
            public bool[] DefensiveCopyParams { get; }
        }
    }
}
