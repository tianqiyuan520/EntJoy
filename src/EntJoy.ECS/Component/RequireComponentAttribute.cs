using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Reflection;

namespace EntJoy.ECS
{
    /// <summary>声明组件依赖：创建含该组件的实体或后续添加该组件时，自动补齐缺失的依赖默认值。</summary>
    [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
    public sealed class RequireComponentAttribute : Attribute
    {
        public RequireComponentAttribute(params Type[] requiredTypes)
        {
            if (requiredTypes == null) throw new ArgumentNullException(nameof(requiredTypes));
            if (requiredTypes.Length == 0)
                throw new ArgumentException("At least one required component type is needed.", nameof(requiredTypes));
            var copy = new Type[requiredTypes.Length];
            for (int i = 0; i < requiredTypes.Length; i++)
                copy[i] = requiredTypes[i] ?? throw new ArgumentException("Required component type must not be null.", nameof(requiredTypes));
            RequiredTypes = copy;
        }

        public Type[] RequiredTypes { get; }
    }

    internal static class RequiredComponentRegistry
    {
        private static readonly ConcurrentDictionary<Type, ComponentType[]> s_direct = new();
        private static readonly ConcurrentDictionary<Type, bool> s_validated = new();

        internal static ComponentType[] GetDirect(Type type)
        {
            return s_direct.GetOrAdd(type, static t => ResolveDirect(t));
        }

        private static ComponentType[] ResolveDirect(Type type)
        {
            var attributes = type.GetCustomAttributes<RequireComponentAttribute>(inherit: false);
            var result = new List<ComponentType>();
            var seen = new HashSet<int>();
            foreach (RequireComponentAttribute attribute in attributes)
            {
                foreach (Type required in attribute.RequiredTypes)
                {
                    if (!required.IsValueType || required.ContainsGenericParameters || required.IsByRefLike)
                        throw new InvalidOperationException($"Required component '{required}' declared by '{type}' must be a closed unmanaged struct.");
                    if (required == type)
                        throw new InvalidOperationException($"Component '{type}' cannot require itself.");
                    ComponentType component = ComponentTypeManager.GetComponentType(required);
                    if (component.IsShared || component.IsRelation)
                        throw new InvalidOperationException($"Required component '{required}' declared by '{type}' cannot be shared or a relation.");
                    if (seen.Add(component.Id)) result.Add(component);
                }
            }
            return result.ToArray();
        }

        internal static ComponentType[] GetDirectForAdd(Type type)
        {
            ComponentType[] direct = GetDirect(type);
            if (direct.Length == 0) return direct;
            if (!s_validated.ContainsKey(type))
            {
                var visiting = new HashSet<Type>();
                var visited = new HashSet<Type>();
                Validate(type, visiting, visited);
            }
            return direct;
        }

        private static void Validate(Type type, HashSet<Type> visiting, HashSet<Type> visited)
        {
            if (visited.Contains(type)) return;
            if (!visiting.Add(type))
                throw new InvalidOperationException($"Cyclic required component dependency involves '{type}'.");
            foreach (ComponentType dependency in GetDirect(type))
                Validate(dependency.Type, visiting, visited);
            visiting.Remove(type);
            visited.Add(type);
            s_validated.TryAdd(type, true);
        }

        /// <summary>按依赖先于使用者的顺序展开；没有组件声明依赖时不分配新数组。</summary>
        internal static bool TryExpand(ReadOnlySpan<ComponentType> input, out ComponentType[] expanded)
        {
            bool any = false;
            for (int i = 0; i < input.Length; i++)
            {
                if (GetDirect(input[i].Type).Length != 0) { any = true; break; }
            }
            if (!any)
            {
                expanded = null;
                return false;
            }
            var result = new List<ComponentType>();
            var seen = new HashSet<int>();
            var visiting = new HashSet<Type>();
            var visited = new HashSet<Type>();
            for (int i = 0; i < input.Length; i++) Visit(input[i], result, seen, visiting, visited);
            expanded = result.ToArray();
            return true;
        }

        private static void Visit(ComponentType type, List<ComponentType> result, HashSet<int> seen,
            HashSet<Type> visiting, HashSet<Type> visited)
        {
            if (visited.Contains(type.Type)) return;
            if (!visiting.Add(type.Type))
                throw new InvalidOperationException($"Cyclic required component dependency involves '{type.Type}'.");
            foreach (ComponentType dependency in GetDirect(type.Type))
                Visit(dependency, result, seen, visiting, visited);
            visiting.Remove(type.Type);
            visited.Add(type.Type);
            s_validated.TryAdd(type.Type, true);
            if (seen.Add(type.Id)) result.Add(type);
        }
    }
}
