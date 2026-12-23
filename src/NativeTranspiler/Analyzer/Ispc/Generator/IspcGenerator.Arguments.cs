// IspcGenerator.cs — 统一 ISPC 代码生成器
//   合并了原 IspcMethodGenerator.cs + IspcJobGenerator.cs 的功能，
//   共享 NativeList 上下文结构、类型转换、回调生成等逻辑。
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer.Common
{
    public static partial class IspcGenerator
    {

        // 参数列表构建（共享）

        /// <summary>
        /// 为 ISPC 函数构建参数列表。
        /// 支持两种调用者：静态方法 (IMethodSymbol) 和 Job 结构体 (INamedTypeSymbol)。
        /// </summary>
        private static string BuildIspcParamList(
            IEnumerable<(ITypeSymbol type, string name)> fields,
            bool includeStartCount,
            string? resultType = null)
        {
            var pars = new StringBuilder();
            if (includeStartCount)
                pars.Append("uniform int __startIndex, uniform int __count");

            AppendIspcFieldParameters(pars, fields, ",\n    ");
            if (resultType != null)
            {
                if (pars.Length > 0) pars.Append(",\n    ");
                pars.Append($"uniform {resultType} * uniform __result_ptr");
            }
            return pars.ToString();
        }

        private static void AppendIspcFieldParameters(StringBuilder parameters,
            IEnumerable<(ITypeSymbol type, string name)> fields, string separator)
        {
            foreach (var (type, name) in fields)
            {
                if (parameters.Length > 0) parameters.Append(separator);
                if (UsesIspcReadOnlyHandle(type))
                    parameters.Append($"uniform int32* uniform {name}_handle");
                else if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList))
                        parameters.Append($"uniform __EntJoyListView* uniform {name}");
                    else
                    {
                        var element = NativeTranspiler.GetContainerElementType(type);
                        var ispcElement = IspcTypeMapper.FromCpp(NativeTranspiler.MapCSharpTypeToCpp(element));
                        string qualifier = NativeTranspiler.IsReadOnlyNativeArray(type) ? "const " : "";
                        parameters.Append($"uniform {qualifier}{ispcElement} {name}_ptr[], uniform int {name}_length");
                    }
                }
                else if (type is IPointerTypeSymbol pointer)
                {
                    var element = NativeTranspiler.MapCSharpTypeToCpp(pointer.PointedAtType);
                    parameters.Append($"{IspcTypeMapper.PointerTo(element, uniformAddress: true)} {name}_ptr");
                }
                else
                {
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                    parameters.Append($"uniform {IspcTypeMapper.FromCpp(cppType)} * uniform {name}_ptr");
                }
            }
        }

        private static string BuildIspcCallArgs(IEnumerable<(ITypeSymbol type, string name)> fields, bool includeStartCount)
        {
            var args = new StringBuilder();
            if (includeStartCount)
                args.Append("__startIndex, __count");
            bool first = !includeStartCount;
            foreach (var (type, name) in fields)
            {
                if (!first) args.Append(", ");
                first = false;
                if (UsesIspcReadOnlyHandle(type))
                    args.Append($"{name}_handle");
                else if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                    args.Append(NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList) ? name : $"{name}_ptr, {name}_length");
                else
                    args.Append($"{name}_ptr");
            }
            return args.ToString();
        }

        /// <summary>
        /// 构建 C++ Wrapper 的参数列表（供 wrapper.cpp 使用）。
        /// </summary>
        private static string BuildCppWrapperParamList(
            IEnumerable<(ITypeSymbol type, string name)> fields,
            bool includeStartCount)
        {
            var pars = new StringBuilder();
            if (includeStartCount)
                pars.Append("int __startIndex, int __count");

            foreach (var (type, name) in fields)
            {
                if (pars.Length > 0) pars.Append(", ");
                if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList))
                    {
                        var elemType = NativeTranspiler.GetContainerElementType(type);
                        var cppElem = NativeTranspiler.MapCSharpTypeToCpp(elemType);
                        pars.Append($"EntJoy::Collections::UnsafeList<{cppElem}>* {name}_listData");
                    }
                    else
                    {
                        var elemType = NativeTranspiler.GetContainerElementType(type);
                        var cppElem = NativeTranspiler.MapCSharpTypeToCpp(elemType);
                        string qualifier = NativeTranspiler.IsReadOnlyNativeArray(type) ? "const " : "";
                        pars.Append($"{qualifier}{cppElem}* {name}_ptr, int {name}_length");
                    }
                }
                else if (type is IPointerTypeSymbol)
                {
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                    pars.Append($"{cppType} {name}_ptr");
                }
                else
                {
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                    pars.Append($"{cppType}* {name}_ptr");
                }
            }
            return pars.ToString();
        }

        private static string BuildIspcCallArgsForWrapper(
            IEnumerable<(ITypeSymbol type, string name)> fields,
            bool includeStartCount)
        {
            var args = new StringBuilder();
            if (includeStartCount)
                args.Append("__startIndex, __count");
            bool first = !includeStartCount;
            foreach (var (type, name) in fields)
            {
                if (!first) args.Append(", ");
                first = false;
                if (UsesIspcReadOnlyHandle(type))
                    args.Append($"{name}_handle");
                else if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                {
                    if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList))
                        args.Append($"&{name}_ctx");
                    else
                    {
                        var elemType = NativeTranspiler.GetContainerElementType(type);
                        var cppElem = NativeTranspiler.MapCSharpTypeToCpp(elemType);
                        if (IsVectorType(cppElem))
                        {
                            var ispcType = IspcTypeMapper.FromCpp(cppElem);
                            args.Append($"reinterpret_cast<{(NativeTranspiler.IsReadOnlyNativeArray(type) ? "const " : "")}ispc::{ispcType}*>({name}_ptr), {name}_length");
                        }
                        else if (IsUserStructType(elemType))
                            args.Append($"reinterpret_cast<{(NativeTranspiler.IsReadOnlyNativeArray(type) ? "const " : "")}ispc::{elemType.Name}*>({name}_ptr), {name}_length");
                        else
                            args.Append($"{name}_ptr, {name}_length");
                    }
                }
                else if (type is IPointerTypeSymbol ptrType)
                {
                    // 用户 struct 在 ISPC 侧是 ispc::T（与 C++ 的 Namespace::T 同名不同类型），必须 reinterpret_cast
                    args.Append(IsUserStructType(ptrType.PointedAtType)
                        ? $"reinterpret_cast<ispc::{ptrType.PointedAtType.Name}*>({name}_ptr)"
                        : $"{name}_ptr");
                }
                else
                {
                    var cppType = NativeTranspiler.MapCSharpTypeToCpp(type);
                    if (IsVectorType(cppType))
                    {
                        var ispcType = IspcTypeMapper.FromCpp(cppType);
                        args.Append($"reinterpret_cast<ispc::{ispcType}*>({name}_ptr)");
                    }
                    else if (IsUserStructType(type))
                        args.Append($"reinterpret_cast<ispc::{type.Name}*>({name}_ptr)");
                    else
                        args.Append($"{name}_ptr");
                }
            }
            return args.ToString();
        }

        private static string BuildCppListViews(IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var sb = new StringBuilder();
            foreach (var (type, name) in fields)
                if (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList))
                    AppendCppListView(sb, name, name + "_listData");
            return sb.ToString();
        }

        private static void AppendCppListView(StringBuilder sb, string name, string listData) =>
            sb.AppendLine($"    auto {name}_ctx = EntJoy::Collections::MakeIspcListView<ispc::__EntJoyListView>({listData});");

    }
}
