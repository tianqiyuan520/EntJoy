using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using EntJoy.Analyzer;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    // 职责：校验单个 [NativeTranspile] 方法体的类型、调用与局部读写可转译条件。
    public static partial class NativeTranspileValidator
    {
        // 白名单见 NativeApiSurface。

        public static bool ValidateMethod(IMethodSymbol method, Compilation compilation, out List<Diagnostic> diagnostics)
        {
            diagnostics = new List<Diagnostic>();

            var attrSym = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
            if (attrSym != null)
            {
                // GPU/CUDA 后端已拆分至 feature/gpu-offload 分支，此处仅校验 Cpp/Ispc。
            }

            if (!IsUnmanagedTypeOrVoid(method.ReturnType))
                diagnostics.Add(Diagnostic.Create(InvalidReturnTypeError, method.Locations.FirstOrDefault(), method.Name, method.ReturnType.ToDisplayString()));
            if (IsContainerAbiType(method.ReturnType))
                diagnostics.Add(Diagnostic.Create(UnsupportedContainerAbiError, method.Locations.FirstOrDefault(),
                    method.Name, method.ReturnType.ToDisplayString()));

            foreach (var p in method.Parameters)
            {
                if (NativeTranspiler.IsEntJoyContainerNamed(p.Type, Config.UnsafeList))
                    diagnostics.Add(Diagnostic.Create(UnsafeListNotSupportedError, p.Locations.FirstOrDefault(),
                        method.Name, p.Name));
                if (!IsUnmanagedType(p.Type))
                    diagnostics.Add(Diagnostic.Create(InvalidParameterTypeError, p.Locations.FirstOrDefault(), method.Name, p.Name, p.Type.ToDisplayString()));
                if ((p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out) && IsUnsupportedContainerRefAbi(p.Type))
                    diagnostics.Add(Diagnostic.Create(UnsupportedContainerAbiError, p.Locations.FirstOrDefault(),
                        method.Name, p.Type.ToDisplayString()));
            }

            var methodSyntax = SymbolHelper.GetMethodSyntax(method);
            SyntaxNode? body = (SyntaxNode?)methodSyntax?.Body ?? methodSyntax?.ExpressionBody?.Expression;
            if (body == null || methodSyntax == null)
                return diagnostics.Count == 0;

            var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

            foreach (var node in body.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case LocalDeclarationStatementSyntax localDecl:
                        if (IsRefLocal(localDecl) && AttributeHelper.GetBackendTarget(method, attrSym) == NativeTranspiler.BackendTarget.Ispc)
                        {
                            diagnostics.Add(Diagnostic.Create(IspcSyntaxNotSupportedError, localDecl.GetLocation(), method.Name, "ref locals; use a pointer local"));
                            break;
                        }
                        if (IsRefLocal(localDecl) && ResolveLocalType(semanticModel, localDecl) == null)
                        {
                            diagnostics.Add(Diagnostic.Create(RefLocalNotSupportedError, localDecl.GetLocation(), method.Name));
                            break;
                        }
                        var localType = ResolveLocalType(semanticModel, localDecl);
                        if (localType != null && NativeTranspiler.IsEntJoyContainerNamed(localType, Config.UnsafeList))
                            foreach (var v in localDecl.Declaration.Variables)
                                diagnostics.Add(Diagnostic.Create(UnsafeListNotSupportedError, v.GetLocation(),
                                    method.Name, v.Identifier.Text));
                        if (localType != null && !IsUnmanagedType(localType))
                            foreach (var v in localDecl.Declaration.Variables)
                                diagnostics.Add(Diagnostic.Create(InvalidLocalVariableTypeError, v.GetLocation(), method.Name, v.Identifier.Text, localType.ToDisplayString()));
                        break;

                    case InvocationExpressionSyntax invocation:
                        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                        if (invocation.Expression is MemberAccessExpressionSyntax listCall
                            && IsNativeListReceiverExpression(listCall.Expression, semanticModel)
                            && !IsSupportedNativeListMethod(listCall.Name.Identifier.ValueText))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                invocation.GetLocation(), method.Name, listCall.Name.Identifier.ValueText));
                        }
                        if (invocation.Expression is MemberAccessExpressionSyntax queueCall
                            && IsNativeQueueReceiverExpression(queueCall.Expression, semanticModel)
                            && !(queueCall.Name.Identifier.ValueText == Config.TryPeek
                                 && IsSupportedQueueReadOnlyInvocation(invocation, semanticModel)))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeQueueOperationError,
                                invocation.GetLocation(), method.Name, queueCall.Name.Identifier.ValueText));
                        }
                        if (symbolInfo.Symbol is IMethodSymbol calledMethod)
                        {
                            if (NativeApiSurface.IsSendEvent(calledMethod))
                            {
                                diagnostics.Add(Diagnostic.Create(SendEventRequiresChunkJobError,
                                    invocation.GetLocation(), method.Name));
                                continue;
                            }
                            if (NativeTranspiler.IsNativeHashMap(calledMethod.ContainingType))
                            {
                                bool supported = calledMethod.Name == Config.ContainsKey
                                    && invocation.ArgumentList.Arguments.Count == 1
                                    || calledMethod.Name == Config.TryGetValue
                                    && IsSupportedNativeHashMapTryGetValue(invocation, semanticModel);
                                if (!supported)
                                    diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashMapOperationError,
                                            invocation.GetLocation(), method.Name, calledMethod.Name));
                            }
                            if (NativeTranspiler.IsNativeHashSet(calledMethod.ContainingType)
                                && (calledMethod.Name != Config.Contains || invocation.ArgumentList.Arguments.Count != 1))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashSetOperationError,
                                    invocation.GetLocation(), method.Name, calledMethod.Name));
                            }
                            if (IsQueueReceiver(invocation, semanticModel)
                                && !IsSupportedQueueReadOnlyInvocation(invocation, semanticModel))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeQueueOperationError,
                                    invocation.GetLocation(), method.Name, calledMethod.Name));
                            }
                            if (IsListContainer(calledMethod.ContainingType)
                                && !IsSupportedNativeListMethod(calledMethod.Name))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                    invocation.GetLocation(), method.Name, calledMethod.Name));
                            }
                            var disallowed = GetDisallowedCall(calledMethod, invocation, semanticModel);
                            if (disallowed != null)
                                diagnostics.Add(Diagnostic.Create(DisallowedMethodCallError, invocation.GetLocation(), method.Name, disallowed));
                        }
                        break;

                    case MemberAccessExpressionSyntax memberAccess:
                        if (IsNativeReferenceValueWrite(memberAccess, semanticModel))
                            diagnostics.Add(Diagnostic.Create(NativeReferenceWriteError, memberAccess.GetLocation(), method.Name));
                        if (memberAccess.Parent is not InvocationExpressionSyntax
                            && IsNativeListReceiverExpression(memberAccess.Expression, semanticModel)
                            && memberAccess.Name.Identifier.ValueText is not ("Length" or "Capacity"))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                memberAccess.GetLocation(), method.Name, memberAccess.Name.Identifier.ValueText));
                        }
                        if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol mapProperty
                            && NativeTranspiler.IsNativeHashMap(mapProperty.ContainingType)
                            && mapProperty.Name is not (Config.Count or Config.Capacity))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashMapOperationError,
                                memberAccess.GetLocation(), method.Name, mapProperty.Name));
                        }
                        else if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol setProperty
                            && NativeTranspiler.IsNativeHashSet(setProperty.ContainingType)
                            && setProperty.Name is not (Config.Count or Config.Capacity))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashSetOperationError,
                                memberAccess.GetLocation(), method.Name, setProperty.Name));
                        }
                        else if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol queueProperty
                            && NativeTranspiler.IsNativeQueueFamily(queueProperty.ContainingType)
                            && !IsQueueReadOnlyProperty(queueProperty.Name))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeQueueOperationError,
                                memberAccess.GetLocation(), method.Name, queueProperty.Name));
                        }
                        else if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol listProperty
                            && IsListContainer(listProperty.ContainingType)
                            && listProperty.Name is not (Config.Length or Config.Capacity))
                        {
                            diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                memberAccess.GetLocation(), method.Name, listProperty.Name));
                        }
                        break;

                    case ObjectCreationExpressionSyntax objCreation:
                        // GetTypeInfo(objCreation) 优先：VS/MSBuild 的 Roslyn 对嵌套类型
                        // （如 NativeEventJobTest.DeathSignal）+ object-initializer 的 .Type
                        // 解析会返回 null，导致漏检 managed 类型；对整个表达式取类型两种引擎都可靠。
                        var createdType = semanticModel.GetTypeInfo(objCreation).Type
                                       ?? semanticModel.GetTypeInfo(objCreation.Type).Type;
                        if (createdType != null && !IsUnmanagedType(createdType))
                            diagnostics.Add(Diagnostic.Create(ManagedObjectCreationError, objCreation.GetLocation(), method.Name, createdType.ToDisplayString()));
                        break;

                    case IdentifierNameSyntax identifier:
                        var typeInfo = semanticModel.GetTypeInfo(identifier);
                        var idSymbolInfo = semanticModel.GetSymbolInfo(identifier);
                        if (idSymbolInfo.Symbol is ITypeSymbol || idSymbolInfo.Symbol is IMethodSymbol)
                            break;
                        if (idSymbolInfo.Symbol is IPropertySymbol queueMember
                            && NativeTranspiler.IsNativeQueueFamily(queueMember.ContainingType))
                            break;
                        if (identifier.Parent is MemberAccessExpressionSyntax queueAccess
                            && queueAccess.Name.Span == identifier.Span)
                            break;
                        if (typeInfo.Type != null && typeInfo.Type.IsReferenceType && typeInfo.Type.SpecialType != SpecialType.System_String)
                        {
                            // SendEvent 链中的任何标识符都特放（World.DefaultWorld.SendEvent 等）
                            if (IsInSendEventChain(identifier, semanticModel))
                                break;
                            diagnostics.Add(Diagnostic.Create(ReferenceTypeUsageError, identifier.GetLocation(), method.Name, typeInfo.Type.ToDisplayString()));
                        }
                        break;
                }
            }

            // NT-05：只有 error 才算校验失败。NT028/NT032（事实告知类 warning）不得把 job 判成
            // "无效" —— 文档 末尾承诺「warning 不阻断生成」，而调用方（NativeTranspilerGenerator）
            // 用返回值决定是否把 job 摘出 validJobs，返回 true 却被摘掉会直接吞掉 Schedule 绑定（CS0103 + NT028）。
            return !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        }

        private static bool IsContainerAbiType(ITypeSymbol type)
            => NativeTranspiler.IsEntJoyNativeContainerType(type)
                || NativeTranspiler.IsNativeHashMap(type)
                || NativeTranspiler.IsNativeHashSet(type)
                || NativeTranspiler.IsNativeQueueFamily(type);

        private static bool IsUnsupportedContainerRefAbi(ITypeSymbol type)
            => NativeTranspiler.IsNativeReference(type)
                || NativeTranspiler.IsNativeHashMap(type)
                || NativeTranspiler.IsNativeHashSet(type)
                || NativeTranspiler.IsNativeQueueFamily(type)
                || NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList)
                || NativeTranspiler.IsEntJoyContainerNamed(type, Config.UnsafeList);
    }
}
