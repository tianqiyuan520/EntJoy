#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>为 [ECSComponentLifecycle] partial 组件合成 Copy / Dispose / Snapshot 钩子。</summary>
    internal sealed partial class ComponentLifecycleSourceGenerator : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor EJ2031 = new(
            "EJ2031", "Lifecycle component must be a partial struct",
            "Type '{0}' marked with [ECSComponentLifecycle] must be a partial struct",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2032 = new(
            "EJ2032", "Lifecycle component declaration is unsupported",
            "Component '{0}' with [ECSComponentLifecycle] is unsupported: {1}",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2033 = new(
            "EJ2033", "Resource field must provide complete lifecycle hooks",
            "Resource field '{0}' of '{1}' must implement IDisposable, ICopyable<{0}> and IComponentSnapshot<{0}>",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2034 = new(
            "EJ2034", "Lifecycle field cannot be generated",
            "Field '{0}' of '{1}' must be a writable, non-pointer field without a fixed buffer for generated lifecycle hooks",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2035 = new(
            "EJ2035", "Lifecycle hooks are already implemented directly",
            "Component '{0}' implements lifecycle interfaces directly; remove [ECSComponentLifecycle] or its manual hooks",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var provider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => node is TypeDeclarationSyntax s &&
                        (s is StructDeclarationSyntax || s is RecordDeclarationSyntax) &&
                        s.AttributeLists.Count > 0,
                    transform: static (ctx, ct) => Transform(ctx, ct))
                .Where(static result => result is not null)
                .Collect();

            context.RegisterSourceOutput(provider, static (spc, results) =>
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (LifecycleResult? result in results)
                {
                    if (result is null || !seen.Add(result.HintName)) continue;
                    foreach (Diagnostic diagnostic in result.Diagnostics) spc.ReportDiagnostic(diagnostic);
                    if (result.Source is not null) spc.AddSource(result.HintName, SourceText.From(result.Source, Encoding.UTF8));
                }
            });
        }

        private sealed class LifecycleResult
        {
            public readonly string HintName;
            public readonly List<Diagnostic> Diagnostics = new();
            public string? Source;

            public LifecycleResult(string hintName) => HintName = hintName;
        }

        private readonly struct LifecycleField
        {
            public readonly string Name;
            public readonly bool Resource;

            public LifecycleField(string name, bool resource)
            {
                Name = name;
                Resource = resource;
            }
        }
    }
}
