using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer.Common
{
    public static partial class IspcGenerator
    {
        internal static string ContainerHelperPrefix(string baseName, string fieldName)
            => $"__ej_ispc_{baseName}_{fieldName}";

        internal static string ContainerHelperPrefix(INamedTypeSymbol jobStruct, string fieldName)
            => ContainerHelperPrefix(GetIspcBaseName(jobStruct), fieldName);

        private static bool UsesIspcReadOnlyHandle(ITypeSymbol type)
            => NativeTranspiler.IsNativeQueueFamily(type)
                || NativeTranspiler.IsNativeHashMap(type)
                || NativeTranspiler.IsNativeHashSet(type);

        private static void AppendIspcContainerHelperDeclarations(StringBuilder sb,
            INamedTypeSymbol jobStruct, IEnumerable<(ITypeSymbol type, string name)> fields)
            => AppendIspcContainerHelperDeclarations(sb, GetIspcBaseName(jobStruct), fields);

        private static void AppendIspcContainerHelperDeclarations(StringBuilder sb, string baseName,
            IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            foreach (var (type, name) in fields)
            {
                string prefix = ContainerHelperPrefix(baseName, name);
                if (NativeTranspiler.IsNativeQueueFamily(type))
                {
                    foreach (string query in new[] { "count", "capacity", "is_created", "is_empty", "is_full" })
                        sb.AppendLine($"extern \"C\" uniform int32 {prefix}_{query}(uniform int32* uniform handle);");
                    string element = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(
                        ((INamedTypeSymbol)type).TypeArguments[0]));
                    sb.AppendLine($"extern \"C\" uniform {element} {prefix}_peek_value(uniform int32* uniform handle);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_peek_success(uniform int32* uniform handle);");
                }
                else if (type is INamedTypeSymbol named && NativeTranspiler.IsNativeHashMap(type))
                {
                    string key = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(named.TypeArguments[0]));
                    string value = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(named.TypeArguments[1]));
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_count(uniform int32* uniform handle);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_capacity(uniform int32* uniform handle);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_contains_key(uniform int32* uniform handle, uniform {key} key);");
                    sb.AppendLine($"extern \"C\" uniform {value} {prefix}_tryget_value(uniform int32* uniform handle, uniform {key} key);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_tryget_success(uniform int32* uniform handle, uniform {key} key);");
                    sb.AppendLine($"inline int32 {prefix}_contains_key_varying(uniform int32* uniform handle, {key} key) {{");
                    sb.AppendLine($"    int32 result = 0;");
                    sb.AppendLine($"    for (uniform int32 lane = 0; lane < programCount; ++lane)");
                    sb.AppendLine($"        result = insert(result, lane, {prefix}_contains_key(handle, extract(key, lane)));");
                    sb.AppendLine($"    return result;");
                    sb.AppendLine($"}}");
                    sb.AppendLine($"inline {value} {prefix}_tryget_value_varying(uniform int32* uniform handle, {key} key) {{");
                    sb.AppendLine($"    {value} result = 0;");
                    sb.AppendLine($"    for (uniform int32 lane = 0; lane < programCount; ++lane)");
                    sb.AppendLine($"        result = insert(result, lane, {prefix}_tryget_value(handle, extract(key, lane)));");
                    sb.AppendLine($"    return result;");
                    sb.AppendLine($"}}");
                    sb.AppendLine($"inline int32 {prefix}_tryget_success_varying(uniform int32* uniform handle, {key} key) {{");
                    sb.AppendLine($"    int32 result = 0;");
                    sb.AppendLine($"    for (uniform int32 lane = 0; lane < programCount; ++lane)");
                    sb.AppendLine($"        result = insert(result, lane, {prefix}_tryget_success(handle, extract(key, lane)));");
                    sb.AppendLine($"    return result;");
                    sb.AppendLine($"}}");
                }
                else if (type is INamedTypeSymbol set && NativeTranspiler.IsNativeHashSet(type))
                {
                    string key = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(set.TypeArguments[0]));
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_count(uniform int32* uniform handle);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_capacity(uniform int32* uniform handle);");
                    sb.AppendLine($"extern \"C\" uniform int32 {prefix}_contains(uniform int32* uniform handle, uniform {key} item);");
                    sb.AppendLine($"inline int32 {prefix}_contains_varying(uniform int32* uniform handle, {key} item) {{");
                    sb.AppendLine($"    int32 result = 0;");
                    sb.AppendLine($"    for (uniform int32 lane = 0; lane < programCount; ++lane)");
                    sb.AppendLine($"        result = insert(result, lane, {prefix}_contains(handle, extract(item, lane)));");
                    sb.AppendLine($"    return result;");
                    sb.AppendLine($"}}");
                }
            }
            if (fields.Any(field => UsesIspcReadOnlyHandle(field.type))) sb.AppendLine();
        }

        private static string BuildCppContainerHelperDeclarations(INamedTypeSymbol jobStruct,
            IEnumerable<(ITypeSymbol type, string name)> fields)
            => BuildCppContainerHelperDeclarations(GetIspcBaseName(jobStruct), fields);

        private static string BuildCppContainerHelperDeclarations(string baseName,
            IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var sb = new StringBuilder();
            foreach (var (type, name) in fields)
            {
                string prefix = ContainerHelperPrefix(baseName, name);
                if (NativeTranspiler.IsNativeQueueFamily(type))
                {
                    string view = ((INamedTypeSymbol)type).Name == Config.NativeRingQueue
                        ? "NativeRingQueueReadOnlyView" : "NativeQueueReadOnlyView";
                    string cppElement = NativeTranspiler.MapCSharpTypeToCpp(NativeTranspiler.GetContainerElementType(type));
                    string viewType = $"EntJoy::Collections::{view}<{cppElement}>";
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_count(const void* h) {{ return static_cast<const {viewType}*>(h)->Count(); }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_capacity(const void* h) {{ return static_cast<const {viewType}*>(h)->Capacity(); }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_is_created(const void* h) {{ return static_cast<const {viewType}*>(h)->IsCreated() ? 1 : 0; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_is_empty(const void* h) {{ return static_cast<const {viewType}*>(h)->IsEmpty() ? 1 : 0; }}");
                    if (view == "NativeRingQueueReadOnlyView")
                        sb.AppendLine($"extern \"C\" int32_t {prefix}_is_full(const void* h) {{ return static_cast<const {viewType}*>(h)->IsFull() ? 1 : 0; }}");
                    else
                        sb.AppendLine($"extern \"C\" int32_t {prefix}_is_full(const void*) {{ return 0; }}");
                    sb.AppendLine($"extern \"C\" {cppElement} {prefix}_peek_value(const void* h) {{ {cppElement} value = {{}}; static_cast<const {viewType}*>(h)->TryPeek(value); return value; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_peek_success(const void* h) {{ {cppElement} value = {{}}; return static_cast<const {viewType}*>(h)->TryPeek(value) ? 1 : 0; }}");
                }
                else if (type is INamedTypeSymbol map && NativeTranspiler.IsNativeHashMap(type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[0]);
                    string cppValue = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[1]);
                    string viewType = $"EntJoy::Collections::NativeHashMapView<{cppKey}, {cppValue}>";
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_count(const void* h) {{ return static_cast<const {viewType}*>(h)->Count; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_capacity(const void* h) {{ return static_cast<const {viewType}*>(h)->Capacity; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_contains_key(const void* h, {cppKey} key) {{ return static_cast<const {viewType}*>(h)->ContainsKey(key) ? 1 : 0; }}");
                    sb.AppendLine($"extern \"C\" {cppValue} {prefix}_tryget_value(const void* h, {cppKey} key) {{ {cppValue} value = {{}}; static_cast<const {viewType}*>(h)->TryGetValue(key, value); return value; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_tryget_success(const void* h, {cppKey} key) {{ {cppValue} value = {{}}; return static_cast<const {viewType}*>(h)->TryGetValue(key, value) ? 1 : 0; }}");
                }
                else if (type is INamedTypeSymbol set && NativeTranspiler.IsNativeHashSet(type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(set.TypeArguments[0]);
                    string viewType = $"EntJoy::Collections::NativeHashSetView<{cppKey}>";
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_count(const void* h) {{ return static_cast<const {viewType}*>(h)->Count; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_capacity(const void* h) {{ return static_cast<const {viewType}*>(h)->Capacity; }}");
                    sb.AppendLine($"extern \"C\" int32_t {prefix}_contains(const void* h, {cppKey} item) {{ return static_cast<const {viewType}*>(h)->Contains(item) ? 1 : 0; }}");
                }
            }
            return sb.ToString();
        }

        private static string BuildCppContainerHandles(IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var sb = new StringBuilder();
            foreach (var (type, name) in fields)
            {
                if (!UsesIspcReadOnlyHandle(type)) continue;
                sb.AppendLine($"    auto* {name}_handle = reinterpret_cast<int32_t*>({name}_ptr);");
            }
            return sb.ToString();
        }

        private static string BuildCppMethodContainerHandles(IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var sb = new StringBuilder();
            foreach (var (type, name) in fields)
            {
                if (!UsesIspcReadOnlyHandle(type)) continue;
                if (type is INamedTypeSymbol map && NativeTranspiler.IsNativeHashMap(type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[0]);
                    string cppValue = NativeTranspiler.MapCSharpTypeToCpp(map.TypeArguments[1]);
                    AppendCppMethodHashView(sb, name, "MakeNativeHashMapViewFromManaged", $"{cppKey}, {cppValue}");
                }
                else if (type is INamedTypeSymbol set && NativeTranspiler.IsNativeHashSet(type))
                {
                    string cppKey = NativeTranspiler.MapCSharpTypeToCpp(set.TypeArguments[0]);
                    AppendCppMethodHashView(sb, name, "MakeNativeHashSetViewFromManaged", cppKey);
                }
                else if (type is INamedTypeSymbol queue && NativeTranspiler.IsNativeQueueFamily(type))
                {
                    string cppElement = NativeTranspiler.MapCSharpTypeToCpp(queue.TypeArguments[0]);
                    string factory = queue.Name == Config.NativeRingQueue
                        ? "MakeNativeRingQueueViewFromManaged" : "MakeNativeQueueViewFromManaged";
                    AppendCppMethodHashView(sb, name, factory, cppElement);
                }
                else
                {
                    sb.AppendLine($"    auto* {name}_handle = reinterpret_cast<int32_t*>({name}_ptr);");
                }
            }
            return sb.ToString();
        }

        private static void AppendCppMethodHashView(StringBuilder sb, string name, string factory, string typeArguments)
        {
            sb.AppendLine($"    auto {name}__view = EntJoy::Collections::{factory}<{typeArguments}>({name}_ptr);");
            sb.AppendLine($"    auto* {name}_handle = reinterpret_cast<int32_t*>(&{name}__view);");
        }
    }
}
