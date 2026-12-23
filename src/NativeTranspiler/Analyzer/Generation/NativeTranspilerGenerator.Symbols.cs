using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class NativeTranspilerGenerator
    {
        // 辅助方法（委托到 AttributeHelper）
        private static NativeTranspiler.IspcMathLib GetMathLib(ISymbol symbol, INamedTypeSymbol? attrSymbol)
            => AttributeHelper.GetMathLib(symbol, attrSymbol);

        private static bool HasFastCppMathLib(ISymbol symbol, INamedTypeSymbol? attrSymbol)
            => AttributeHelper.HasFastCppMathLib(symbol, attrSymbol);


        /// <summary>
        /// 收集 Job Execute 方法体内调用的同程序集静态方法（作为依赖生成其 C++ 定义）。
        /// 与 CollectMethodDependencies 的区别：Execute 自身不加入 collected（它不是独立函数），
        /// 只把其调用的静态方法递归收进依赖集。
        /// </summary>
        private static void CollectJobExecuteDependencies(
            INamedTypeSymbol job, Compilation compilation,
            HashSet<IMethodSymbol> collected, List<Diagnostic> allErrors)
        {
            var executeMethod = SymbolHelper.FindExecuteMethod(job);
            if (executeMethod == null) return;
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var node in methodSyntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var symbolInfo = semanticModel.GetSymbolInfo(node);
                if (symbolInfo.Symbol is not IMethodSymbol calledMethod) continue;
                if (!calledMethod.IsStatic) continue;
                if (!SymbolEqualityComparer.Default.Equals(calledMethod.ContainingAssembly, compilation.Assembly))
                    continue;
                CollectMethodDependencies(calledMethod, compilation, collected, allErrors);
            }
        }

        private static void CollectMethodDependencies(
            IMethodSymbol method, Compilation compilation,
            HashSet<IMethodSymbol> collected, List<Diagnostic> allErrors)
        {
            var containingTypeFullName = method.ContainingType?.ToDisplayString();
            if (NativeApiSurface.SkipsEmission(containingTypeFullName))
                return;
            if (method.Name == Config.Execute && method.ContainingType is INamedTypeSymbol jobType
                && jobType.AllInterfaces.Any(i =>
                    SymbolHelper.IsEntJoyJobInterface(i, Config.IJob) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity))
                && SymbolEqualityComparer.Default.Equals(SymbolHelper.FindExecuteMethod(jobType), method))
                return;
            lock (collected)
            {
                if (!collected.Add(method)) return;
            }
            if (!NativeTranspileValidator.ValidateMethod(method, compilation, out var diags))
            {
                lock (allErrors) allErrors.AddRange(diags);
                return;
            }
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            SyntaxNode? body = (SyntaxNode?)methodSyntax?.Body ?? methodSyntax?.ExpressionBody?.Expression;
            if (body == null || methodSyntax == null) return;
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var node in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                var symbolInfo = semanticModel.GetSymbolInfo(node);
                if (symbolInfo.Symbol is not IMethodSymbol calledMethod) continue;
                if (!calledMethod.IsStatic) continue;
                if (!SymbolEqualityComparer.Default.Equals(calledMethod.ContainingAssembly, compilation.Assembly))
                    continue;
                CollectMethodDependencies(calledMethod, compilation, collected, allErrors);
            }
        }

        private static void CollectFromMethod(IMethodSymbol method, Compilation compilation, HashSet<INamedTypeSymbol> structs,
            HashSet<IMethodSymbol> visited)
        {
            if (!visited.Add(method.OriginalDefinition)) return;
            CollectFromType(method.ReturnType, structs);
            foreach (var param in method.Parameters)
                CollectFromType(param.Type, structs);
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            SyntaxNode? body = (SyntaxNode?)methodSyntax?.Body ?? methodSyntax?.ExpressionBody?.Expression;
            if (body == null || methodSyntax == null) return;
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var node in body.DescendantNodesAndSelf())
            {
                if (node is VariableDeclarationSyntax declaration && semanticModel.GetTypeInfo(declaration.Type).Type is { } local)
                    CollectFromType(local, structs);
                if (node is ExpressionSyntax expression && node is BaseObjectCreationExpressionSyntax or DeclarationExpressionSyntax or CastExpressionSyntax or DefaultExpressionSyntax
                    && semanticModel.GetTypeInfo(expression).Type is { } expressionType)
                    CollectFromType(expressionType, structs);
                if (node is SizeOfExpressionSyntax sizeOf && semanticModel.GetTypeInfo(sizeOf.Type).Type is { } operandType)
                    CollectFromType(operandType, structs);
                if (node is not InvocationExpressionSyntax invocation || semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol called)
                    continue;
                foreach (var argument in called.TypeArguments)
                    CollectFromType(argument, structs);
                if (called.IsStatic && SymbolEqualityComparer.Default.Equals(called.ContainingAssembly, compilation.Assembly)
                    && !NativeApiSurface.SkipsEmission(called.ContainingType?.ToDisplayString()))
                    CollectFromMethod(called, compilation, structs, visited);
            }
        }

        private static void CollectFromJobStruct(INamedTypeSymbol job, Compilation compilation, HashSet<INamedTypeSymbol> structs)
        {
            foreach (var field in job.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                CollectFromType(field.Type, structs);
            var executeMethod = SymbolHelper.FindExecuteMethod(job);
            if (executeMethod != null)
                CollectFromMethod(executeMethod, compilation, structs, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

            foreach (var eventType in CppJobGenerator.CollectSendEventTypes(job, compilation))
                CollectFromType(eventType, structs);
            foreach (var chunkComponentType in CppJobGenerator.CollectChunkNativeArrayTypes(job, compilation))
                CollectFromType(chunkComponentType, structs);
            // 也收集 SharedComponent 类型（blittable，GetSharedComponent<T>() 用）
            foreach (var sharedType in CppJobGenerator.CollectSharedComponentTypes(job, compilation))
                CollectFromType(sharedType, structs);
        }

        private static void CollectFromType(ITypeSymbol type, HashSet<INamedTypeSymbol> collected)
        {
            if (type.TypeKind == TypeKind.Enum) return;
            if (type is IPointerTypeSymbol ptrType)
            {
                CollectFromType(ptrType.PointedAtType, collected);
                return;
            }

            // 容器的元素类型必须先递归收集：NativeArray<T>/NativeList<T> 自身是 EntJoy 预定义类型
            // （无头文件，下面那个 IsEntJoyPredefinedType 分支本来也会 return），但 T 是用户结构体，
            // job 头会 include T 的头（见 CppJobGenerator 的 AddType 对 TypeArguments 的递归）——
            // 少了这一步就会生成一个 include 不存在文件的 job 头，MSVC 直接报 "file not found"，
            // 且报错落在生成目录里极易被误判为构建缓存问题。
            if (type is INamedTypeSymbol container && NativeTranspiler.IsEntJoyNativeContainerType(container))
            {
                CollectFromType(NativeTranspiler.GetContainerElementType(container), collected);
                return;
            }
            if (type is INamedTypeSymbol map && NativeTranspiler.IsNativeHashMap(map))
            {
                CollectFromType(map.TypeArguments[0], collected);
                CollectFromType(map.TypeArguments[1], collected);
                return;
            }
            if (type is INamedTypeSymbol set && NativeTranspiler.IsNativeHashSet(set))
            {
                CollectFromType(set.TypeArguments[0], collected);
                return;
            }
            if (NativeTranspiler.IsEntJoyPredefinedType(type))
                return;
            if (type.ToDisplayString() is Config.TypeArchetypeChunk or Config.TypeChunkEnabledMask)
                return;
            if (type is INamedTypeSymbol { Arity: 1 } span && span.Name is "Span" or "ReadOnlySpan"
                && span.ContainingNamespace?.ToDisplayString() == Config.NamespaceSystem)
            {
                CollectFromType(span.TypeArguments[0], collected);
                return;
            }

            if (type is INamedTypeSymbol { IsValueType: true } named && !NativeTranspiler.IsBuiltinUnmanaged(type))
            {
                if (collected.Add(named))
                {
                    // 递归收集字段中的结构体
                    foreach (var field in named.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                        CollectFromType(field.Type, collected);
                }
            }
        }


        private static IMethodSymbol? GetMethodSymbol(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var methodDecl = (MethodDeclarationSyntax)ctx.Node;
            var methodSymbol = ctx.SemanticModel.GetDeclaredSymbol(methodDecl, ct);
            if (methodSymbol == null) return null;
            var attrSymbol = ctx.SemanticModel.Compilation.GetTypeByMetadataName($"{RuntimeApi.AttributeNamespace}.{RuntimeApi.AttributeName}Attribute");
            return attrSymbol != null && methodSymbol.GetAttributes().Any(ad =>
                SymbolEqualityComparer.Default.Equals(ad.AttributeClass, attrSymbol)) ? methodSymbol : null;
        }

        private static INamedTypeSymbol? GetJobStructSymbol(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var structDecl = (StructDeclarationSyntax)ctx.Node;
            var structSymbol = ctx.SemanticModel.GetDeclaredSymbol(structDecl, ct);
            if (structSymbol == null) return null;
            var attrSymbol = ctx.SemanticModel.Compilation.GetTypeByMetadataName($"{RuntimeApi.AttributeNamespace}.{RuntimeApi.AttributeName}Attribute");
            return attrSymbol != null && structSymbol.GetAttributes().Any(ad =>
                SymbolEqualityComparer.Default.Equals(ad.AttributeClass, attrSymbol)) ? structSymbol : null;
        }
    }
}
