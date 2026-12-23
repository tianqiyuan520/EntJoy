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
    /// Reactive System 生成器：扫描带 [Reactive(ObserverEvents)] 的 struct，
    /// 从静态 Execute(in ReadOnlySpan&lt;Entity&gt;, in ReadOnlySpan&lt;TComponent&gt;) 推导组件类型，
    /// 生成 <c>ReactiveSystemRegistry.RegisterAll(World)</c> 自动注册 Observer 订阅，
    /// 消除手写 world.AddObserver&lt;T&gt;(...) 样板。
    /// </summary>
    internal sealed partial class ReactiveSystemSourceGenerator : IIncrementalGenerator
    {
        private const string OutputHintName = "ReactiveSystemRegistry.g.cs";

        private static readonly DiagnosticDescriptor EJ2011 = new(
            "EJ2011", "Reactive handler must define a static Execute method",
            "Type '{0}' marked with [Reactive] must define a static Execute method",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2012 = new(
            "EJ2012", "Reactive Execute must have the signature (in ReadOnlySpan<Entity>, in ReadOnlySpan<TComponent>)",
            "Type '{0}' Execute must have the signature 'static void Execute(in ReadOnlySpan<Entity>, in ReadOnlySpan<TComponent>)'",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2013 = new(
            "EJ2013", "Reactive handler must be accessible",
            "Type '{0}' and its Execute method must be accessible from the generated registry",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ2014 = new(
            "EJ2014", "Reactive ObserverEvents value is invalid",
            "Type '{0}' uses unsupported ObserverEvents value '{1}'",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var provider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => IsCandidate(node),
                    transform: static (ctx, ct) => Transform(ctx, ct))
                .Where(static r => r != null);

            var collected = provider.Collect();

            context.RegisterSourceOutput(collected, static (spc, results) =>
            {
                var registrations = new List<(string Handler, string Component, string Events)>();
                var seenRegistrations = new HashSet<(string, string, string)>();
                foreach (var result in results)
                {
                    if (result is null) continue;
                    foreach (var d in result.Diagnostics)
                        spc.ReportDiagnostic(d);
                    foreach (var registration in result.Registrations)
                        if (seenRegistrations.Add(registration))
                            registrations.Add(registration);
                }

                if (registrations.Count == 0)
                    return;

                var sorted = registrations
                    .OrderBy(r => r.Handler, StringComparer.Ordinal)
                    .ThenBy(r => r.Events, StringComparer.Ordinal)
                    .ToList();

                spc.AddSource(OutputHintName, SourceText.From(Generate(sorted), Encoding.UTF8));
            });
        }

        private sealed class ReactiveResult
        {
            public List<Diagnostic> Diagnostics = new();
            public List<(string Handler, string Component, string Events)> Registrations = new();
        }
    }
}
