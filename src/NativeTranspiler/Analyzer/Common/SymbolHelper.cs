using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using EntJoy.Analyzer;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public static class SymbolHelper
    {
        // 有来源的改写节点回到原树查询；新建节点由调用方的变量表解析。
        public static ISymbol? GetBoundSymbol(SemanticModel model, SyntaxNode node)
            => SourceSyntax.Original(model, node) is SyntaxNode source && source.RawKind == node.RawKind
                ? model.GetSymbolInfo(source).Symbol : null;

        public static ITypeSymbol? GetBoundType(SemanticModel model, SyntaxNode node)
            => SourceSyntax.Original(model, node) is SyntaxNode source ? model.GetTypeInfo(source).Type : null;

        // C++/ISPC 保留关键字，用作标识符时会编译错误
        private static readonly HashSet<string> CppKeywords = new()
        {
            "alignas", "alignof", "and", "and_eq", "asm", "auto", "bitand", "bitor",
            "bool", "break", "case", "catch", "char", "class", "compl", "const",
            "constexpr", "const_cast", "continue", "decltype", "default", "delete",
            "do", "double", "dynamic_cast", "else", "enum", "explicit", "export",
            "extern", "false", "float", "for", "friend", "goto", "if", "inline",
            "int", "long", "mutable", "namespace", "new", "noexcept", "not", "not_eq",
            "nullptr", "operator", "or", "or_eq", "override", "private", "protected",
            "public", "register", "reinterpret_cast", "return", "short", "signed",
            "sizeof", "static", "static_cast", "struct", "switch", "template", "this",
            "throw", "true", "try", "typedef", "typeid", "typename", "union",
            "unsigned", "using", "virtual", "void", "volatile", "wchar_t", "while",
            "xor", "xor_eq", "int8_t", "int16_t", "int32_t", "int64_t",
            "uint8_t", "uint16_t", "uint32_t", "uint64_t", "size_t", "ptrdiff_t"
        };

        /// <summary>
        /// 判断接口是否确为 EntJoy.JobSystem 命名空间下的 Job 接口。
        /// 命名空间 + 名字双校验，避免与用户自定义同名接口（如自己的 IJobChunk）歧义。
        /// </summary>
        public static bool IsEntJoyJobInterface(INamedTypeSymbol interfaceSymbol, string name)
        {
            if (interfaceSymbol.Name != name) return false;
            var ns = interfaceSymbol.ContainingNamespace?.ToDisplayString();
            // IJobChunk / IJobEntity 定义在 EntJoy.ECS 命名空间，其余 Job 接口在 EntJoy.JobSystem
            if (name == Config.IJobChunk || name == Config.IJobEntity)
                return ns == Config.NamespaceEntJoyECS;
            return ns == Config.NamespaceEntJoyJobSystem;
        }

        /// <summary>选择唯一 Execute 入口；没有入口或存在多个候选时返回 null，调用方按无效 Job 处理。</summary>
        public static IMethodSymbol? FindExecuteMethod(INamedTypeSymbol jobStruct)
        {
            var selection = ExecuteMethodSelector.Select(jobStruct, Config.Execute);
            return selection.Ambiguous ? null : selection.Method;
        }

        public static MethodDeclarationSyntax? GetMethodSyntax(IMethodSymbol methodSymbol)
        {
            var syntaxRef = methodSymbol.DeclaringSyntaxReferences.FirstOrDefault();
            return syntaxRef?.GetSyntax() as MethodDeclarationSyntax;
        }

        public static BlockSyntax? GetMethodBody(IMethodSymbol methodSymbol)
        {
            var methodSyntax = GetMethodSyntax(methodSymbol);
            return methodSyntax?.Body;
        }

        public static string BuildFullTypePath(INamedTypeSymbol? typeSymbol)
        {
            if (typeSymbol == null) return "";
            var parts = new Stack<string>();
            var current = typeSymbol;
            while (current != null)
            {
                parts.Push(current.Name);
                current = current.ContainingType;
            }
            return string.Join(".", parts);
        }

        // 闭合泛型实例各自生成定义；按完整签名生成稳定后缀，区分不同类型实参。
        internal static string GetSpecializationSuffix(ISymbol symbol)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
            return "__" + BitConverter.ToString(hash, 0, 16).Replace("-", "").ToLowerInvariant();
        }

        internal static string GetCppStructName(INamedTypeSymbol type)
            => type.Name + (type.IsGenericType ? GetSpecializationSuffix(type) : "");

        /// <summary>
        /// 将 C# 标识符转为安全的 C++/ISPC 标识符。
        /// 处理：首数字前缀 _、C++ 关键字后缀 _、Unicode 转 ASCII、空输入
        /// </summary>
        /// <summary>
        /// 命名空间在导出名里的记号：全局命名空间用 `g`，其余用 sanitize 后的全名。
        /// 全局命名空间 `ToDisplayString()` 是 `&lt;global namespace&gt;`，直接 sanitize 会把
        /// 尖括号和空格变成下划线（`_global_namespace_`），既长又带空段。
        /// </summary>
        internal static string NamespaceToken(INamespaceSymbol? ns)
            => ns == null || ns.IsGlobalNamespace ? "g" : Sanitize(ns.ToDisplayString());

        /// <summary>把连续下划线压成一个，避免拼接出的空段。</summary>
        internal static string CollapseUnderscores(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char ch in name)
            {
                if (ch == '_' && sb.Length > 0 && sb[sb.Length - 1] == '_') continue;
                sb.Append(ch);
            }
            return sb.ToString();
        }

        public static string Sanitize(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "_empty";

            var sb = new StringBuilder(input.Length);
            foreach (char ch in input)
            {
                // 仅保留 ASCII 字母数字和下划线
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
                    sb.Append(ch);
                else
                    sb.Append('_');
            }

            string result = sb.ToString();

            // 首字符不能是数字
            if (result.Length > 0 && result[0] >= '0' && result[0] <= '9')
                result = "_" + result;

            // 不能是 C++ 保留关键字
            if (result.Length > 0 && CppKeywords.Contains(result))
                result = result + "_";

            // 不能是空标识符（全部被替换为 _ 的情况）
            if (result.All(c => c == '_'))
                result = result + "_id";

            return result;
        }
    }
}
