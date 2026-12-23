using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;


using static NativeTranspiler.Analyzer.Common.CodeWriter;

namespace NativeTranspiler.Analyzer
{
    public static partial class BindingsGenerator
    {

        // 显式逐字段写入原生上下文。

        /// <summary>
        /// 计算 Job 结构体所有实例字段在 C++ context 布局下的偏移（与 CppJobGenerator.CalculateFieldOffset 同源），
        /// 并把字段递归展开成"叶子"（含 GC 引用的非 blittable struct 也递归：值子字段显式写、引用槽零填充）。
        /// 叶子：type==null 表示引用槽（8B 零填充，C++ 侧为 void*，Execute 不应访问）。
        /// 返回 (叶子列表, 是否全部支持, 总大小)。
        /// </summary>
        private static (List<(string accessor, int offset, ITypeSymbol type)> leaves, bool explicitOk, int totalSize) ComputeJobFieldMarshal(INamedTypeSymbol jobStruct)
        {
            var leaves = new List<(string accessor, int offset, ITypeSymbol type)>();
            int running = 0;
            foreach (var (field, off, end) in JobFacts.FieldOffsets(jobStruct))
            {
                running = end;
                if (field.Type.IsReferenceType)
                {
                    leaves.Add(("", off, null));   // 顶层引用字段 -> void* 槽零填充
                    continue;
                }
                if (!CollectLeaves(leaves, field.Name, field.Type, off)) return (leaves, false, running);
            }
            return (leaves, true, CppJobGenerator.GetStructSizeRecursive(jobStruct));
        }

        /// <summary>递归展开字段为叶子：容器/指针/标量/枚举/blittable struct 为单叶子；非 blittable struct 递归（引用子字段 → 零填充槽）。</summary>
        private static bool CollectLeaves(List<(string accessor, int offset, ITypeSymbol type)> leaves,
            string accessor, ITypeSymbol type, int offset)
        {
            if (type is IPointerTypeSymbol) { leaves.Add((accessor, offset, type)); return true; }
            if (NativeTranspiler.IsNativeHashMap(type)) { leaves.Add((accessor, offset, type)); return true; }
            if (NativeTranspiler.IsNativeHashSet(type)) { leaves.Add((accessor, offset, type)); return true; }
            if (NativeTranspiler.IsNativeQueueFamily(type)) { leaves.Add((accessor, offset, type)); return true; }
            if (NativeTranspiler.IsEntJoyNativeContainerType(type)) { leaves.Add((accessor, offset, type)); return true; }
            if (type.TypeKind == TypeKind.Enum) { leaves.Add((accessor, offset, type)); return true; }
            var st = type.SpecialType;
            if (st is SpecialType.System_Single or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Boolean)
            { leaves.Add((accessor, offset, type)); return true; }
            if (type is INamedTypeSymbol nts && nts.IsValueType)
            {
                if (IsBlittableStruct(nts)) { leaves.Add((accessor, offset, type)); return true; }
                foreach (var (f, subOff, _) in JobFacts.FieldOffsets(nts))
                {
                    if (f.Type.IsReferenceType)
                    {
                        leaves.Add(("", offset + subOff, null));   // 引用槽：8B 零填充（C++ 为 void*，Execute 不应访问）
                        continue;
                    }
                    string child = accessor.Length == 0 ? f.Name : accessor + "." + f.Name;
                    if (!CollectLeaves(leaves, child, f.Type, offset + subOff)) return false;
                }
                return true;
            }
            return false;
        }

        /// <summary>检查字段及嵌套值类型能否直接复制到原生内存。</summary>
        private static bool IsBlittableStruct(INamedTypeSymbol structType)
        {
            if (NativeTranspiler.IsNativeHashMap(structType) || NativeTranspiler.IsNativeHashSet(structType)) return false;
            foreach (var member in JobFacts.InstanceFields(structType))
            {
                if (member.Type is IPointerTypeSymbol) continue;
                if (member.Type.TypeKind == TypeKind.Enum) continue;
                var st = member.Type.SpecialType;
                if (st is SpecialType.System_Single or SpecialType.System_Int32
                    or SpecialType.System_UInt32 or SpecialType.System_Boolean
                    or SpecialType.System_Int64 or SpecialType.System_UInt64
                    or SpecialType.System_Double or SpecialType.System_Byte
                    or SpecialType.System_SByte or SpecialType.System_Int16
                    or SpecialType.System_UInt16 or SpecialType.System_Char) continue;
                if (member.Type is INamedTypeSymbol nested && nested.IsValueType)
                {
                    if (IsBlittableStruct(nested)) continue;
                    return false;
                }
                return false;   // 引用类型/其他 -> 非 blittable
            }
            return true;
        }

