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
    internal sealed partial class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        private const string JobAdapterSuffix = "_IJobEntityAdapter.g.cs";
        private static readonly DiagnosticDescriptor WritableRelationship = new(
            "EJ2021", "Relationship parameters must be read-only",
            "Relationship parameter '{0}' must be passed by value or in; use an ECB to change relationships",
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
            "Type '{0}' has multiple Execute overloads with component parameters; keep one component Execute signature or implement an explicit Execute contract",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        private static readonly DiagnosticDescriptor InvalidQueryAttribute = new(
            "EJ2025", "IJobEntity query filter attribute is invalid",
            "{0}",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        private static readonly DiagnosticDescriptor ManagedListRelationshipParameter = new(
            "EJ2026", "Managed list relationship cannot be an Execute column parameter",
            "Parameter '{0}' on IJobEntity '{1}' uses a managed list relationship; managed list relationships have no chunk column and cannot be Execute parameters. Use a business component or an explicit query.",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            // 唯一管线入口：先收集候选，再按固定诊断优先级处理；每个类型至多发射一个 HintName。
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
                    bool listedRelationshipError = false;
                    foreach (var parameter in job.Execute.Parameters)
                    {
                        if (!JobQueryFilters.IsManagedListRelationship(parameter.Type)) continue;
                        spc.ReportDiagnostic(Diagnostic.Create(ManagedListRelationshipParameter,
                            parameter.Locations.FirstOrDefault(), parameter.Name, job.JobType.Name));
                        listedRelationshipError = true;
                    }
                    if (listedRelationshipError) continue;
                    if (job.QueryFilters.Errors.Count > 0)
                    {
                        foreach (var error in job.QueryFilters.Errors)
                            spc.ReportDiagnostic(Diagnostic.Create(InvalidQueryAttribute, error.location, error.message));
                        continue;
                    }

                    bool reportedWrite = false;
                    foreach (var (name, location) in FindWritesToReadOnlyParameters(job.Execute))
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(WritesReadOnlyParameter, location, name));
                        reportedWrite = true;
                    }
                    if (reportedWrite) continue;

                    string source = Generate(job.JobType, job.Execute, job.SemanticModel, job.IsNativeTranspiled, job.IsEntityJob, job.DefensiveCopyParams, job.QueryFilters);
                    string hintName = $"{HintNames.Sanitize(job.JobType.ToDisplayString())}{JobAdapterSuffix}";
                    if (!seenHints.Add(hintName)) continue;
                    spc.AddSource(
                        hintName,
                        SourceText.From(source, Encoding.UTF8));
                }
            });
        }

        /// <summary>DOTS 式 IJobEntity 的 Entity 参数（按值传，非组件列）。</summary>
        private static bool IsEntityParam(IParameterSymbol p) =>
            p.Type.ToDisplayString() == Config.EntityFullName;

        private static bool IsRelationParam(IParameterSymbol parameter) =>
            parameter.Type.AllInterfaces.Any(type => type.ToDisplayString() == "EntJoy.ECS.IRelationComponent");
        private sealed class JobCandidate
        {
            public JobCandidate(INamedTypeSymbol jobType, IMethodSymbol execute, SemanticModel semanticModel, bool isNativeTranspiled, bool isEntityJob, bool[] defensiveCopyParams, bool ambiguousExecute, JobQueryFilters queryFilters)
            {
                JobType = jobType;
                Execute = execute;
                SemanticModel = semanticModel;
                IsNativeTranspiled = isNativeTranspiled;
                IsEntityJob = isEntityJob;
                DefensiveCopyParams = defensiveCopyParams;
                AmbiguousExecute = ambiguousExecute;
                QueryFilters = queryFilters;
            }

            public INamedTypeSymbol JobType { get; }
            public IMethodSymbol Execute { get; }
            public SemanticModel SemanticModel { get; }
            public bool IsNativeTranspiled { get; }
            public bool IsEntityJob { get; }
            public bool AmbiguousExecute { get; }
            public bool[] DefensiveCopyParams { get; }
            public JobQueryFilters QueryFilters { get; }
        }
    }
}
