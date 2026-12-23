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

    // 职责：筛选 [ECSComponent] 候选，确认可合并的 partial 形状与 blittable 字段布局；不发射源码。
    internal sealed partial class ECSComponentSourceGenerator : IIncrementalGenerator
    {
        /// <summary>语法预筛：任何带特性的 struct/record struct；Transform 再按语义确认 [ECSComponent]。</summary>
        private static bool IsCandidate(SyntaxNode node)
        {
            return node is TypeDeclarationSyntax s
                && (s is StructDeclarationSyntax || s is RecordDeclarationSyntax)
                && s.AttributeLists.Count > 0;
        }

        private static GeneratedCode? Transform(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax declaration)
                return null;
            if (declaration is not StructDeclarationSyntax && declaration is not RecordDeclarationSyntax)
                return null;

            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol typeSymbol)
                return null;
            if (typeSymbol.TypeKind != TypeKind.Struct) return null;

            // 语义确认：特性必须是 EntJoy.ECS.ECSComponentAttribute（防同名特性误判）
            bool hasAttr = typeSymbol.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() == Config.ECSComponentAttributeFullName);
            if (!hasAttr)
                return null;

            var structDecl = declaration;

            var result = new GeneratedCode();

            // EJ2003：泛型 struct
            if (typeSymbol.TypeParameters.Length > 0)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2003, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // EJ2004：嵌套类型（生成的顶层 partial 无法与嵌套声明合并，会静默漏加接口）
            if (typeSymbol.ContainingType != null)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2004, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // 已实现任一 ECS 组件接口 → 跳过（幂等，不重复补接口）
            if (ImplementsAnyComponentInterface(typeSymbol))
                return null;

            // EJ2001：非 partial（不输出补丁，避免 CS0260 噪声）
            if (!structDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2001, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // EJ2002：含托管引用字段（非 blittable）
            if (!IsBlittable(typeSymbol, new HashSet<string>(), out string? offending))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ2002, structDecl.Identifier.GetLocation(), typeSymbol.Name, offending));
                return result;
            }

            result.HintName = $"{HintNames.Sanitize(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}{Suffix}";
            result.Source = Generate(typeSymbol);
            return result;
        }

        /// <summary>已实现任一 ECS 组件标记接口（IComponentData/ISharedComponentData/IRelationComponent/IEnableableComponent）。</summary>
        private static bool ImplementsAnyComponentInterface(INamedTypeSymbol typeSymbol)
        {
            foreach (var iface in typeSymbol.AllInterfaces)
            {
                if (iface.ContainingNamespace?.ToDisplayString() != Config.NamespaceEntJoyECS)
                    continue;
                // 只有 IComponentData 是"已经实现了标签接口"的充分条件。
                // ISharedComponentData / IRelationComponent / IEnableableComponent 都不继承它，
                // 把它们当成替代会让 [ECSComponent] 什么都不补，调用方却以为已实现。
                if (iface.ToDisplayString() == Config.IComponentDataFullName)
                    return true;
            }
            return false;
        }

        /// <summary>递归判定类型是否 blittable（无托管引用字段）。offending 返回违规字段路径。</summary>
        private static bool IsBlittable(ITypeSymbol type, ISet<string> visited, out string? offending)
        {
            offending = null;

            if (type is IPointerTypeSymbol)
                return true; // 非托管指针
            if (type is ITypeParameterSymbol)
                return false; // 泛型参数（泛型 struct 已拒绝，防御）
            if (type is IArrayTypeSymbol)
            {
                offending = type.ToDisplayString();
                return false;
            }

            if (type.SpecialType != SpecialType.None)
            {
                // 原生类型 + decimal 均 blittable；string/object 除外
                if (type.SpecialType == SpecialType.System_String ||
                    type.SpecialType == SpecialType.System_Object)
                {
                    offending = type.ToDisplayString();
                    return false;
                }
                return true;
            }

            if (type.TypeKind == TypeKind.Enum)
                return true;

            if (type.TypeKind == TypeKind.Struct)
            {
                if (!visited.Add(type.ToDisplayString()))
                    return true; // 防环（理论上 C# 禁止 struct 循环包含）
                foreach (var member in type.GetMembers())
                {
                    if (member is IFieldSymbol field && !field.IsStatic && !field.IsConst)
                    {
                        if (!IsBlittable(field.Type, visited, out offending))
                        {
                            offending = $"{type.Name}.{field.Name}: {offending}";
                            return false;
                        }
                    }
                }
                return true;
            }

            // class / interface / delegate / dynamic / error
            offending = type.ToDisplayString();
            return false;
        }
    }
}
