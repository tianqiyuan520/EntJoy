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
    // 职责：判定方法调用、容器/队列读取和事件链白名单；不读取生成状态。
    public static partial class NativeTranspileValidator
    {
        private static string? GetDisallowedCall(IMethodSymbol method, InvocationExpressionSyntax invocation,
            SemanticModel model, bool allowChunkMethods = false)
        {
            if (!IsAllowedMethodCall(method, model.Compilation, allowChunkMethods))
                return method.ToDisplayString();
            if (SystemMathCall.IsMapped(method) && SystemMathCall.HasUnsupportedType(method))
                return method.ToDisplayString() + " (this numeric type has no shared native math implementation)";
            return null;
        }

        /// <summary>
        /// 检查方法调用是否被允许。
        /// </summary>
        private static bool IsAllowedMethodCall(IMethodSymbol method, Compilation compilation, bool allowChunkMethods = false)
        {
            // 0. SendEvent 只由 IJobChunk 展开为 EventBuffer 写入；普通 job/静态方法没有事件绑定。
            if (method.Name == Config.SendEvent && method.IsGenericMethod
                && NativeApiSurface.IsEmitEntryType(method.ContainingType, compilation))
                return allowChunkMethods;

            // 1. 允许对容器类型的实例方法调用 (NativeList, NativeArray)
            if (!method.IsStatic)
            {
                var containingType = method.ContainingType;
                if (containingType != null && NativeTranspiler.IsNativeHashMap(containingType))
                    return true;
                if (containingType != null && NativeTranspiler.IsNativeHashSet(containingType))
                    return true;
                if (containingType != null && NativeTranspiler.IsNativeQueueFamily(containingType))
                    return true;
                if (containingType != null && NativeTranspiler.IsEntJoyNativeContainerType(containingType))
                    return true;
                if (allowChunkMethods && NativeApiSurface.IsAllowedChunkMethod(method, compilation))
                    return true;
                return false;
            }

            // 2. 整类放行（Unsafe）。
            if (NativeApiSurface.IsMappedType(method.ContainingType?.ToDisplayString()))
                return true;

            // 3. 系统白名单。
            var fullName = method.ContainingType.ToDisplayString() + "." + method.Name;
            if (NativeApiSurface.TryGetMappedKind(fullName, out _))
                return true;

            // 4. 标记了 [NativeTranspile] 的方法
            if (method.GetAttributes().Any(ad => ad.AttributeClass?.Name == Config.NativeTranspileAttribute))
                return true;

            // 5. 同一程序集中的用户定义静态方法，且签名符合非托管要求
            if (SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly))
            {
                if (!IsUnmanagedTypeOrVoid(method.ReturnType))
                    return false;
                foreach (var p in method.Parameters)
                {
                    if (!IsUnmanagedType(p.Type))
                        return false;
                }
                return true;
            }

            return false;
        }

        private static bool IsDisallowedChunkDataAccess(IMethodSymbol method)
        {
            if (method.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk)
                return false;
            return method.Name == Config.GetComponentDataPtr;
        }

        private static bool IsSupportedNativeHashMapTryGetValue(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax member
                || member.Name.Identifier.ValueText != Config.TryGetValue)
                return false;
            var args = invocation.ArgumentList.Arguments;
            if (args.Count != 2 || !args[1].RefKindKeyword.IsKind(SyntaxKind.OutKeyword)
                || args[1].Expression is not IdentifierNameSyntax id)
                return false;
            return model.GetSymbolInfo(id).Symbol is ILocalSymbol or IParameterSymbol;
        }

        private static bool IsSupportedQueueReadOnlyInvocation(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax member
                || member.Name.Identifier.ValueText != Config.TryPeek) return false;
            var args = invocation.ArgumentList.Arguments;
            return args.Count == 1 && args[0].RefKindKeyword.IsKind(SyntaxKind.OutKeyword)
                && args[0].Expression is IdentifierNameSyntax id
                && model.GetSymbolInfo(id).Symbol is ILocalSymbol or IParameterSymbol;
        }

        private static bool IsQueueReceiver(InvocationExpressionSyntax invocation, SemanticModel model)
        {
            return invocation.Expression is MemberAccessExpressionSyntax member
                && model.GetTypeInfo(member.Expression).Type is ITypeSymbol receiverType
                && NativeTranspiler.IsNativeQueueFamily(receiverType);
        }

        private static bool IsNativeQueueReceiverExpression(ExpressionSyntax expression, SemanticModel model)
        {
            ITypeSymbol type = model.GetTypeInfo(expression).Type;
            if (type == null || type.TypeKind == TypeKind.Error)
            {
                ISymbol symbol = model.GetSymbolInfo(expression).Symbol;
                type = symbol is IFieldSymbol field ? field.Type
                    : symbol is ILocalSymbol local ? local.Type
                    : symbol is IPropertySymbol property ? property.Type
                    : symbol is IParameterSymbol parameter ? parameter.Type : null;
            }
            return type != null && NativeTranspiler.IsNativeQueueFamily(type);
        }

        private static bool IsNativeListReceiverExpression(ExpressionSyntax expression, SemanticModel model)
        {
            ITypeSymbol type = model.GetTypeInfo(expression).Type;
            if (type == null || type.TypeKind == TypeKind.Error)
            {
                ISymbol symbol = model.GetSymbolInfo(expression).Symbol;
                type = symbol is IFieldSymbol field ? field.Type
                    : symbol is ILocalSymbol local ? local.Type
                    : symbol is IPropertySymbol property ? property.Type
                    : symbol is IParameterSymbol parameter ? parameter.Type : null;
            }
            return IsListContainer(type);
        }

        private static bool IsListContainer(ITypeSymbol? type)
            => type != null && (NativeTranspiler.IsEntJoyContainerNamed(type, Config.NativeList)
                || NativeTranspiler.IsEntJoyContainerNamed(type, Config.UnsafeList));

        private static bool IsSupportedNativeListMethod(string name)
            => name is "Add" or "Insert" or "RemoveAt" or "RemoveAtSwapBack" or "Clear"
                or "Resize" or "EnsureCapacity" or "TrimExcess" or "GetUnsafePtr" or "get_Item" or "set_Item";

        private static bool IsQueueReadOnlyProperty(string name)
            => name is Config.Count or Config.Capacity or Config.IsCreated or Config.IsEmpty or Config.IsFull;

        private static bool IsAllowedChunkSpanLocal(LocalDeclarationStatementSyntax localDecl, SemanticModel semanticModel)
        {
            var localType = semanticModel.GetTypeInfo(localDecl.Declaration.Type).Type;
            if (localType?.Name is not ("Span" or "ReadOnlySpan") || localType.ContainingNamespace?.ToDisplayString() != "System")
                return false;

            foreach (var variable in localDecl.Declaration.Variables)
            {
                if (variable.Initializer?.Value is not InvocationExpressionSyntax invocation)
                    return false;
                if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                    return false;
                if (method.ContainingType?.ToDisplayString() != Config.TypeArchetypeChunk
                    || (method.Name != Config.GetComponentDataSpan && method.Name != Config.GetComponentReadOnlyDataSpan))
                    return false;
            }

            return true;
        }

        /// <summary>检查标识符是否在 SendEvent 调用链中（如 World.DefaultWorld.SendEvent / 裸 SendEvent）。</summary>
        private static bool IsInSendEventChain(IdentifierNameSyntax identifier, SemanticModel semanticModel)
        {
            ExpressionSyntax current = identifier;
            while (current.Parent is MemberAccessExpressionSyntax member
                && (member.Expression == current || member.Name == current))
                current = member;
            return current.Parent is InvocationExpressionSyntax invocation && invocation.Expression == current
                && NativeApiSurface.IsSendEvent(semanticModel.GetSymbolInfo(invocation).Symbol);
        }
    }
}
