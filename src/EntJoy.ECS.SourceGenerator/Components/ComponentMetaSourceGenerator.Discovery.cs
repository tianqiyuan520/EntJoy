#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    // 职责：把候选语法绑定成可发射的 MetaResult（字段、布局哈希、HintName）；不生成源码文本。
    internal sealed partial class ComponentMetaSourceGenerator : IIncrementalGenerator
    {
        /// <summary>只接收公开、非泛型、承载组件数据的结构体；不合格候选返回 null，不报告诊断。</summary>
        private static MetaResult? Transform(GeneratorSyntaxContext context, System.Threading.CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax declaration)
                return null;
            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol typeSymbol)
                return null;
            if (typeSymbol.TypeKind != TypeKind.Struct) return null;

                // 需要布局元数据的组件：普通、共享或显式 [ECSComponent]。
                bool isComponent =
                    typeSymbol.AllInterfaces.Any(i => i.ToDisplayString() == Config.IComponentDataFullName) ||
                    typeSymbol.AllInterfaces.Any(i => i.ToDisplayString() == "EntJoy.ECS.ISharedComponentData") ||
                    typeSymbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Config.ECSComponentAttributeFullName);
            if (!isComponent)
                return null;

            // 跳过非 public 组件（嵌套 private 类型等，生成的顶层代码无法访问）
            if (typeSymbol.DeclaredAccessibility != Accessibility.Public)
                return null;

            // 泛型组件：生成代码无法引用未定义的 T（CS0246），跳过；[ECSComponent] 路径由 EJ2003 诊断
            if (typeSymbol.TypeParameters.Length > 0)
                return null;

            // 递归收集叶子字段（内置类型 / enum；嵌套 struct 展开）
            var entries = new List<FieldEntry>();
            CollectFields(typeSymbol, "", entries);

            string fullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            ulong layoutHash = ComputeLayoutHash(typeSymbol);
            return new MetaResult
            {
                HintName = $"{HintNames.Sanitize(fullName)}_Meta.g.cs",
                Source = Generate(typeSymbol, fullName, entries, layoutHash),
                LayoutHash = layoutHash,
                LayoutTypeName = fullName,
                AssemblyName = context.SemanticModel.Compilation.AssemblyName ?? "",
            };
        }


        /// <summary>把内置标量映射为运行时 Kind 与 C# 关键字；未知类型返回 false 并使用 Int32 占位。</summary>
        private static bool TryMap(ITypeSymbol type, out string kind, out string keyword)
        {
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean: kind = "Bool"; keyword = "bool"; return true;
                case SpecialType.System_Byte: kind = "UInt8"; keyword = "byte"; return true;
                case SpecialType.System_SByte: kind = "Int8"; keyword = "sbyte"; return true;
                case SpecialType.System_Int16: kind = "Int16"; keyword = "short"; return true;
                case SpecialType.System_UInt16: kind = "UInt16"; keyword = "ushort"; return true;
                case SpecialType.System_Int32: kind = "Int32"; keyword = "int"; return true;
                case SpecialType.System_UInt32: kind = "UInt32"; keyword = "uint"; return true;
                case SpecialType.System_Int64: kind = "Int64"; keyword = "long"; return true;
                case SpecialType.System_UInt64: kind = "UInt64"; keyword = "ulong"; return true;
                case SpecialType.System_Single: kind = "Float32"; keyword = "float"; return true;
                case SpecialType.System_Double: kind = "Float64"; keyword = "double"; return true;
                case SpecialType.System_Char: kind = "Char"; keyword = "char"; return true;
                case SpecialType.System_Decimal: kind = "Decimal"; keyword = "decimal"; return true;
                default: kind = "Int32"; keyword = "int"; return false;
            }
        }
    }
}
