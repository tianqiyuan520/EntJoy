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

    // 职责：按语法与语义筛选 [Reactive] 处理器，验证 Execute 签名并收集注册项；不发射文本。
    internal sealed partial class ReactiveSystemSourceGenerator : IIncrementalGenerator
    {
        /// <summary>语法预筛：任何带特性的 struct；Transform 再按语义确认 [Reactive]，别名/全限定名同样适用。</summary>
        private static bool IsCandidate(SyntaxNode node)
        {
            return node is TypeDeclarationSyntax s
                && (s is StructDeclarationSyntax || s is RecordDeclarationSyntax)
                && s.AttributeLists.Count > 0;
        }

        private static ReactiveResult? Transform(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax structDecl)
                return null;

            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(structDecl, ct) is not INamedTypeSymbol typeSymbol)
                return null;
            if (typeSymbol.TypeKind != TypeKind.Struct) return null;

            // 收集语义确认的 [Reactive] 特性（防同名特性误判）
            var reactiveAttrs = typeSymbol.GetAttributes()
                .Where(a => a.AttributeClass?.ToDisplayString() == Config.ReactiveAttributeFullName)
                .Where(a => a.ApplicationSyntaxReference?.GetSyntax(ct) is AttributeSyntax attribute
                    && structDecl.Span.Contains(attribute.Span))
                .ToList();
            if (reactiveAttrs.Count == 0)
                return null;

            var result = new ReactiveResult();

            // 静态 Execute 方法
            var staticExecutes = typeSymbol.GetMembers(Config.Execute)
                .OfType<IMethodSymbol>()
                .Where(m => m.IsStatic)
                .ToList();
            if (staticExecutes.Count == 0)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2011, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // 签名验证：(ReadOnlySpan<Entity>, ReadOnlySpan<TComponent>) → void
            IMethodSymbol? execute = null;
            string? componentFullName = null;
            foreach (var candidate in staticExecutes)
            {
                if (!TryGetExecuteComponentType(candidate, out var candidateComponent))
                    continue;
                execute = candidate;
                componentFullName = candidateComponent;
                break;
            }
            if (execute == null)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2012,
                    staticExecutes[0].Locations.FirstOrDefault() ?? structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            if (!GeneratorTypeFacts.IsAccessibleAndNonGeneric(typeSymbol)
                || execute.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2013,
                    typeSymbol.Locations.FirstOrDefault() ?? structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            string handlerFullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            foreach (var attr in reactiveAttrs)
            {
                // 特性参数：ObserverEvents 枚举常量 → 事件位 int
                if (attr.ConstructorArguments.Length == 0 ||
                    attr.ConstructorArguments[0].Value is not int eventsValue)
                    continue;
                const int supportedEvents = 1 | 2 | 4 | 8;
                if (eventsValue == 0 || (eventsValue & ~supportedEvents) != 0)
                {
                    result.Diagnostics.Add(Diagnostic.Create(EJ2014, structDecl.Identifier.GetLocation(),
                        typeSymbol.Name, eventsValue));
                    continue;
                }

                string eventsExpr = BuildEventsExpression(eventsValue);
                result.Registrations.Add((handlerFullName, componentFullName!, eventsExpr));
            }

            return result;
        }

        /// <summary>解析 Execute 第二个参数 ReadOnlySpan&lt;T&gt; 的 T（组件类型），并验证签名形态。</summary>
        private static bool TryGetExecuteComponentType(IMethodSymbol execute, out string? componentFullName)
        {
            componentFullName = null;

            if (execute.Parameters.Length != 2 || !execute.ReturnsVoid)
                return false;
            if (execute.Parameters[0].RefKind is not (RefKind.None or RefKind.In)
                || execute.Parameters[1].RefKind is not (RefKind.None or RefKind.In))
                return false;

            if (!IsReadOnlySpanOf(execute.Parameters[0].Type, Config.EntityFullName))
                return false;

            if (execute.Parameters[1].Type is not INamedTypeSymbol spanType ||
                spanType.Name != Config.ReadOnlySpan ||
                spanType.ContainingNamespace?.ToDisplayString() != Config.NamespaceSystem ||
                spanType.TypeArguments.Length != 1)
                return false;

            var componentType = spanType.TypeArguments[0];
            if (componentType is IErrorTypeSymbol)
                return false;
            if (!componentType.IsUnmanagedType)
                return false;

            componentFullName = componentType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return true;
        }

        // 元素类型比全名：裸名会让用户自定义的同名类型骗过形状校验，报错落在生成代码里。
        private static bool IsReadOnlySpanOf(ITypeSymbol type, string elementFullName)
        {
            return type is INamedTypeSymbol named &&
                   named.Name == Config.ReadOnlySpan &&
                   named.ContainingNamespace?.ToDisplayString() == Config.NamespaceSystem &&
                   named.TypeArguments.Length == 1 &&
                   named.TypeArguments[0].ToDisplayString() == elementFullName;
        }

        /// <summary>int 事件位 → ObserverEvents 枚举表达式（支持组合，如 Added | Removed）。</summary>
        private static string BuildEventsExpression(int eventsValue)
        {
            if (eventsValue == 0)
                return "ObserverEvents.None";

            var parts = new List<string>();
            // 按位分解：Added=1, Removed=2, Set=4, Destroyed=8
            foreach (var (bit, name) in new[] { (1, "Added"), (2, "Removed"), (4, "Set"), (8, "Destroyed") })
            {
                if ((eventsValue & bit) != 0)
                    parts.Add($"ObserverEvents.{name}");
            }
            return string.Join(" | ", parts);
        }
    }
}
