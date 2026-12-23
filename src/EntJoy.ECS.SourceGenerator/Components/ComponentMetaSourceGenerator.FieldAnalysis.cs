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
    // 职责：从 Roslyn 类型符号提取叶子字段和稳定布局哈希；只分析，不发射源码也不落盘。
    internal sealed partial class ComponentMetaSourceGenerator : IIncrementalGenerator
    {
        /// <summary>
        /// 递归收集叶子字段（内置类型 / enum；嵌套 struct 展开）。
        /// 只往 <paramref name="entries"/> 写叶子字段（`Generate` 会把它发成 `ComponentFieldMeta[]`）。
        /// </summary>
        private static void CollectFields(ITypeSymbol type, string prefix, List<FieldEntry> entries)
        {
            // 无 visited 去重：C# 编译器禁止值类型循环包含（CS0523），不会无限递归；
            // 全局 visited 按类型名去重会误伤「同一组件含两个同类型嵌套 struct 字段」的场景（第二个字段的叶子项被跳过）。
            foreach (var member in type.GetMembers())
            {
                if (member is not IFieldSymbol field || field.IsStatic || field.IsConst
                    || !field.CanBeReferencedByName || field.IsImplicitlyDeclared)
                    continue;

                // 跳过非 public 字段（如 NativeArray 的 private _buffer/_length，生成的顶层代码无法访问）
                if (field.DeclaredAccessibility != Accessibility.Public)
                    continue;

                string path = prefix.Length == 0 ? field.Name : prefix + "." + field.Name;

                // 指针字段（含 fixed 缓冲）不可序列化，跳过 —— 与既有元数据语义保持一致
                if (field.Type is IPointerTypeSymbol)
                    continue;

                if (field.Type.ToDisplayString() is "EntJoy.ECS.StringId" or "EntJoy.ECS.FixedString64" or "EntJoy.ECS.FixedString128")
                {
                    string kind = field.Type.Name == "StringId" ? "StringId" : field.Type.Name;
                    entries.Add(new FieldEntry { Path = path, TypeKeyword = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), Kind = kind });
                    continue;
                }

                // enum → 底层整数类型（TypeKeyword 用枚举全名，Unsafe.As/sizeof 才能与 ref 字段类型匹配；
                // Kind 仍映射底层类型，保证 FieldKind 语义正确）
                if (field.Type.TypeKind == TypeKind.Enum)
                {
                    var underlying = ((INamedTypeSymbol)field.Type).EnumUnderlyingType;
                    if (underlying is not { } ut || !TryMap(ut, out var kind, out _)) continue;
                    entries.Add(new FieldEntry { Path = path, TypeKeyword = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), Kind = kind });
                    continue;
                }

                // 内置值类型
                if (field.Type.SpecialType != SpecialType.None && TryMap(field.Type, out var sk, out var skw))
                {
                    entries.Add(new FieldEntry { Path = path, TypeKeyword = skw, Kind = sk });
                    continue;
                }

                // 嵌套 struct → 递归展开
                if (field.Type.TypeKind == TypeKind.Struct)
                {
                    CollectFields(field.Type, path, entries);
                }
                // 其他（class/interface/delegate）→ blittable 校验已拦，跳过
            }
        }

        /// <summary>按带程序集身份的类型名、声明顺序、布局/内联数组/字段偏移特性计算 FNV-1a 指纹；不包含运行时地址。</summary>
        private static ulong ComputeLayoutHash(INamedTypeSymbol type)
        {
            var sb = new StringBuilder();
            var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            AppendLayout(type);
            ulong h = 14695981039346656037UL;
            foreach (byte b in Encoding.UTF8.GetBytes(sb.ToString()))
            {
                h ^= b;
                h *= 1099511628211UL;
            }
            return h;

            void AppendLayout(ITypeSymbol symbol)
            {
                sb.Append('|').Append(symbol.ContainingAssembly?.Identity).Append(':')
                    .Append(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                if (symbol is not INamedTypeSymbol named || !seen.Add(named)) return;
                if (named.EnumUnderlyingType is { } underlying)
                {
                    AppendLayout(underlying);
                    return;
                }
                if (!named.IsValueType || named.SpecialType != SpecialType.None) return;
                foreach (var attribute in named.GetAttributes())
                    if (attribute.AttributeClass?.ToDisplayString() is "System.Runtime.InteropServices.StructLayoutAttribute"
                        or "System.Runtime.CompilerServices.InlineArrayAttribute")
                        sb.Append('|').Append(attribute);
                foreach (var field in named.GetMembers().OfType<IFieldSymbol>())
                {
                    if (field.IsStatic) continue;
                    sb.Append('|').Append(field.MetadataName).Append(':').Append(field.FixedSize);
                    foreach (var attribute in field.GetAttributes())
                        if (attribute.AttributeClass?.ToDisplayString() is "System.Runtime.InteropServices.FieldOffsetAttribute"
                            or "System.Runtime.InteropServices.MarshalAsAttribute")
                            sb.Append('|').Append(attribute);
                    AppendLayout(field.Type);
                }
            }
        }

        // 快速语法过滤：只让可能承载组件结构的 struct/record 进入语义绑定；最终资格由 Discovery.Transform 判定。
        private static bool IsCandidate(SyntaxNode node)
        {
            return node is TypeDeclarationSyntax s &&
                   (s is StructDeclarationSyntax || s is RecordDeclarationSyntax) &&
                   (s.BaseList != null || s.AttributeLists.Count > 0);
        }
    }
}
