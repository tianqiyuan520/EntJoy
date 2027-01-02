#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EntJoy.ECS.SourceGenerator
{
    internal sealed class JobQueryFilters
    {
        public bool HasAttributes { get; private set; }
        public bool RequiresChanged { get; private set; }
        public readonly List<ITypeSymbol> All = new();
        public readonly List<ITypeSymbol> Any = new();
        public readonly List<ITypeSymbol> None = new();
        public readonly List<ITypeSymbol> Changed = new();
        public readonly List<ITypeSymbol> Added = new();
        public readonly List<ITypeSymbol> Removed = new();
        public readonly List<ITypeSymbol> Enabled = new();
        public readonly List<ITypeSymbol> Disabled = new();
        public readonly List<(Location location, string message)> Errors = new();

        public bool HasStructuralFilter => Added.Count > 0 || Removed.Count > 0 || Disabled.Count > 0;

        public static JobQueryFilters Analyze(INamedTypeSymbol jobType, IMethodSymbol execute)
        {
            var result = new JobQueryFilters();
            foreach (var parameter in execute.Parameters)
                if (parameter.Type.ToDisplayString() != Config.EntityFullName)
                    AddDistinct(result.All, parameter.Type);

            foreach (var attribute in jobType.GetAttributes())
            {
                string name = attribute.AttributeClass?.ToDisplayString() ?? "";
                int kind = name switch
                {
                    "EntJoy.ECS.QueryAllAttribute" => 1,
                    "EntJoy.ECS.QueryAnyAttribute" => 2,
                    "EntJoy.ECS.QueryNoneAttribute" => 3,
                    "EntJoy.ECS.QueryChangedAttribute" => 4,
                    "EntJoy.ECS.QueryAddedAttribute" => 5,
                    "EntJoy.ECS.QueryRemovedAttribute" => 6,
                    "EntJoy.ECS.QueryEnabledAttribute" => 7,
                    "EntJoy.ECS.QueryDisabledAttribute" => 8,
                    _ => 0
                };
                if (kind == 0) continue;
                result.HasAttributes = true;
                string shortName = name.Substring(name.LastIndexOf('.') + 1);
                Location location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                    ?? jobType.Locations.FirstOrDefault() ?? Location.None;
                var types = ExtractTypes(attribute);
                if (kind == 4 && types.Count == 0)
                {
                    result.RequiresChanged = true;
                    continue;
                }
                if (types.Count == 0)
                {
                    result.Errors.Add((location, $"[{shortName}] requires at least one component type."));
                    continue;
                }
                foreach (var type in types)
                {
                    if (!Validate(type, kind, out string reason))
                    {
                        result.Errors.Add((location,
                            $"[{shortName}] on '{jobType.Name}' cannot use '{type.ToDisplayString()}': {reason}"));
                        continue;
                    }
                    switch (kind)
                    {
                        case 1: AddDistinct(result.All, type); break;
                        case 2: AddDistinct(result.Any, type); break;
                        case 3: AddDistinct(result.None, type); break;
                        case 4: AddDistinct(result.Changed, type); break;
                        case 5: AddDistinct(result.Added, type); break;
                        case 6: AddDistinct(result.Removed, type); break;
                        case 7: AddDistinct(result.Enabled, type); break;
                        case 8: AddDistinct(result.Disabled, type); break;
                    }
                }
                if (kind == 6)
                    foreach (var type in types)
                        if (Validate(type, kind, out _)) AddDistinct(result.None, type);
            }
            if (result.HasAttributes)
            {
                var required = new List<ITypeSymbol>(result.All);
                AddRangeDistinct(required, result.Added);
                AddRangeDistinct(required, result.Changed);
                AddRangeDistinct(required, result.Enabled);
                AddRangeDistinct(required, result.Disabled);
                foreach (var type in result.None)
                {
                    if (required.Any(t => SymbolEqualityComparer.Default.Equals(t, type)))
                        result.Errors.Add((jobType.Locations.FirstOrDefault() ?? Location.None,
                            $"Query filter attributes on '{jobType.Name}' require and exclude '{type.ToDisplayString()}' at the same time."));
                }
            }
            return result;
        }

        private static List<ITypeSymbol> ExtractTypes(AttributeData attribute)
        {
            var types = new List<ITypeSymbol>();
            foreach (var argument in attribute.ConstructorArguments)
            {
                if (argument.Kind == TypedConstantKind.Array)
                {
                    foreach (var value in argument.Values)
                        if (value.Kind == TypedConstantKind.Type && value.Value is ITypeSymbol type) types.Add(type);
                }
                else if (argument.Kind == TypedConstantKind.Type && argument.Value is ITypeSymbol single) types.Add(single);
            }
            return types;
        }

        private static bool Validate(ITypeSymbol type, int kind, out string reason)
        {
            reason = "";
            if (type is not INamedTypeSymbol named || named.TypeKind != TypeKind.Struct)
            { reason = "expected a component struct type."; return false; }
            if (named.IsUnboundGenericType || named.IsRefLikeType || !named.IsUnmanagedType || named.SpecialType == SpecialType.System_Nullable_T)
            { reason = "expected a closed unmanaged non-ref component struct."; return false; }
            bool shared = named.AllInterfaces.Any(i => i.ToDisplayString() == "EntJoy.ECS.ISharedComponentData");
            bool relation = named.AllInterfaces.Any(i => i.ToDisplayString() == "EntJoy.ECS.IRelationComponent")
                || named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "EntJoy.ECS.RelationshipComponentAttribute");
            if ((kind == 5 || kind == 6) && (shared || relation))
            { reason = "Added/Removed filters support ordinary non-shared, non-relation components only."; return false; }
            if ((kind == 7 || kind == 8)
                && !named.AllInterfaces.Any(i => i.ToDisplayString() == "EntJoy.ECS.IEnableableComponent"))
            { reason = "Enabled/Disabled filters require IEnableableComponent."; return false; }
            return true;
        }

        /// <summary>托管列表关系没有 Chunk 列，不能作为 IJobEntity Execute 的组件列参数。</summary>
        internal static bool IsManagedListRelationship(ITypeSymbol type)
        {
            var attribute = type.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "EntJoy.ECS.RelationshipComponentAttribute");
            if (attribute == null) return false;
            bool multiple = false;
            int maxTargets = 0;
            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == "Multiple" && argument.Value.Value is bool multipleValue) multiple = multipleValue;
                else if (argument.Key == "MaxTargets" && argument.Value.Value is int maxTargetsValue) maxTargets = maxTargetsValue;
            }
            return multiple && maxTargets == 0;
        }

        private static void AddDistinct(List<ITypeSymbol> list, ITypeSymbol type)
        {
            if (!list.Any(t => SymbolEqualityComparer.Default.Equals(t, type))) list.Add(type);
        }

        private static void AddRangeDistinct(List<ITypeSymbol> target, List<ITypeSymbol> source)
        {
            foreach (var type in source) AddDistinct(target, type);
        }

        public string BuildExpression()
        {
            var text = new System.Text.StringBuilder("new QueryBuilder()");
            foreach (var type in All) text.Append(".WithAll<").Append(Format(type)).Append(">()");
            foreach (var type in Any) text.Append(".WithAny<").Append(Format(type)).Append(">()");
            foreach (var type in None) text.Append(".WithNone<").Append(Format(type)).Append(">()");
            foreach (var type in Changed) text.Append(".WithChanged<").Append(Format(type)).Append(">()");
            if (RequiresChanged) text.Append(".WithChanged()");
            foreach (var type in Added) text.Append(".WithAdded<").Append(Format(type)).Append(">()");
            foreach (var type in Removed) text.Append(".WithRemoved<").Append(Format(type)).Append(">()");
            foreach (var type in Enabled) text.Append(".WithEnabled<").Append(Format(type)).Append(">()");
            foreach (var type in Disabled) text.Append(".WithDisabled<").Append(Format(type)).Append(">()");
            return text.ToString();
        }

        private static string Format(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }
}
