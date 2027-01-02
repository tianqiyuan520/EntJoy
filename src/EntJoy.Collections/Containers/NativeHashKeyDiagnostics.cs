using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace EntJoy.Collections
{
    /// <summary>
    /// 原生哈希/集合按位键语义的调试期一次性提示。只在 Debug 构建调用（<see cref="ConditionalAttribute"/>）。
    /// </summary>
    internal static class NativeHashKeyDiagnostics
    {
        private static readonly ConcurrentDictionary<Type, byte> s_reported = new();

        [Conditional("DEBUG")]
        internal static void WarnIfRisky<T>()
        {
            if (!s_reported.TryAdd(typeof(T), 0)) return;
            if (ContainsFloatingPoint(typeof(T)))
            {
                Debug.WriteLine(
                    $"[EntJoy] NativeHashMap/NativeHashSet<{typeof(T).Name}> compares raw key bytes: " +
                    "floating-point keys follow bit equality (-0.0 != +0.0, NaN payloads differ). " +
                    "Use an integer/bit-stable key or normalize before insert/lookup.");
            }
        }

        private static bool ContainsFloatingPoint(Type type)
            => ContainsFloatingPoint(type, new HashSet<Type>());

        private static bool ContainsFloatingPoint(Type type, HashSet<Type> visited)
        {
            if (type == typeof(float) || type == typeof(double)) return true;
            if (!type.IsValueType) return false;
            if (!visited.Add(type)) return false;
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (ContainsFloatingPoint(field.FieldType, visited)) return true;
            return false;
        }
    }
}
