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
    internal sealed class ComponentLifecycleSourceGenerator : IIncrementalGenerator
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

        private static LifecycleResult? Transform(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax declaration) return null;
            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type || type.TypeKind != TypeKind.Struct) return null;
            if (!type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Config.ECSComponentLifecycleAttributeFullName)) return null;

            var result = new LifecycleResult(
                $"{HintNames.Sanitize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}_Lifecycle.g.cs");
            Location location = declaration.Identifier.GetLocation();
            if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2031, location, type.Name));
                return result;
            }

            string unsupported = type.TypeParameters.Length != 0 ? "generic components are not supported"
                : type.ContainingType != null ? "nested components are not supported"
                : type.IsRecord ? "record struct components are not supported"
                : type.IsReadOnly ? "readonly struct components are not supported"
                : !IsComponent(type) ? "the type must implement IComponentData or carry [ECSComponent]"
                : !type.IsUnmanagedType || type.IsRefLikeType ? "the component must be an unmanaged struct"
                : "";
            if (unsupported.Length != 0)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2032, location, type.Name, unsupported));
                return result;
            }

            if (ImplementsDisposable(type) || ImplementsCopyable(type) || ImplementsSnapshot(type))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2035, location, type.Name));
                return result;
            }

            var fields = new List<LifecycleField>();
            foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic || field.IsConst || field.IsImplicitlyDeclared || !field.CanBeReferencedByName) continue;
                if (field.IsReadOnly || field.IsFixedSizeBuffer || field.Type is IPointerTypeSymbol)
                {
                    result.Diagnostics.Add(Diagnostic.Create(EJ2034, location, field.Name, type.Name));
                    continue;
                }

                bool disposable = ImplementsDisposable(field.Type);
                bool copyable = ImplementsCopyable(field.Type);
                bool snapshot = ImplementsSnapshot(field.Type);
                bool resource = disposable || copyable || snapshot;
                if (resource && !(disposable && copyable && snapshot))
                {
                    result.Diagnostics.Add(Diagnostic.Create(EJ2033, location, field.Name, type.Name));
                    continue;
                }
                fields.Add(new LifecycleField(field.Name, resource));
            }

            if (result.Diagnostics.Count == 0) result.Source = Generate(type, fields);
            return result;
        }

        private static bool IsComponent(INamedTypeSymbol type)
            => type.AllInterfaces.Any(i => i.ToDisplayString() == Config.IComponentDataFullName)
               || type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Config.ECSComponentAttributeFullName);

        private static bool ImplementsDisposable(ITypeSymbol type)
            => type.AllInterfaces.Any(i => i.ToDisplayString() == "System.IDisposable");

        private static bool ImplementsCopyable(ITypeSymbol type)
            => type.AllInterfaces.Any(i => i.Name == "ICopyable" && i.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyECS
                && i.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

        private static bool ImplementsSnapshot(ITypeSymbol type)
            => type.AllInterfaces.Any(i => i.Name == "IComponentSnapshot" && i.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyECS
                && i.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

        private static string Generate(INamedTypeSymbol type, List<LifecycleField> fields)
        {
            string fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var resources = fields.Where(f => f.Resource).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine();
            string ns = type.ContainingNamespace?.IsGlobalNamespace == false ? type.ContainingNamespace.ToDisplayString() : "";
            if (ns.Length != 0) { sb.AppendLine("namespace " + ns); sb.AppendLine("{"); }
            string indent = ns.Length != 0 ? "    " : "";
            string accessibility = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
            sb.AppendLine($"{indent}{accessibility} partial struct {type.Name} : global::System.IDisposable, global::EntJoy.ECS.ICopyable<{fullName}>, global::EntJoy.ECS.IComponentSnapshot<{fullName}>");
            sb.AppendLine(indent + "{");
            string bodyIndent = indent + "    ";

            sb.AppendLine(bodyIndent + "public void Dispose()");
            sb.AppendLine(bodyIndent + "{");
            if (resources.Count == 0)
            {
                sb.AppendLine(bodyIndent + "}");
            }
            else
            {
                for (int i = 0; i < resources.Count - 1; i++)
                {
                    string tryIndent = bodyIndent + new string(' ', i * 4);
                    sb.AppendLine(tryIndent + "try");
                    sb.AppendLine(tryIndent + "{");
                    sb.AppendLine(tryIndent + $"    @{resources[i].Name}.Dispose();");
                    sb.AppendLine(tryIndent + "}");
                    sb.AppendLine(tryIndent + "finally");
                    sb.AppendLine(tryIndent + "{");
                }
                string lastIndent = bodyIndent + new string(' ', (resources.Count - 1) * 4);
                sb.AppendLine(lastIndent + $"@{resources[resources.Count - 1].Name}.Dispose();");
                for (int i = resources.Count - 2; i >= 0; i--)
                    sb.AppendLine(bodyIndent + new string(' ', i * 4) + "}");
                sb.AppendLine(bodyIndent + "}");
            }
            sb.AppendLine();

            sb.AppendLine(bodyIndent + $"public void OnCopy(in {fullName} src, ref {fullName} dst)");
            sb.AppendLine(bodyIndent + "{");
            sb.AppendLine(bodyIndent + "    dst = src;");
            foreach (LifecycleField field in resources)
                sb.AppendLine(bodyIndent + $"    dst.@{field.Name} = default;");
            foreach (LifecycleField field in resources)
                sb.AppendLine(bodyIndent + $"    dst.@{field.Name}.OnCopy(in src.@{field.Name}, ref dst.@{field.Name});");
            sb.AppendLine(bodyIndent + "}");
            sb.AppendLine();

            sb.AppendLine(bodyIndent + "public void WriteSnapshot(global::System.IO.BinaryWriter writer)");
            sb.AppendLine(bodyIndent + "{");
            foreach (LifecycleField field in fields)
            {
                sb.AppendLine(field.Resource
                    ? bodyIndent + $"    @{field.Name}.WriteSnapshot(writer);"
                    : bodyIndent + $"    global::EntJoy.ECS.ComponentLifecycleSnapshot.Write(writer, in @{field.Name});");
            }
            sb.AppendLine(bodyIndent + "}");
            sb.AppendLine();

            sb.AppendLine(bodyIndent + "public void ReadSnapshot(global::System.IO.BinaryReader reader)");
            sb.AppendLine(bodyIndent + "{");
            sb.AppendLine(bodyIndent + "    this = default;");
            foreach (LifecycleField field in fields)
            {
                sb.AppendLine(field.Resource
                    ? bodyIndent + $"    @{field.Name}.ReadSnapshot(reader);"
                    : bodyIndent + $"    global::EntJoy.ECS.ComponentLifecycleSnapshot.Read(reader, ref @{field.Name});");
            }
            sb.AppendLine(bodyIndent + "}");
            sb.AppendLine(indent + "}");
            if (ns.Length != 0) sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine($"internal static class __EntJoy_ECS_LifecycleRegistration_{HintNames.Sanitize(fullName)}");
            sb.AppendLine("{");
            sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            sb.AppendLine("    internal static void Initialize()");
            sb.AppendLine("    {");
            sb.AppendLine($"        global::EntJoy.ECS.ComponentTypeManager.RegisterDisposable<{fullName}>();");
            sb.AppendLine($"        global::EntJoy.ECS.ComponentTypeManager.RegisterCopyable<{fullName}>();");
            sb.AppendLine($"        global::EntJoy.ECS.ComponentTypeManager.RegisterSnapshot<{fullName}>();");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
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
