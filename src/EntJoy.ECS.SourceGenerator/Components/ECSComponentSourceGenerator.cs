#nullable enable
using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>
    /// [ECSComponent] partial struct → 补齐 IComponentData 接口的生成器。
    /// 用户声明 <c>[ECSComponent] public partial struct Position { ... }</c>，
    /// 本生成器输出 <c>public partial struct Position : IComponentData { }</c>，
    /// 使所有要求 IComponentData 约束的 API（Set/GetComponent/DCB.AddComponent）可用。
    /// </summary>
    internal sealed partial class ECSComponentSourceGenerator : IIncrementalGenerator
    {
        private const string Suffix = "_ECSComponent.g.cs";

        private static readonly DiagnosticDescriptor EJ2001 = new(
            "EJ2001", "ECS component must be a partial struct",
            "Type '{0}' marked with [ECSComponent] must be a partial struct (add the 'partial' keyword)",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2002 = new(
            "EJ2002", "ECS component must be blittable",
            "Component '{0}' contains managed reference field '{1}'; ECS components must be blittable (no reference type fields)",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2003 = new(
            "EJ2003", "ECS component cannot be generic",
            "[ECSComponent] cannot be applied to generic struct '{0}'",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2004 = new(
            "EJ2004", "ECS component cannot be nested",
            "Component '{0}' cannot be a nested type; declare it at namespace scope",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var provider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => IsCandidate(node),
                    transform: static (ctx, ct) => Transform(ctx, ct));
            var collected = provider.Where(static r => r is not null).Collect();

            context.RegisterSourceOutput(collected, static (spc, results) =>
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var result in results)
                {
                    if (result is null) continue;
                    foreach (var d in result.Diagnostics)
                        spc.ReportDiagnostic(d);
                    if (result.Source is not null && result.HintName is not null && seen.Add(result.HintName))
                        spc.AddSource(result.HintName, SourceText.From(result.Source, Encoding.UTF8));
                }
            });
        }
    }
}
