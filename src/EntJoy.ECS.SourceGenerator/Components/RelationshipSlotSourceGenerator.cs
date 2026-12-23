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
    /// <summary>
    /// [RelationshipComponent(MaxTargets = N)]（N ≥ 2）→ 注入 Slot1..SlotN-1 字段的生成器。
    /// 定长多槽列：TRel 占 chunk 列，列宽 = N × sizeof(RelationSlot)（如 4 槽 = 32B），
    /// 要求：partial struct + 首字段 RelationSlot Target。
    /// 输出：<c>public partial struct Skill { public RelationSlot Slot1; ... }</c>。
    /// </summary>
    internal sealed class RelationshipSlotSourceGenerator : IIncrementalGenerator
    {
        private const string Suffix = "_RelationshipSlots.g.cs";

        private static readonly DiagnosticDescriptor EJ3001 = new(
            "EJ3001", "Multi-relation slot type must be a partial struct",
            "Type '{0}' marked with [RelationshipComponent(MaxTargets = N)] (N >= 2) must be a partial struct (add the 'partial' keyword) so the slot fields can be injected",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ3002 = new(
            "EJ3002", "Multi-relation slot type must have a RelationSlot Target first field",
            "Type '{0}' marked with [RelationshipComponent(MaxTargets = N)] (N >= 2) must declare a 'public RelationSlot Target' field as its first field",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EJ3003 = new(
            "EJ3003", "Multi-relation slot type cannot be generic or nested",
            "Type '{0}' marked with [RelationshipComponent(MaxTargets = N)] cannot be generic or nested",
            "EntJoy.ECS.SourceGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var provider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (node, _) => node is StructDeclarationSyntax s && s.AttributeLists.Count > 0,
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

        private static GeneratedCode? Transform(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not StructDeclarationSyntax structDecl)
                return null;

            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(structDecl, ct) is not INamedTypeSymbol typeSymbol)
                return null;

            // 从统一关系声明读取固定容量。
            AttributeData? multiAttr = null;
            foreach (var attr in typeSymbol.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() == Config.RelationshipComponentAttributeFullName)
                {
                    multiAttr = attr;
                    break;
                }
            }
            if (multiAttr == null)
                return null;

            int maxSlots = 0;
            foreach (var namedArg in multiAttr.NamedArguments)
            {
                if (namedArg.Key == "MaxTargets" && namedArg.Value.Value is int v)
                {
                    maxSlots = v;
                    break;
                }
            }
            if (maxSlots < 2)
                return null;   // 未声明有效固定容量，不注入；非法值由 ComponentTypeManager 注册时拒绝。

            var result = new GeneratedCode();

            // EJ3003：泛型 / 嵌套
            if (typeSymbol.TypeParameters.Length > 0 || typeSymbol.ContainingType != null)
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ3003, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // EJ3001：非 partial
            if (!structDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ3001, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }

            // EJ3002：首字段必须是 RelationSlot Target（或已注入过 → 幂等跳过）
            if (!HasTargetFirstField(typeSymbol))
            {
                result.Diagnostics.Add(Diagnostic.Create(EJ3002, structDecl.Identifier.GetLocation(), typeSymbol.Name));
                return result;
            }
            // 已含 Slot1（手写 4 槽 / 已注入）→ 幂等跳过，避免重复注入
            if (typeSymbol.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && f.Name == Config.MultiRelationSecondSlot
                    && f.Type.ToDisplayString() == Config.RelationSlotFullName))
                return null;

            result.HintName = $"{HintNames.Sanitize(typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}{Suffix}";
            result.Source = Generate(typeSymbol, maxSlots, ct);
            return result;
        }

        /// <summary>校验首字段为 RelationSlot Target；已含 Slot1 视为已注入（幂等）。</summary>
        private static bool HasTargetFirstField(INamedTypeSymbol typeSymbol)
        {
            var fields = typeSymbol.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && !f.IsConst)
                .ToList();
            if (fields.Count == 0) return false;
            var first = fields[0];
            if (first.Name != "Target") return false;
            return first.Type.ToDisplayString() == Config.RelationSlotFullName;
        }

        private static string Generate(INamedTypeSymbol typeSymbol, int maxSlots, CancellationToken ct)
        {
            string accessibility = typeSymbol.DeclaredAccessibility switch
            {
                Accessibility.Public => "public",
                Accessibility.Internal => "internal",
                _ => "public",
            };

            var ns = typeSymbol.ContainingNamespace;
            bool hasNamespace = ns != null && !ns.IsGlobalNamespace;

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine();

            if (hasNamespace)
            {
                sb.AppendLine($"namespace {ns!.ToDisplayString()}");
                sb.AppendLine("{");
            }

            string indent = hasNamespace ? "    " : "";
            sb.AppendLine($"{indent}{accessibility} partial struct {typeSymbol.Name}");
            sb.AppendLine($"{indent}{{");
            for (int i = 1; i < maxSlots; i++)
            {
                ct.ThrowIfCancellationRequested();
                sb.AppendLine($"{indent}    /// <summary>定长多槽列：槽 {i}（{maxSlots} 槽中的第 {i + 1} 个）。空槽 = RelationSlot.Default。</summary>");
                sb.AppendLine($"{indent}    public global::EntJoy.ECS.RelationSlot Slot{i};");
            }
            sb.AppendLine($"{indent}}}");

            if (hasNamespace)
                sb.AppendLine("}");

            return sb.ToString();
        }

        /// <summary>
        /// 生成结果。按内容相等（<see cref="IEquatable{T}"/>）：Roslyn 据此判断"输入未变"，
    }
}
