// ISPC 生成器共用的类型收集、include 闭包与源代码格式。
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
    /// <summary>
    /// ISPC 代码统一生成器（static partial）。
    /// 方法入口（静态方法 IMethodSymbol）见 IspcGenerator.Method.cs，
    /// 本文件保留共享辅助 + Job 入口（INamedTypeSymbol）。
    /// </summary>
    public static partial class IspcGenerator
    {
        private const string Indent = "    ";

        private static bool AppendIspcDataParallelLoop(StringBuilder sb, DataParallelLoop loop, string start, string bound, string body)
        {
            string disjoint = loop.DisjointRanges("uniform uint64");
            bool needsGuard = disjoint.Length != 0;
            int depth = needsGuard ? 2 : 1;
            if (needsGuard)
                CodeWriter.AppendAt(sb, 1, $"if ({disjoint}) {{");
            CodeWriter.AppendAt(sb, depth, $"foreach ({loop.Counter} = {start} ... {bound}) {{");
            AppendIspcBody(sb, body, depth + 1);
            CodeWriter.AppendAt(sb, depth, "}");
            if (needsGuard)
            {
                CodeWriter.AppendAt(sb, 2, "return;");
                CodeWriter.AppendAt(sb, 1, "}");
            }
            return !needsGuard;
        }

        // 共享内部类

        private static bool IsVectorType(string cppType)
        {
            var type = TextScan.HasPrefix(cppType, "const ") ? cppType.Substring(6) : cppType;
            return type is "EntJoy::Mathematics::float2" or "EntJoy::Mathematics::int2" or "EntJoy::Mathematics::uint2";
        }

        /// <summary>用户自定义 struct（非内置、非 EntJoy 预定义容器）。</summary>
        private static bool IsUserStructType(ITypeSymbol? type) =>
            type is { TypeKind: TypeKind.Struct } &&
            !NativeTranspiler.IsBuiltinUnmanaged(type) &&
            !NativeTranspiler.IsEntJoyPredefinedType(type);

        // 共享 ISPC 结构体生成

        private static void WriteIspcPreamble(StringBuilder sb, IEnumerable<string> extraIncludes)
        {
            sb.AppendLine("#include \"EntJoyCommon.ispc\"");
            foreach (var include in extraIncludes)
                sb.AppendLine($"#include \"{include}.ispc\"");
            sb.AppendLine();
        }

        // 字段提取 & include 收集（共享）

        private static List<(ITypeSymbol type, string name)> GetFieldsFromMethod(IMethodSymbol method)
            => method.Parameters.Select(p => (p.Type, p.Name)).ToList();

        private static List<(ITypeSymbol type, string name)> GetFieldsFromJob(INamedTypeSymbol jobStruct)
            => JobFacts.InstanceFields(jobStruct)
                .Select(f => (f.Type, f.Name))
                .ToList();

        private static HashSet<string> CollectIncludesFromFields(
            IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var includes = new HashSet<string>();
            foreach (var (type, _) in fields)
                CollectTypeInclude(type, includes);
            return includes;
        }

        private static void CollectTypeInclude(ITypeSymbol type, HashSet<string> includes)
        {
            if (type is IPointerTypeSymbol pointer)
            {
                CollectTypeInclude(pointer.PointedAtType, includes);
                return;
            }
            // NativeArray<T>/NativeList<T> 自身是 EntJoy 预定义类型（无头文件），
            // 但元素类型 T 是用户结构体，必须递归收集，否则 ISPC 侧 T 未声明。
            if (type is INamedTypeSymbol view && view.ContainingNamespace.ToDisplayString() == Config.NamespaceSystem
                && (view.Name == Config.Span || view.Name == Config.ReadOnlySpan))
            {
                foreach (var argument in view.TypeArguments) CollectTypeInclude(argument, includes);
                return;
            }
            if (type.Name == Config.ReadOnly && type.ContainingType is INamedTypeSymbol container
                && NativeTranspiler.IsEntJoyContainerNamed(container, Config.NativeArray))
            {
                foreach (var argument in container.TypeArguments) CollectTypeInclude(argument, includes);
                return;
            }
            if (NativeTranspiler.IsEntJoyNativeContainerType(type))
            {
                foreach (var arg in ((INamedTypeSymbol)type).TypeArguments)
                    CollectTypeInclude(arg, includes);
                return;
            }
            if (NativeTranspiler.IsEntJoyPredefinedType(type)) return;
            if (type.IsValueType && !NativeTranspiler.IsBuiltinUnmanaged(type))
                includes.Add(NativeTranspiler.GeneratedComponentsBaseName);
        }

        private static void AppendIspcBody(StringBuilder output, string code, int depth = 1)
        {
            using var reader = new StringReader(code);
            string padding = new string(' ', depth * Indent.Length);
            string? line;
            while ((line = reader.ReadLine()) != null)
                if (line.Length > 0) output.Append(padding).AppendLine(line);
        }

        private static HashSet<string> CollectMethodIncludes(IMethodSymbol method, Compilation compilation,
            IEnumerable<(ITypeSymbol type, string name)> fields)
        {
            var includes = CollectIncludesFromFields(fields);
            CollectTypeInclude(method.ReturnType, includes);
            foreach (var parameter in method.Parameters)
                if (!NativeTranspiler.IsEntityType(parameter.Type)
                    && parameter.Type.ToDisplayString() != Config.TypeArchetypeChunk
                    && parameter.Type.ToDisplayString() != "EntJoy.ECS.ChunkEnabledMask")
                    CollectTypeInclude(parameter.Type, includes);
            var syntax = SymbolHelper.GetMethodSyntax(method);
            if (syntax?.Body != null)
            {
                var model = compilation.GetSemanticModel(syntax.SyntaxTree);
                foreach (var local in syntax.Body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
                    if (model.GetTypeInfo(local.Declaration.Type).Type is ITypeSymbol type) CollectTypeInclude(type, includes);
            }
            foreach (var helper in CollectIspcHelperClosure(method, compilation)) includes.Add(GetIspcHelperFileName(helper));
            return includes;
        }
    }
}
