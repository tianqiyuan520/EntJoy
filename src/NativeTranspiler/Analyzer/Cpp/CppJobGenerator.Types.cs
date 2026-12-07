using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeTranspiler.Analyzer.Common;
using System;

namespace NativeTranspiler.Analyzer
{
    public static partial class CppJobGenerator
    {

        internal static int FindChunkRequiredTypeIndex(
            IReadOnlyList<INamedTypeSymbol> requiredTypes, ITypeSymbol componentType)
        {
            for (int index = 0; index < requiredTypes.Count; index++)
                if (SymbolEqualityComparer.Default.Equals(requiredTypes[index], componentType))
                    return index;
            return -1;
        }

        public static List<INamedTypeSymbol> CollectChunkNativeArrayTypes(INamedTypeSymbol jobStruct, Compilation compilation)
            => CollectChunkNativeArrayTypes(jobStruct, compilation, null);

        internal static List<INamedTypeSymbol> CollectChunkNativeArrayTypes(INamedTypeSymbol jobStruct,
            Compilation compilation, HashSet<int>? writableColumns)
        {
            var result = new List<INamedTypeSymbol>();
            void AddColumn(INamedTypeSymbol componentType, bool writable)
            {
                int index = FindChunkRequiredTypeIndex(result, componentType);
                if (index < 0)
                {
                    index = result.Count;
                    result.Add(componentType);
                }
                if (writable) writableColumns?.Add(index);
            }

            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            if (executeMethod == null) return result;
            if (IsEntityJob(jobStruct))
            {
                foreach (var parameter in executeMethod.Parameters)
                    if (parameter.Type is INamedTypeSymbol componentType && !NativeTranspiler.IsEntityType(componentType))
                        AddColumn(componentType, parameter.RefKind is RefKind.Ref or RefKind.Out);
                return result;
            }

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return result;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var invocation in methodSyntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol methodSymbol)
                    continue;
                if (methodSymbol.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk)
                    continue;
                bool arrayAccess = Config.IsChunkArrayAccess(methodSymbol.Name);
                if (!arrayAccess && methodSymbol.Name != Config.GetEnableBitMapPtr) continue;
                if (methodSymbol.TypeArguments.Length == 0 || methodSymbol.TypeArguments[0] is not INamedTypeSymbol componentType)
                    continue;
                AddColumn(componentType, arrayAccess && !Config.IsReadOnlyChunkArrayAccess(methodSymbol.Name));
            }
            return result;
        }

        /// <summary>检测 Execute 是否使用原生事件缓冲。</summary>
        public static bool JobUsesSendEvent(INamedTypeSymbol jobStruct, Compilation compilation)
            => CollectSendEventTypes(jobStruct, compilation).Count != 0;

        public static List<INamedTypeSymbol> CollectSharedComponentTypes(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var result = new List<INamedTypeSymbol>();
            if (IsEntityJob(jobStruct)) return result;  // IJobEntity 不通过 chunk 参数读 shared（走 job 字段）

            var executeMethod = SymbolHelper.FindExecuteMethod(jobStruct);
            var methodSyntax = executeMethod == null ? null : SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return result;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var invocation in methodSyntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol methodSymbol)
                    continue;
                if (methodSymbol.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk ||
                    methodSymbol.Name != Config.GetSharedComponent ||
                    methodSymbol.TypeArguments.Length != 1)
                    continue;
                if (methodSymbol.TypeArguments[0] is not INamedTypeSymbol sharedType)
                    continue;
                if (!result.Any(t => SymbolEqualityComparer.Default.Equals(t, sharedType)))
                    result.Add(sharedType);
            }
            return result;
        }

        internal static List<string> CollectJobStructIncludes(INamedTypeSymbol jobStruct, Compilation compilation)
        {
            var includes = new HashSet<string>();
            void AddType(ITypeSymbol type)
            {
                if (NativeTranspiler.IsReadOnlyNativeArray(type))
                {
                    AddType(NativeTranspiler.GetContainerElementType(type));
                    return;
                }
                if (type is IPointerTypeSymbol ptr)
                {
                    AddType(ptr.PointedAtType);
                    return;
                }
                // 泛型：先递归模板实参（EntJoy 侧泛型如 NativeComponentLookup<T> 自身由框架头提供，
                // 但实参是用户结构体时必须有头文件 —— 例如体内 `T* p = …` 会写全限定名 T*）。
                if (type is INamedTypeSymbol generic && generic.IsGenericType)
                {
                    foreach (var arg in generic.TypeArguments)
                        AddType(arg);
                    if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                        return;
                }
                if (type is INamedTypeSymbol namedType &&
                    type.TypeKind == TypeKind.Struct &&
                    !NativeTranspiler.IsBuiltinUnmanaged(type) &&
                    !NativeTranspiler.IsEntJoyPredefinedType(type))
                {
                    includes.Add(NativeTranspiler.GeneratedComponentsBaseName);
                }
            }

            foreach (var field in jobStruct.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                AddType(field.Type);
            foreach (var type in CollectChunkNativeArrayTypes(jobStruct, compilation))
                AddType(type);
            // SharedComponent 类型头文件（blittable，GetSharedComponent<T>() 用）
            foreach (var type in CollectSharedComponentTypes(jobStruct, compilation))
                AddType(type);
            // SendEvent 事件类型头文件
            foreach (var type in CollectSendEventTypes(jobStruct, compilation))
                AddType(type);

            return includes.OrderBy(x => x).ToList();
        }

        /// <summary>按 Execute 里的调用顺序分配事件缓冲的索引。</summary>
        public static List<INamedTypeSymbol> CollectSendEventTypes(INamedTypeSymbol jobStruct, Compilation compilation)
            => CollectSendEventTypes(jobStruct, compilation, null);

        private static List<INamedTypeSymbol> CollectSendEventTypes(INamedTypeSymbol jobStruct, Compilation compilation,
            List<Diagnostic>? diagnostics)
        {
            var execute = SymbolHelper.FindExecuteMethod(jobStruct);
            var syntax = execute == null ? null : SymbolHelper.GetMethodSyntax(execute);
            return syntax?.Body == null
                ? new List<INamedTypeSymbol>()
                : CollectSendEventTypes(compilation.GetSemanticModel(syntax.SyntaxTree), syntax.Body, diagnostics);
        }

        internal static List<INamedTypeSymbol> CollectSendEventTypes(SemanticModel model, BlockSyntax? body,
            List<Diagnostic>? diagnostics = null)
        {
            var types = new List<INamedTypeSymbol>();
            if (body == null) return types;
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var invocation in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var type = GetSendEventType(model, invocation);
                if (type == null) continue;
                if (!NativeTranspileValidator.IsUnmanagedType(type))
                    diagnostics?.Add(Diagnostic.Create(NativeTranspileValidator.ManagedEventTypeError, invocation.GetLocation(), type.Name));
                else if (seen.Add(type)) types.Add(type);
            }
            return types;
        }

        internal static INamedTypeSymbol? GetSendEventType(SemanticModel model, InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText != Config.SendEvent)
                return null;
            if (invocation.Expression is SimpleNameSyntax name && name.Identifier.ValueText != Config.SendEvent)
                return null;

            if (model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method && method.Name == Config.SendEvent
                && method.TypeArguments.Length == 1 && method.ContainingType.ToDisplayString() is Config.TypeSystemAPI or Config.TypeWorld)
                return method.TypeArguments[0] as INamedTypeSymbol;
            return null;
        }
    }
}
