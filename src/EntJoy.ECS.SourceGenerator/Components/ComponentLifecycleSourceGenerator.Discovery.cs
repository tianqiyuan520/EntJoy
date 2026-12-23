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

    // 职责：确认生命周期组件候选、支持形状与字段钩子完整性；不拼接生成源码。
    internal sealed partial class ComponentLifecycleSourceGenerator : IIncrementalGenerator
    {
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
                && i.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type))
            || HasCollectionsCopyHook(type);

        private static bool ImplementsSnapshot(ITypeSymbol type)
            => type.AllInterfaces.Any(i => i.Name == "IComponentSnapshot" && i.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyECS
                && i.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type))
            || HasCollectionsSnapshotHooks(type);

        // Collections 容器不依赖 ECS 接口；字段可按公开实例钩子组合为资源。
        private static bool HasCollectionsCopyHook(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || named.ContainingNamespace?.ToDisplayString() != "EntJoy.Collections")
                return false;
            return named.GetMembers("OnCopy").OfType<IMethodSymbol>().Any(method =>
                method.DeclaredAccessibility == Accessibility.Public
                && !method.IsStatic && method.ReturnsVoid && method.Parameters.Length == 2
                && method.Parameters[0].RefKind == RefKind.In && method.Parameters[1].RefKind == RefKind.Ref
                && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, type)
                && SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, type));
        }

        private static bool HasCollectionsSnapshotHooks(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol named || named.ContainingNamespace?.ToDisplayString() != "EntJoy.Collections")
                return false;
            return HasSnapshotMethod(named, "WriteSnapshot", "System.IO.BinaryWriter")
                && HasSnapshotMethod(named, "ReadSnapshot", "System.IO.BinaryReader");
        }

        private static bool HasSnapshotMethod(INamedTypeSymbol type, string name, string parameterType)
            => type.GetMembers(name).OfType<IMethodSymbol>().Any(method =>
                method.DeclaredAccessibility == Accessibility.Public && !method.IsStatic && method.ReturnsVoid
                && method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None
                && method.Parameters[0].Type.ToDisplayString() == parameterType);
    }
}
