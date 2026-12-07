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
        private static NativeTranspiler.BackendTarget GetBackendTarget(ISymbol symbol, INamedTypeSymbol? attrSymbol)
            => AttributeHelper.GetBackendTarget(symbol, attrSymbol);

        private static bool HasUseISPC_MT(ISymbol symbol, INamedTypeSymbol? attrSymbol)
            => AttributeHelper.HasUseISPC_MT(symbol, attrSymbol);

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
            var executeMethod = job.GetMembers().OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.Name == Config.Execute);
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
            if (method.Name == Config.Execute && method.ContainingType?.AllInterfaces.Any(i =>
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJob) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity)) == true)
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

        private static HashSet<INamedTypeSymbol> CollectUserStructTypes(
    IEnumerable<IMethodSymbol> methods,
    IEnumerable<INamedTypeSymbol> jobStructs,
    Compilation compilation)
        {
            // 每个根各自展开自己的闭包，再并集 —— 顺序由 OrderStructsForDefinition 决定，与收集顺序无关。
            var methodArr = methods.ToArray();
            var jobArr = jobStructs.ToArray();
            var perRoot = new HashSet<INamedTypeSymbol>[methodArr.Length + jobArr.Length];
            System.Threading.Tasks.Parallel.For(0, perRoot.Length, i =>
            {
                var local = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                if (i < methodArr.Length) CollectFromStaticMethod(methodArr[i], compilation, local);
                else CollectFromJobStruct(jobArr[i - methodArr.Length], compilation, local);
                perRoot[i] = local;
            });
            var structs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var set in perRoot) structs.UnionWith(set);
            return structs;
        }

        private static void CollectFromStaticMethod(IMethodSymbol method, Compilation compilation, HashSet<INamedTypeSymbol> structs)
        {
            foreach (var param in method.Parameters)
                CollectFromType(param.Type, structs);
            // 从方法体的局部变量、new 表达式、临时变量等中深度收集
            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            if (methodSyntax?.Body == null) return;
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var localDecl in methodSyntax.Body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                var localType = semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
                if (localType != null)
                    CollectFromType(localType, structs);
            }
            // 也收集声明表达式（如 out var x）和 StackAllocArrayCreation 等
            foreach (var declExpr in methodSyntax.Body.DescendantNodes().OfType<DeclarationExpressionSyntax>())
            {
                var declType = semanticModel.GetTypeInfo(declExpr).Type;
                if (declType != null)
                    CollectFromType(declType, structs);
            }
        }

        private static void CollectFromJobStruct(INamedTypeSymbol job, Compilation compilation, HashSet<INamedTypeSymbol> structs)
        {
            foreach (var field in job.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                CollectFromType(field.Type, structs);
            // 也从 Job Execute 方法体中收集局部变量类型
            var executeMethod = job.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.Name == Config.Execute);
            if (executeMethod == null) return;
            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body == null) return;
            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            foreach (var localDecl in methodSyntax.Body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                var localType = semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
                if (localType != null)
                    CollectFromType(localType, structs);
            }

            // SendEvent 事件类型收集
            foreach (var invocation in methodSyntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                // 判断是否 SendEvent 调用：
                // 1) xxx.SendEvent<T>(...)：MemberAccess + GenericName
                // 2) SendEvent(...)：裸调用（using static）
                bool isSendEvent = false;
                if (invocation.Expression is MemberAccessExpressionSyntax macSend
                    && macSend.Name.Identifier.Text == Config.SendEvent)
                    isSendEvent = true;
                if (invocation.Expression is IdentifierNameSyntax idSend
                    && idSend.Identifier.Text == Config.SendEvent)
                    isSendEvent = true;
                if (!isSendEvent) continue;

                // 收集泛型参数类型 SendEvent<T>
                if (invocation.Expression is MemberAccessExpressionSyntax mac2
                    && mac2.Name is GenericNameSyntax gn2)
                {
                    foreach (var typeArg in gn2.TypeArgumentList.Arguments)
                    {
                        var taType = semanticModel.GetTypeInfo(typeArg).Type;
                        if (taType != null) CollectFromType(taType, structs);
                    }
                }
                // 收集参数中的 new 表达式类型 SendEvent(new XEvent {...})
                foreach (var arg in invocation.ArgumentList.Arguments)
                {
                    if (arg.Expression is ObjectCreationExpressionSyntax objCreate)
                    {
                        // 同 CollectSendEventTypes：GetTypeInfo(objCreate) 优先，
                        // 避免 VS/MSBuild Roslyn 对 object-initializer 的 .Type 返回 null
                        // （嵌套类型 NativeEventJobTest.DeathSignal 场景必现）。
                        var createdType = semanticModel.GetTypeInfo(objCreate).Type
                                       ?? semanticModel.GetTypeInfo(objCreate.Type).Type;
                        if (createdType != null) CollectFromType(createdType, structs);
                    }
                }
            }

            foreach (var chunkComponentType in CppJobGenerator.CollectChunkNativeArrayTypes(job, compilation))
                CollectFromType(chunkComponentType, structs);
            // 也收集 SharedComponent 类型（blittable，GetSharedComponent<T>() 用）
            foreach (var sharedType in CppJobGenerator.CollectSharedComponentTypes(job, compilation))
                CollectFromType(sharedType, structs);
        }

        private static void CollectFromType(ITypeSymbol type, HashSet<INamedTypeSymbol> collected)
        {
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
            if (NativeTranspiler.IsEntJoyPredefinedType(type))
                return;
            if (type.Name == Config.Span && type.ContainingNamespace?.ToDisplayString() == Config.NamespaceSystem)
                return;

            if (type.IsValueType && !NativeTranspiler.IsBuiltinUnmanaged(type))
            {
                var named = (INamedTypeSymbol)type;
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