        /// <summary>生成逐字段显式写入语句：{srcExpr}.{accessor} 写到 {dstExpr} + 偏移（不依赖 struct 运行时布局）。</summary>
        /// <summary>字段名前缀：把 job 字段访问路径变成合法的 C# 标识符（a.b → a_b）。</summary>
        private static string LayoutConstantName(string accessor)
            => "__ctx_" + accessor.Replace('.', '_').Replace('[', '_').Replace(']', '_');

        /// <summary>
        /// 为本次写入用到的每个偏移发一个具名常量：写入语句里不再出现裸数字，
        /// C++ 侧 __Ctx_&lt;namespace&gt;_&lt;Job&gt; 的 static_assert 用的是同一组数值。
        /// </summary>
        /// <summary>为每个被写入的字段发一个具名偏移常量（同一方法内只发一次）。</summary>
        private static void EmitOffsetConstants(StringBuilder sb,
            List<(string accessor, int offset, ITypeSymbol type)> leaves)
        {
            var seen = new HashSet<string>();
            foreach (var (accessor, off, _) in leaves)
            {
                string name = LayoutConstantName(accessor);
                if (!seen.Add(name)) continue;
                AppendAt(sb, 3, $"const int {name} = {off};");
            }
        }

        private static void EmitExplicitFieldWrites(StringBuilder sb,
            List<(string accessor, int offset, ITypeSymbol type)> leaves, string dstExpr, string srcExpr)
        {
            foreach (var (accessor, off, type) in leaves)
            {
                if (type == null)
                {
                    // 引用槽（object/string 等）以 8B 零填充（C++ 侧为 void*，Execute 不应访问）。
                    AppendAt(sb, 3, $"*((long*)({dstExpr} + {LayoutConstantName(accessor)})) = 0;");
                    continue;
                }
                if (NativeTranspiler.IsNativeQueueFamily(type))
                {
                    // 队列字段仅复制 32 字节 NativeArray 头引用；C++ 视图不可写、不可扩容/释放。
                    AppendAt(sb, 3, $"*((NativeArray<int>*)({dstExpr} + {LayoutConstantName(accessor)})) = Unsafe.As<{type.ToDisplayString()}, NativeArray<int>>(ref Unsafe.AsRef(in {srcExpr}.{accessor}));");
                }
                else if (NativeTranspiler.IsNativeHashMap(type) || NativeTranspiler.IsNativeHashSet(type))
                {
                    string leaf = LayoutConstantName(accessor);
                    AppendAt(sb, 3, $"*((void**)({dstExpr} + {leaf})) = (void*){srcExpr}.{accessor}.GetUnsafeEntriesPtr();");
                    AppendAt(sb, 3, $"*((int*)({dstExpr} + {leaf} + 8)) = {srcExpr}.{accessor}.Capacity;");
                    AppendAt(sb, 3, $"*((int*)({dstExpr} + {leaf} + 12)) = {srcExpr}.{accessor}.Count;");
                    AppendAt(sb, 3, $"*((long*)({dstExpr} + {leaf} + 16)) = 0;");
                    AppendAt(sb, 3, $"*((long*)({dstExpr} + {leaf} + 24)) = 0;");
                }
                else if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeArray))
                    {
                        // NativeArray：显式写 buffer@off / length@off+8（与 Adapter 读取一致）
                        string getter = NativeTranspiler.IsReadOnlyNativeArray(type) ? "GetUnsafeReadOnlyPtr" : "GetUnsafePtr";
                        AppendAt(sb, 3, $"*((void**)({dstExpr} + {LayoutConstantName(accessor)})) = (void*){srcExpr}.{accessor}.{getter}();");
                        AppendAt(sb, 3, $"*((int*)({dstExpr} + {LayoutConstantName(accessor)} + CtxLengthOffset)) = {srcExpr}.{accessor}.Length;");
                    }
                    else if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList))
                    {
            // NativeList：_listData（UnsafeList*，堆上稳定）在偏移 0，C++ 解引用读取。
                        AppendAt(sb, 3, $"*((void**)({dstExpr} + {LayoutConstantName(accessor)})) = (void*){srcExpr}.{accessor}.GetListData();");
                    }
                    else // UnsafeList（值字段）：C++ 侧按 ptr+length 读取（与 NativeArray 一致），Capacity/Allocator 不跨边界
                    {
                        AppendAt(sb, 3, $"*((void**)({dstExpr} + {LayoutConstantName(accessor)})) = (void*){srcExpr}.{accessor}.Ptr;");
                        AppendAt(sb, 3, $"*((int*)({dstExpr} + {LayoutConstantName(accessor)} + CtxLengthOffset)) = {srcExpr}.{accessor}.Length;");
                    }
                }
                else if (type is IPointerTypeSymbol)
                {
                    // 指针字段：写指针值（同一进程地址空间，C++ 直接解引用；指向内存须非托管/固定且在 Job 期间存活）。
                    AppendAt(sb, 3, $"*((void**)({dstExpr} + {LayoutConstantName(accessor)})) = (void*){srcExpr}.{accessor};");
                }
                else if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumSym)
                {
                    // 按底层类型写满对应字节数（byte/short/int/long…），与 CppJobAbi 的枚举 size=underlying 一致；
                    // 否则 : long 枚举只写 4 字节，C++ 侧按 8 字节解引用读到垃圾高半部。
                    string underlying = enumSym.EnumUnderlyingType.SpecialType switch
                    {
                        SpecialType.System_Byte => "byte",
                        SpecialType.System_SByte => "sbyte",
                        SpecialType.System_Int16 => "short",
                        SpecialType.System_UInt16 => "ushort",
                        SpecialType.System_Int32 => "int",
                        SpecialType.System_UInt32 => "uint",
                        SpecialType.System_Int64 => "long",
                        SpecialType.System_UInt64 => "ulong",
                        _ => "int"
                    };
                    AppendAt(sb, 3, $"*(({underlying}*)({dstExpr} + {LayoutConstantName(accessor)})) = ({underlying}){srcExpr}.{accessor};");
                }
                else if (type.SpecialType == SpecialType.System_Single)
                {
                    AppendAt(sb, 3, $"*((float*)({dstExpr} + {LayoutConstantName(accessor)})) = {srcExpr}.{accessor};");
                }
                else if (type.SpecialType == SpecialType.System_Int32)
                {
                    AppendAt(sb, 3, $"*((int*)({dstExpr} + {LayoutConstantName(accessor)})) = {srcExpr}.{accessor};");
                }
                else if (type.SpecialType == SpecialType.System_UInt32)
                {
                    AppendAt(sb, 3, $"*((uint*)({dstExpr} + {LayoutConstantName(accessor)})) = {srcExpr}.{accessor};");
                }
                else if (type.SpecialType == SpecialType.System_Boolean)
                {
                    AppendAt(sb, 3, $"*((byte*)({dstExpr} + {LayoutConstantName(accessor)})) = (byte)({srcExpr}.{accessor} ? 1 : 0);");
                }
                else
                {
                    // blittable 值 struct（float2/用户纯值结构等）：Unsafe.Write 直写（blittable 且 Sequential 生效）。
                    AppendAt(sb, 3, $"System.Runtime.CompilerServices.Unsafe.Write((void*)({dstExpr} + {LayoutConstantName(accessor)}), {srcExpr}.{accessor});");
                }
            }
        }

        /// <summary>
        /// 生成 Job 字段显式写入器（chunk 路径 CreateChunkContextBlock 用）。
        /// 以类型化 ref 读取逻辑字段值（布局无关），显式写到 C++ context 偏移。
        /// </summary>
        private static void GenerateJobFieldWriterMethod(StringBuilder sb, INamedTypeSymbol jobStruct)
        {
            var (marshalled, explicitOk, size) = ComputeJobFieldMarshal(jobStruct);
            if (!explicitOk) return;   // 含不支持字段：不注册，chunk 路径回退裸拷贝。
            string jobTypeName = jobStruct.ToDisplayString();
            AppendAt(sb, 2, $"internal const int {BindingsNames.ContextSize(jobStruct)} = {size};");
            AppendAt(sb, 2, $"internal static void {BindingsNames.WriteJobFields(jobStruct)}(byte* dst, ref {jobTypeName} job)");
            AppendAt(sb, 2, "{");
            EmitOffsetConstants(sb, marshalled);
            EmitExplicitFieldWrites(sb, marshalled, "dst", "job");
            AppendAt(sb, 2, "}");
            sb.AppendLine();
        }
    }
}
