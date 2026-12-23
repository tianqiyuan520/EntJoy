using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.InteropServices;
using System.Text;
using NativeTranspiler.Analyzer.Common;

using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class NativeTranspiler
    {
        /// <summary>
        /// 后端目标类型枚举。（GPU/WGSL/CUDA 后端已拆分至 feature/gpu-offload 分支）
        /// </summary>
        public enum BackendTarget
        {
            Cpp,
            Ispc
        }

        /// <summary>
        /// ISPC 数学库类型枚举。
        /// </summary>
        public enum IspcMathLib
        {
            system,
            fast,
            @default
        }

        /// <summary>
        /// C++ 数学编译模式枚举。
        /// </summary>
        public enum CppMathLib
        {
            @default,
            fast
        }

        /// <summary>
        /// 选择 C++ 数学调用使用的内核。Fastest 和 High 使用平台近似实现，IEEE 使用逐 lane libm。
        /// </summary>
        public enum SimdMathPrecision
        {
            Fastest,
            High,
            IEEE
        }

        /// <summary>
        /// 自动 SIMD 向量化开关：`Enabled` 生成手写 SIMD 向量体，`Disabled` 生成标量体。
        /// ⚠ 事实：对 `IJobParallelFor` / `IJobFor` / `IJob` 的 job，整步比标量基线慢 ~10%，
        /// 设 `Enabled` 会得到 NT024（见 NativeTranspileValidator）。
        /// </summary>
        public enum AutoSIMD
        {
            Enabled,
            Disabled
        }

        /// <summary>
        /// 判断类型是否为 EntJoy.ECS.Entity（DOTS 式 IJobEntity Execute 的实体参数）。
        /// 该参数不是组件列，需在组件数组收集/参数映射中跳过。
        /// </summary>
        public static bool IsEntityType(ITypeSymbol type) =>
            type != null && type.ToDisplayString() == Config.TypeEntity;

        public static string MapCSharpTypeToCpp(ITypeSymbol type)
        {
            // 历史上调用方用 `type!` 压住编译告警后把 null 传进来 ⇒ 下一行 `type.IsReferenceType`
            // 抛 NullReferenceException，生成器整体崩（只留 CS8785，无行号）。这里显式守卫，
            // 让错误可被 NT026 连栈上报。
            if (type == null)
                throw new ArgumentNullException(nameof(type),
                    "MapCSharpTypeToCpp 收到 null 类型（见 NT027：`ref` 局部不受支持，改用指针局部）。");

            if (type is IPointerTypeSymbol pointerType)
                return MapCSharpTypeToCpp(pointerType.PointedAtType) + "*";

            // 枚举按底层整数表示，保留字段的大小、符号和对齐。
            if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
                return MapCSharpTypeToCpp(underlying);

            // 引用字段（object/string/class）无法跨语言：C++ 侧映射为 void* 8B 槽位（零填充，Execute 不应访问）
            if (type.IsReferenceType) return "void*";

            if (IsReadOnlyNativeArray(type))
                return $"EntJoy::Collections::NativeArray<{MapCSharpTypeToCpp(GetContainerElementType(type))}>";

            if (type is INamedTypeSymbol named && named.IsGenericType)
            {
                var fullName = named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (fullName == "global::EntJoy.ECS.NativeComponentLookup<T>")
                    return $"EntJoy::ECS::NativeComponentLookup<{MapCSharpTypeToCpp(named.TypeArguments[0])}>";
                if (fullName == "EntJoy.Collections.NativeArray<T>" || fullName == "global::EntJoy.Collections.NativeArray<T>")
                {
                    var elem = named.TypeArguments[0];
                    return $"EntJoy::Collections::NativeArray<{MapCSharpTypeToCpp(elem)}>";
                }
                if (fullName == "EntJoy.Collections.NativeList<T>" || fullName == "global::EntJoy.Collections.NativeList<T>")
                {
                    var elem = named.TypeArguments[0];
                    return $"EntJoy::Collections::UnsafeList<{MapCSharpTypeToCpp(elem)}>";
                }
                if (fullName == "EntJoy.Collections.UnsafeList<T>" || fullName == "global::EntJoy.Collections.UnsafeList<T>")
                {
                    var elem = named.TypeArguments[0];
                    return $"EntJoy::Collections::UnsafeList<{MapCSharpTypeToCpp(elem)}>";
                }
                if (IsNativeReference(type))
                    return $"EntJoy::Collections::NativeArray<{MapCSharpTypeToCpp(named.TypeArguments[0])}>";
                if (IsNativeHashMap(type))
                    return $"EntJoy::Collections::NativeHashMapView<{MapCSharpTypeToCpp(named.TypeArguments[0])}, {MapCSharpTypeToCpp(named.TypeArguments[1])}>";
                if (IsNativeHashSet(type))
                    return $"EntJoy::Collections::NativeHashSetView<{MapCSharpTypeToCpp(named.TypeArguments[0])}>";
                if (IsNativeQueueFamily(type))
                {
                    string view = named.Name == Config.NativeQueue ? "NativeQueueReadOnlyView" : "NativeRingQueueReadOnlyView";
                    return $"EntJoy::Collections::{view}<{MapCSharpTypeToCpp(named.TypeArguments[0])}>";
                }
            }

            var ns = GetNamespace(type);
            if (ns == Config.NamespaceEntJoyMathematics)
            {
                return type.Name switch
                {
                    "float2" => "EntJoy::Mathematics::float2",
                    "int2" => "EntJoy::Mathematics::int2",
                    "uint2" => "EntJoy::Mathematics::uint2",
                    _ => $"EntJoy::Mathematics::{type.Name}"
                };
            }

            var mapped = type.SpecialType switch
            {
                SpecialType.System_Int32 => "int",
                SpecialType.System_UInt32 => "unsigned int",
                SpecialType.System_Int64 => "long long",
                SpecialType.System_UInt64 => "unsigned long long",
                SpecialType.System_Single => "float",
                SpecialType.System_Double => "double",
                SpecialType.System_Boolean => "bool",
                SpecialType.System_Void => "void",
                SpecialType.System_Byte => "unsigned char",
                SpecialType.System_SByte => "signed char",
                SpecialType.System_Int16 => "short",
                SpecialType.System_UInt16 => "unsigned short",
                SpecialType.System_Char => "unsigned short",  // C# char=16bit, C++ char=8bit
                SpecialType.System_IntPtr => "intptr_t",
                SpecialType.System_UIntPtr => "uintptr_t",
                _ => null
            };
            if (mapped != null) return mapped;

            // 嵌套类型（如 NativeEventJobTest.DeathSignal）需要包含外部类作用域
            // 构建完整 C++ 限定名：EntJoySample::ECS::NativeEventJobTest::DeathSignal
            var containerParts = new Stack<string>();
            var containingType = type is INamedTypeSymbol namedType ? namedType.ContainingType : null;
            while (containingType != null)
            {
                containerParts.Push(containingType.Name);
                containingType = containingType.ContainingType;
            }
            var containerScope = containerParts.Count > 0 ? $"{string.Join("::", containerParts)}::" : "";
            var cppName = type is INamedTypeSymbol structType ? SymbolHelper.GetCppStructName(structType) : type.Name;
            return string.IsNullOrEmpty(ns) ? $"{containerScope}{cppName}" : $"{ns.Replace(".", "::")}::{containerScope}{cppName}";
        }

        private static string GetNamespace(ITypeSymbol type)
        {
            var ns = type.ContainingNamespace;
            if (ns == null || ns.IsGlobalNamespace) return "";
            return ns.ToDisplayString();
        }

        public static bool IsEntJoyNativeContainerType(ITypeSymbol? type)
        {
            if (IsReadOnlyNativeArray(type)) return true;
            if (IsNativeReference(type)) return true;
            if (type is INamedTypeSymbol named && named.IsGenericType)
            {
                var ns = named.ContainingNamespace?.ToDisplayString();
                if (ns == Config.NamespaceEntJoyCollections)
                {
                    var typeName = named.Name;
                    if (typeName == Config.NativeArray || typeName == Config.NativeList || typeName == Config.UnsafeList)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 命名空间 + 名字双校验：判断类型是否为 EntJoy.Collections 下指定的容器成员名
        /// （NativeArray、NativeList、UnsafeList、NativeReference、NativeHashMap、NativeHashSet、NativeQueue、NativeRingQueue）。用于替代散落各处"只看短名"的
        /// <c>.Name == Config.X</c> 判断，避免把用户自定义同名类型误判为 EntJoy 容器。
        /// </summary>
        public static bool IsEntJoyContainerNamed(ITypeSymbol? type, string memberName)
        {
            if (IsReadOnlyNativeArray(type)) return memberName == Config.NativeArray;
            if (IsNativeReference(type)) return memberName == Config.NativeArray;
            return IsEntJoyNativeContainerType(type) &&
                   (type as INamedTypeSymbol)?.Name == memberName;
        }

        public static bool IsNativeReference(ITypeSymbol? type)
            => type is INamedTypeSymbol { Name: Config.NativeReference, IsGenericType: true } named
                && named.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyCollections;

        public static bool IsNativeHashMap(ITypeSymbol? type)
            => type is INamedTypeSymbol { Name: Config.NativeHashMap, Arity: 2 } named
                && named.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyCollections;

        public static bool IsNativeHashSet(ITypeSymbol? type)
            => type is INamedTypeSymbol { Name: Config.NativeHashSet, Arity: 1 } named
                && named.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyCollections;

        public static bool IsNativeQueueFamily(ITypeSymbol? type)
            => type is INamedTypeSymbol { Arity: 1 } named
                && named.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyCollections
                && named.Name is Config.NativeQueue or Config.NativeRingQueue;

        public static bool IsReadOnlyNativeArray(ITypeSymbol? type)
            => type is INamedTypeSymbol { Name: "ReadOnly", ContainingType: { } owner }
                && owner.Name == Config.NativeArray && owner.IsGenericType
                && owner.ContainingNamespace?.ToDisplayString() == Config.NamespaceEntJoyCollections;

        public static ITypeSymbol GetContainerElementType(ITypeSymbol type)
            => IsReadOnlyNativeArray(type) ? ((INamedTypeSymbol)type).ContainingType.TypeArguments[0]
                : ((INamedTypeSymbol)type).TypeArguments[0];

        /// <summary>
        /// 所有在 EntJoy.Collections 命名空间下的类型（无论是否泛型）都视为"预定义"，不应生成头文件。
        /// </summary>
        public static bool IsEntJoyPredefinedType(ITypeSymbol type)
        {
            var ns = type.ContainingNamespace?.ToDisplayString();
            return ns == Config.NamespaceEntJoyCollections ||
                (ns == "EntJoy.ECS" && type.Name is ("EntityLocateB" or "NativeEntityLocations" or "NativeEntityLookup" or "NativeComponentLookup"));
        }

        /// <summary>
        /// 单个结构体的基名（不含扩展名），例如 EntJoySample_ECS_Position。
        /// 只用于定义顺序的稳定排序键，以及删除合并布局之前的遗留文件；实际发射统一走
        /// <see cref="GeneratedComponentsBaseName"/>。
        /// </summary>
        public static string GetStructHeaderFileName(INamedTypeSymbol structSymbol)
        {
            var containingNamespace = structSymbol.ContainingNamespace?.ToDisplayString() ?? "";
            var typePath = SymbolHelper.BuildFullTypePath(structSymbol);
            var safeNamespace = SymbolHelper.Sanitize(containingNamespace);
            var safeTypePath = SymbolHelper.Sanitize(typePath);
            var suffix = structSymbol.IsGenericType ? SymbolHelper.GetSpecializationSuffix(structSymbol) : "";
            return $"{safeNamespace}_{safeTypePath}{suffix}";
        }

        /// <summary>全部用户结构体合并在这一基名下的 .h / .ispc（每 struct 一个文件会随组件数线性膨胀）。</summary>
        public const string GeneratedComponentsBaseName = "EntJoyGeneratedComponents";

        /// <summary>
        /// 结构体定义顺序：被字段引用的类型必须先定义（合并成一个文件后，不再有 per-file include 兜底）。
        /// 同层按基名排序，保证发射确定。
        /// </summary>
        public static List<INamedTypeSymbol> OrderStructsForDefinition(IEnumerable<INamedTypeSymbol> structs)
        {
            var all = structs.ToList();
            var known = new HashSet<INamedTypeSymbol>(all, SymbolEqualityComparer.Default);
            string Key(INamedTypeSymbol s) => GetStructHeaderFileName(s);

            var deps = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
            foreach (var s in all)
            {
                var list = new List<INamedTypeSymbol>();
                var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                void Walk(ITypeSymbol type)
                {
                    if (type is IPointerTypeSymbol ptr) { Walk(ptr.PointedAtType); return; }
                    if (IsNativeHashMap(type) && type is INamedTypeSymbol map)
                    {
                        foreach (var arg in map.TypeArguments) Walk(arg);
                        return;
                    }
                    if (IsNativeHashSet(type) && type is INamedTypeSymbol set)
                    {
                        foreach (var arg in set.TypeArguments) Walk(arg);
                        return;
                    }
                    if (IsNativeQueueFamily(type) && type is INamedTypeSymbol queue)
                    {
                        foreach (var arg in queue.TypeArguments) Walk(arg);
                        return;
                    }
                    if (type is INamedTypeSymbol generic && generic.IsGenericType && IsEntJoyNativeContainerType(type))
                    {
                        foreach (var arg in generic.TypeArguments) Walk(arg);
                        return;
                    }
                    if (type is INamedTypeSymbol named && named.TypeKind == TypeKind.Struct)
                    {
                        if (SymbolEqualityComparer.Default.Equals(named, s) || !known.Contains(named)) return;
                        if (seen.Add(named)) list.Add(named);
                    }
                }
                foreach (var field in s.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                    Walk(field.Type);
                deps[s] = list;
            }

            var ordered = new List<INamedTypeSymbol>();
            var state = new Dictionary<INamedTypeSymbol, int>(SymbolEqualityComparer.Default); // 0=未访问 1=访问中 2=完成
            void Visit(INamedTypeSymbol s)
            {
                if (state.TryGetValue(s, out int st) && st != 0) return;
                state[s] = 1;
                if (deps.TryGetValue(s, out var list))
                    foreach (var d in list.OrderBy(Key, StringComparer.Ordinal)) Visit(d);
                state[s] = 2;
                ordered.Add(s);
            }
            foreach (var s in all.OrderBy(Key, StringComparer.Ordinal)) Visit(s);
            return ordered;
        }

        /// <summary>判断是否为内置非托管类型（基础类型或数学类型）</summary>
        public static bool IsBuiltinUnmanaged(ITypeSymbol type)
        {
            // 仅限值类型；string/object/array 等的 SpecialType != None 但非 unmanaged
            if (type.IsValueType && type.SpecialType != SpecialType.None) return true;
            for (var ns = type.ContainingNamespace; ns != null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
                if (ns.Name == "Mathematics" && ns.ContainingNamespace is { Name: "EntJoy" } parent
                    && parent.ContainingNamespace?.IsGlobalNamespace == true)
                    return true;
            return false;
        }

        public static string MapCSharpTypeToIspc(ITypeSymbol type)
        {
            if (type is IPointerTypeSymbol pointerType)
                return MapCSharpTypeToIspc(pointerType.PointedAtType) + " *";
            if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
                return MapCSharpTypeToIspc(underlying);

            // 引用字段（object/string/class）→ ISPC void* 8B 槽位（零填充，不应访问）
            if (type.IsReferenceType) return "void*";

            if (type is INamedTypeSymbol named && named.IsGenericType)
                return type.Name; // ISPC 无泛型，不应出现

            var ns = GetNamespace(type);
            if (ns == Config.NamespaceEntJoyMathematics)
                return type.Name; // float2, int2, uint2

            return type.SpecialType switch
            {
                SpecialType.System_Int32 => "int",
                SpecialType.System_UInt32 => "unsigned int",
                SpecialType.System_Int64 => "int64",
                SpecialType.System_UInt64 => "unsigned int64",
                SpecialType.System_Single => "float",
                SpecialType.System_Double => "double",
                SpecialType.System_Boolean => "bool",
                SpecialType.System_Byte => "unsigned int8",
                SpecialType.System_SByte => "int8",
                SpecialType.System_Int16 => "int16",
                SpecialType.System_UInt16 => "unsigned int16",
                SpecialType.System_Char => "unsigned int16",  // C# char=16bit
                SpecialType.System_Void => "void",
                _ => type.Name
            };
        }

        internal static string? GetNativeLayoutLimitation(INamedTypeSymbol type)
        {
            if (type.IsRefLikeType) return "a byref-like layout";
            var attributes = type.GetAttributes();
            if (attributes.Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InlineArrayAttribute"))
                return "an inline array";

            int pack = 0, size = 0;
            LayoutKind kind = LayoutKind.Sequential;
            var definition = type.OriginalDefinition;
            // 引用程序集将 StructLayout 和 FieldOffset 存入元数据表，GetAttributes() 不会返回它们。
            if (definition.MetadataToken != 0 && definition.ContainingModule.GetMetadata() is { } metadata)
            {
                var reader = metadata.GetMetadataReader();
                var record = reader.GetTypeDefinition((System.Reflection.Metadata.TypeDefinitionHandle)MetadataTokens.Handle(definition.MetadataToken));
                kind = (record.Attributes & TypeAttributes.LayoutMask) switch
                {
                    TypeAttributes.ExplicitLayout => LayoutKind.Explicit,
                    TypeAttributes.SequentialLayout => LayoutKind.Sequential,
                    _ => LayoutKind.Auto
                };
                if (kind == LayoutKind.Explicit)
                {
                    var fields = record.GetFields().Select(reader.GetFieldDefinition)
                        .Select(field => (Name: reader.GetString(field.Name), Offset: field.GetOffset()))
                        .Where(field => field.Offset >= 0);
                    return DescribeExplicitLayout(fields.Select(field => $"{field.Name} at offset {field.Offset}"));
                }
                var layout = record.GetLayout();
                pack = layout.PackingSize;
                size = layout.Size;
            }
            else if (attributes.FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == typeof(StructLayoutAttribute).FullName) is { } layout)
            {
                if (layout.ConstructorArguments.Length > 0)
                {
                    kind = layout.ConstructorArguments[0].Value switch
                    {
                        int value => (LayoutKind)value,
                        short value => (LayoutKind)value,
                        _ => LayoutKind.Sequential
                    };
                }
                if (kind == LayoutKind.Explicit)
                {
                    var fields = JobFacts.InstanceFields(type)
                        .SelectMany(field => field.GetAttributes()
                            .Where(attribute => attribute.AttributeClass?.ToDisplayString() == typeof(FieldOffsetAttribute).FullName
                                && attribute.ConstructorArguments.Length > 0)
                            .Select(attribute => $"{field.Name} at offset {attribute.ConstructorArguments[0].Value}"));
                    return DescribeExplicitLayout(fields);
                }
                foreach (var argument in layout.NamedArguments)
                {
                    if (argument.Key == nameof(StructLayoutAttribute.Pack) && argument.Value.Value is int packingSize)
                        pack = packingSize;
                    if (argument.Key == nameof(StructLayoutAttribute.Size) && argument.Value.Value is int classSize)
                        size = classSize;
                }
            }

            if (kind != LayoutKind.Sequential) return $"LayoutKind.{kind}";
            if (pack > 0 && pack < sizeof(long)) return $"Pack={pack}";
            if (size > 0) return $"Size={size}";
            var fixedBuffer = JobFacts.InstanceFields(type).FirstOrDefault(field => field.IsFixedSizeBuffer);
            return fixedBuffer == null ? null : $"a fixed buffer in field '{fixedBuffer.Name}'";

            static string DescribeExplicitLayout(IEnumerable<string> fields)
            {
                var offsets = string.Join(", ", fields);
                return offsets.Length == 0 ? "LayoutKind.Explicit" : $"LayoutKind.Explicit ({offsets})";
            }
        }

        /// <summary>全部用户结构体的 ISPC 定义（单文件单 guard）。顺序由 OrderStructsForDefinition 保证字段类型先定义。</summary>
        public static string GenerateIspcStructDefinitions(IReadOnlyList<INamedTypeSymbol> ordered)
        {
            var sb = new StringBuilder();
            // ISPC #include 是文本包含，多个 job .ispc 会重复包含本文件，guard 必须只有一层。
            sb.AppendLine("#ifndef __ENTJOY_ISPC_GENERATED_COMPONENTS_DEFINED");
            sb.AppendLine("#define __ENTJOY_ISPC_GENERATED_COMPONENTS_DEFINED");
            sb.AppendLine();

            // ISPC 没有命名空间与泛型：按简单名去重，同名类型（含泛型的不同实例）只发一份定义。
            var emitted = new HashSet<string>();
            foreach (var structSymbol in ordered)
            {
                if (!emitted.Add(structSymbol.Name)) continue;
                // 容器字段（如 NativeArray<T>）只在 C++ 侧有定义，ISPC 无法表示；整个结构体只有容器字段时跳过。
                var fields = structSymbol.GetMembers().OfType<IFieldSymbol>()
                    .Where(f => !f.IsStatic)
                    .Where(f => !(f.Type is INamedTypeSymbol fieldType && fieldType.IsGenericType))
                    .ToList();
                if (fields.Count == 0) continue;

                // 前置声明（用于自引用指针）
                sb.AppendLine($"struct {structSymbol.Name};");
                sb.AppendLine($"struct {structSymbol.Name} {{");
                foreach (var f in fields)
                    AppendAt(sb, 1, $"{MapCSharpTypeToIspc(f.Type)} {f.Name};");
                sb.AppendLine("};");
                sb.AppendLine();

                // 零值构造：C# `default` / `new T()` 的 ISPC 等价物。
                // ISPC 不支持 `T{}` / `(T){...}` 复合字面量（ispc 1.30 语法错），只能逐字段赋零后整体返回。
                sb.AppendLine($"static struct {structSymbol.Name} make_zero_{structSymbol.Name}() {{");
                AppendAt(sb, 1, $"struct {structSymbol.Name} r;");
                foreach (var f in fields)
                    AppendAt(sb, 1, $"r.{f.Name} = {ZeroValueExpr(f.Type)};");
                AppendAt(sb, 1, "return r;");
                sb.AppendLine("}");
                sb.AppendLine();
            }

            sb.AppendLine("#endif // __ENTJOY_ISPC_GENERATED_COMPONENTS_DEFINED");
            return sb.ToString();
        }

        /// <summary>构造某个类型的 ISPC 零值表达式（供 struct 零值构造使用）。</summary>
        private static string ZeroValueExpr(ITypeSymbol type)
        {
            if (type is IPointerTypeSymbol) return "0";
            if (type is INamedTypeSymbol namedType && namedType.IsGenericType) return "0"; // 容器字段不出现在 ISPC struct 中

            if (GetNamespace(type) == Config.NamespaceEntJoyMathematics)
            {
                return type.Name switch
                {
                    "float2" => "make_float2(0.f, 0.f)",
                    "int2" => "make_int2(0, 0)",
                    "uint2" => "make_uint2(0u, 0u)",
                    _ => "0"
                };
            }

            if (type.TypeKind == TypeKind.Struct && !IsBuiltinUnmanaged(type) && !IsEntJoyPredefinedType(type))
                return $"make_zero_{type.Name}()";

            return type.SpecialType == SpecialType.System_Boolean ? "false" : "0";
        }

        /// <summary>全部用户结构体的 C++ 定义（单头文件）。顺序由 OrderStructsForDefinition 保证字段类型先定义。</summary>
        public static string GenerateCppStructDefinitions(IReadOnlyList<INamedTypeSymbol> ordered)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#pragma once");
            sb.AppendLine();
            sb.AppendLine("#include \"NativeContainers.h\"");
            sb.AppendLine("#include \"NativeMath.h\"");
            sb.AppendLine("#include \"NativeEntityLookup.h\"");
            sb.AppendLine("#include <cstddef>");
            sb.AppendLine();

            var emittedCpp = new HashSet<string>();
            foreach (var structSymbol in ordered)
            {
                if (!emittedCpp.Add(structSymbol.ToDisplayString())) continue;
                var ns = structSymbol.ContainingNamespace?.ToDisplayString() ?? "";
                bool hasNs = !string.IsNullOrEmpty(ns) && ns != "<global namespace>";
                if (hasNs)
                    sb.AppendLine($"namespace {ns.Replace(".", "::")} {{");

                // 嵌套类型需要额外的外层类作用域 namespace（如 NativeEventJobTest）
                var containerParts = new Stack<string>();
                var containingType = structSymbol.ContainingType;
                while (containingType != null)
                {
                    containerParts.Push(containingType.Name);
                    containingType = containingType.ContainingType;
                }
                foreach (var part in containerParts)
                    sb.AppendLine($"namespace {part} {{");

                var cppStructName = SymbolHelper.GetCppStructName(structSymbol);
                sb.AppendLine($"struct {cppStructName} {{");
                var fields = JobFacts.FieldOffsets(structSymbol).ToArray();
                foreach (var (f, _, _) in fields)
                    AppendAt(sb, 1, $"{MapCSharpTypeToCpp(f.Type)} {f.Name};");
                sb.AppendLine("};");
                int size = CppJobGenerator.GetStructSizeRecursive(structSymbol);
                int alignment = CppJobGenerator.GetStructAlignmentRecursive(structSymbol);
                sb.AppendLine($"static_assert(sizeof({cppStructName}) == {size}, \"Size mismatch for {structSymbol.Name}: check struct layout\");");
                sb.AppendLine($"static_assert(alignof({cppStructName}) == {alignment}, \"Alignment mismatch for {structSymbol.Name}\");");
                foreach (var (field, offset, _) in fields)
                {
                    int width = CppJobGenerator.GetCSharpFieldSize(field.Type);
                    sb.AppendLine($"static_assert(offsetof({cppStructName}, {field.Name}) == {offset} && sizeof({cppStructName}::{field.Name}) == {width}, \"Layout mismatch for {structSymbol.Name}.{field.Name}\");");
                }

                foreach (var part in containerParts)
                    sb.AppendLine("}");
                if (hasNs)
                    sb.AppendLine("}");
                sb.AppendLine();
            }
            return sb.ToString();
        }

    }
}
