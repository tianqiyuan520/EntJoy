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
    // 职责：校验 Job 结构的接口、字段、Execute 签名与后端组合是否可转译。
    public static partial class NativeTranspileValidator
    {
        public static bool ValidateJobStruct(INamedTypeSymbol structSymbol, Compilation compilation, out List<Diagnostic> diagnostics)
        {
            diagnostics = new List<Diagnostic>();

            if (!structSymbol.IsValueType)
                diagnostics.Add(Diagnostic.Create(InvalidJobTypeError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));

            bool isChunkJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk));
            bool isEntityJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity));
            bool isBatchJob = structSymbol.AllInterfaces.Any(i => SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch));
            bool implementsJob = structSymbol.AllInterfaces.Any(i =>
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJob) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelFor) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobFor) || SymbolHelper.IsEntJoyJobInterface(i, Config.IJobParallelForBatch) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobChunk) ||
                SymbolHelper.IsEntJoyJobInterface(i, Config.IJobEntity));
            if (!implementsJob)
                diagnostics.Add(Diagnostic.Create(MissingJobInterfaceError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));

            foreach (var property in structSymbol.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic))
                diagnostics.Add(Diagnostic.Create(InstancePropertyNotSupportedError,
                    property.Locations.FirstOrDefault(), structSymbol.Name, property.Name));

            foreach (var field in structSymbol.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && f.CanBeReferencedByName && !f.IsImplicitlyDeclared))
            {
                if (NativeTranspiler.IsEntJoyContainerNamed(field.Type, Config.UnsafeList))
                    diagnostics.Add(Diagnostic.Create(UnsafeListNotSupportedError, field.Locations.FirstOrDefault(),
                        structSymbol.Name, field.Name));
                if (!IsUnmanagedType(field.Type))
                    diagnostics.Add(Diagnostic.Create(InvalidJobFieldError, field.Locations.FirstOrDefault(), structSymbol.Name, field.Name, field.Type.ToDisplayString()));
            }

            var executeSelection = ExecuteMethodSelector.Select(structSymbol, Config.Execute);
            var executeMethod = executeSelection.Method;
            if (executeMethod == null)
            {
                diagnostics.Add(Diagnostic.Create(MissingExecuteMethodError, structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                return diagnostics.Count == 0;
            }
            if (executeSelection.Ambiguous)
            {
                diagnostics.Add(Diagnostic.Create(AmbiguousExecuteError, executeMethod.Locations.FirstOrDefault(), structSymbol.Name));
            }

            var executeSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (executeSyntax?.ExpressionBody != null)
            {
                diagnostics.Add(Diagnostic.Create(ExpressionBodiedJobError, executeSyntax.ExpressionBody.GetLocation(), structSymbol.Name));
                return false;
            }
            if (executeSyntax?.Body != null)
            {
                var executeModel = compilation.GetSemanticModel(executeSyntax.SyntaxTree);
                foreach (var memberAccess in executeSyntax.Body.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    if (IsNativeReferenceValueWrite(memberAccess, executeModel))
                        diagnostics.Add(Diagnostic.Create(NativeReferenceWriteError, memberAccess.GetLocation(), executeMethod.Name));
            }

            if (isEntityJob)
            {
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                var target = AttributeHelper.GetBackendTarget(structSymbol, attrSymbol);
                if ((target != NativeTranspiler.BackendTarget.Cpp && target != NativeTranspiler.BackendTarget.Ispc) ||
                    executeMethod.Parameters.Length == 0 ||
                    executeMethod.Parameters.Any(p => IsInvalidEntityParam(p)))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidJobEntityError, executeMethod.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // 托管列表模式多值关系（[RelationshipComponent(Multiple = true)] 无 MaxTargets）不占 chunk 列 → IJobEntity 无法读取；
                // 定长多槽列模式（[RelationshipComponent(MaxTargets=N)]）占列，Job 可读，不拦截。
                foreach (var p in executeMethod.Parameters)
                {
                    if (IsManagedMultiRelationType(p.Type, compilation))
                        diagnostics.Add(Diagnostic.Create(MultiRelationAccessError, p.Locations.FirstOrDefault(), executeMethod.Name, p.Type.ToDisplayString()));
                    else if (IsRelationComponentType(p.Type) && (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out))
                        diagnostics.Add(Diagnostic.Create(RelationshipWriteError, p.Locations.FirstOrDefault(), executeMethod.Name, p.Type.ToDisplayString()));
                }
                // IJobEntity 的 ISPC 路径按 chunk 级调度只发一次实体循环，没有多任务变体：
                // 组合 UseISPC_MT 会绑定到不存在的导出，等到加载期才报符号缺失，这里提前拒掉。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(IspcMtEntityUnsupportedError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
            }
            else
            {
                // 属性组合校验（C2）
                var attrSymbol = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                var target = AttributeHelper.GetBackendTarget(structSymbol, attrSymbol);
                var autoSimd = AttributeHelper.GetAutoSIMD(structSymbol, attrSymbol);

                // AutoSIMD.Enabled 是 Cpp 后端专有：ISPC 路径用 foreach/gang 自带向量化，
                // 该标志在 ISPC 下无任何读取点（静默丢弃）。
                if (autoSimd == NativeTranspiler.AutoSIMD.Enabled && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(AutoSimdRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                if (target == NativeTranspiler.BackendTarget.Ispc
                    && AttributeHelper.GetExplicitMathPrecision(structSymbol, attrSymbol).HasValue)
                {
                    diagnostics.Add(Diagnostic.Create(MathPrecisionRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // CppMathLib.fast 只对 Cpp 后端生效（控制 /fp:fast 单元分组）。
                if (AttributeHelper.HasFastCppMathLib(structSymbol, attrSymbol)
                    && target != NativeTranspiler.BackendTarget.Cpp)
                {
                    diagnostics.Add(Diagnostic.Create(CppMathLibRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // UseISPC_MT 只对 ISPC 后端生效。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && target != NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(UseIspcMtRequiresIspcBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // chunk 级并行度由调度器提供；chunk 内再开 ISPC 任务只会与外层线程池嵌套。
                if (AttributeHelper.HasUseISPC_MT(structSymbol, attrSymbol)
                    && isChunkJob && target == NativeTranspiler.BackendTarget.Ispc)
                {
                    diagnostics.Add(Diagnostic.Create(IspcMtChunkUnsupportedError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
                // F-5：IJobParallelForBatch 的代码生成只有 Cpp 标量一条路径。
                if (isBatchJob && (target != NativeTranspiler.BackendTarget.Cpp || autoSimd != NativeTranspiler.AutoSIMD.Disabled))
                {
                    diagnostics.Add(Diagnostic.Create(ParallelForBatchRequiresCppBackendError,
                        structSymbol.Locations.FirstOrDefault(), structSymbol.Name));
                }
            }

            var methodSyntax = SymbolHelper.GetMethodSyntax(executeMethod);
            if (methodSyntax?.Body != null)
            {
                var semanticModel = compilation.GetSemanticModel(methodSyntax.SyntaxTree);

                foreach (var node in methodSyntax.Body.DescendantNodes())
                {
                    switch (node)
                    {
                        case LocalDeclarationStatementSyntax localDecl:
                            if (IsRefLocal(localDecl) && AttributeHelper.GetBackendTarget(structSymbol,
                                compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute")) == NativeTranspiler.BackendTarget.Ispc)
                            {
                                diagnostics.Add(Diagnostic.Create(IspcSyntaxNotSupportedError, localDecl.GetLocation(), executeMethod.Name, "ref locals; use a pointer local"));
                                break;
                            }
                            if (IsRefLocal(localDecl) && ResolveLocalType(semanticModel, localDecl) == null)
                            {
                                diagnostics.Add(Diagnostic.Create(RefLocalNotSupportedError, localDecl.GetLocation(), executeMethod.Name));
                                break;
                            }
                            var localType = ResolveLocalType(semanticModel, localDecl);
                            if (localType != null && NativeTranspiler.IsEntJoyContainerNamed(localType, Config.UnsafeList))
                                foreach (var v in localDecl.Declaration.Variables)
                                    diagnostics.Add(Diagnostic.Create(UnsafeListNotSupportedError, v.GetLocation(),
                                        executeMethod.Name, v.Identifier.Text));
                            if (localType != null && !IsUnmanagedType(localType) && !(isChunkJob && IsAllowedChunkSpanLocal(localDecl, semanticModel)))
                                foreach (var v in localDecl.Declaration.Variables)
                                    diagnostics.Add(Diagnostic.Create(InvalidLocalVariableTypeError, v.GetLocation(), executeMethod.Name, v.Identifier.Text, localType.ToDisplayString()));
                            break;

                        case InvocationExpressionSyntax invocation:
                            var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                            if (invocation.Expression is MemberAccessExpressionSyntax listCall
                                && IsNativeListReceiverExpression(listCall.Expression, semanticModel)
                                && !IsSupportedNativeListMethod(listCall.Name.Identifier.ValueText))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                    invocation.GetLocation(), executeMethod.Name, listCall.Name.Identifier.ValueText));
                            }
                            if (invocation.Expression is MemberAccessExpressionSyntax queueCall
                                && IsNativeQueueReceiverExpression(queueCall.Expression, semanticModel)
                                && !(queueCall.Name.Identifier.ValueText == Config.TryPeek
                                     && IsSupportedQueueReadOnlyInvocation(invocation, semanticModel)))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeQueueOperationError,
                                    invocation.GetLocation(), executeMethod.Name, queueCall.Name.Identifier.ValueText));
                            }
                            if (symbolInfo.Symbol is IMethodSymbol calledMethod)
                            {
                                if (NativeApiSurface.IsSendEvent(calledMethod) && !isChunkJob)
                                {
                                    diagnostics.Add(Diagnostic.Create(SendEventRequiresChunkJobError,
                                        invocation.GetLocation(), executeMethod.Name));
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
                                            invocation.GetLocation(), executeMethod.Name, calledMethod.Name));
                                }
                                if (NativeTranspiler.IsNativeHashSet(calledMethod.ContainingType)
                                    && (calledMethod.Name != Config.Contains || invocation.ArgumentList.Arguments.Count != 1))
                                {
                                    diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashSetOperationError,
                                        invocation.GetLocation(), executeMethod.Name, calledMethod.Name));
                                }
                                if (IsQueueReceiver(invocation, semanticModel)
                                    && !IsSupportedQueueReadOnlyInvocation(invocation, semanticModel))
                                {
                                    diagnostics.Add(Diagnostic.Create(UnsupportedNativeQueueOperationError,
                                        invocation.GetLocation(), executeMethod.Name, calledMethod.Name));
                                }
                                if (IsListContainer(calledMethod.ContainingType)
                                    && !IsSupportedNativeListMethod(calledMethod.Name))
                                {
                                    diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                        invocation.GetLocation(), executeMethod.Name, calledMethod.Name));
                                }
                                if (isChunkJob && IsDisallowedChunkDataAccess(calledMethod))
                                    diagnostics.Add(Diagnostic.Create(DisallowedChunkDataAccessError, invocation.GetLocation(), executeMethod.Name, calledMethod.ToDisplayString()));
                                else if (isChunkJob && calledMethod.Name == Config.GetSharedComponent && calledMethod.TypeArguments.Length == 1)
                                {
                                    // Managed shared component 在 NativeTranspile job 中不允许访问（validator 编译期拦截）
                                    var sharedType = calledMethod.TypeArguments[0];
                                    bool isManagedShared = sharedType.IsReferenceType || (sharedType.TypeKind == TypeKind.Struct && !IsUnmanagedType(sharedType));
                                    if (isManagedShared)
                                        diagnostics.Add(Diagnostic.Create(ManagedSharedComponentError, invocation.GetLocation(), sharedType.ToDisplayString()));
                                }
                                else if (isChunkJob && calledMethod.IsGenericMethod && calledMethod.TypeArguments.Length == 1 &&
                                         (Config.IsChunkArrayAccess(calledMethod.Name) || calledMethod.Name == Config.GetComponentDataPtr) &&
                                         IsManagedMultiRelationType(calledMethod.TypeArguments[0], compilation))
                                {
                                    // 托管列表模式多值关系不占 chunk 列 → IJobChunk 无法按列读取；定长多槽列模式可读，不拦截
                                    diagnostics.Add(Diagnostic.Create(MultiRelationAccessError, invocation.GetLocation(), executeMethod.Name, calledMethod.TypeArguments[0].ToDisplayString()));
                                }
                                else if (isChunkJob && calledMethod.ContainingType?.ToDisplayString() == Config.TypeArchetypeChunk
                                    && Config.IsChunkArrayAccess(calledMethod.Name) && calledMethod.TypeArguments.Length == 1
                                    && IsRelationComponentType(calledMethod.TypeArguments[0]) && !Config.IsReadOnlyChunkArrayAccess(calledMethod.Name))
                                    diagnostics.Add(Diagnostic.Create(RelationshipWriteError, invocation.GetLocation(), executeMethod.Name, calledMethod.TypeArguments[0].ToDisplayString()));
                                else if (GetDisallowedCall(calledMethod, invocation, semanticModel, isChunkJob) is string disallowed)
                                    diagnostics.Add(Diagnostic.Create(DisallowedMethodCallError, invocation.GetLocation(), executeMethod.Name, disallowed));
                            }
                            break;

                        case MemberAccessExpressionSyntax memberAccess:
                            if (memberAccess.Parent is not InvocationExpressionSyntax
                                && IsNativeListReceiverExpression(memberAccess.Expression, semanticModel)
                                && memberAccess.Name.Identifier.ValueText is not ("Length" or "Capacity"))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                    memberAccess.GetLocation(), executeMethod.Name, memberAccess.Name.Identifier.ValueText));
                            }
                            if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol mapProperty
                                && NativeTranspiler.IsNativeHashMap(mapProperty.ContainingType)
                                && mapProperty.Name is not (Config.Count or Config.Capacity))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashMapOperationError,
                                    memberAccess.GetLocation(), executeMethod.Name, mapProperty.Name));
                            }
                            else if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol setProperty
                                && NativeTranspiler.IsNativeHashSet(setProperty.ContainingType)
                                && setProperty.Name is not (Config.Count or Config.Capacity))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeHashSetOperationError,
                                    memberAccess.GetLocation(), executeMethod.Name, setProperty.Name));
                            }
                            else if (semanticModel.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol listProperty
                                && IsListContainer(listProperty.ContainingType)
                                && listProperty.Name is not (Config.Length or Config.Capacity))
                            {
                                diagnostics.Add(Diagnostic.Create(UnsupportedNativeListOperationError,
                                    memberAccess.GetLocation(), executeMethod.Name, listProperty.Name));
                            }
                            break;

                        case ObjectCreationExpressionSyntax objCreation:
                            // GetTypeInfo(objCreation) 优先（同 ValidateMethod 的注释）
                            var createdType = semanticModel.GetTypeInfo(objCreation).Type
                                           ?? semanticModel.GetTypeInfo(objCreation.Type).Type;
                            if (createdType != null && !IsUnmanagedType(createdType))
                                diagnostics.Add(Diagnostic.Create(ManagedObjectCreationError, objCreation.GetLocation(), executeMethod.Name, createdType.ToDisplayString()));
                            break;

                        case IdentifierNameSyntax identifier:
                            var typeInfo = semanticModel.GetTypeInfo(identifier);
                            var idSymbolInfo = semanticModel.GetSymbolInfo(identifier);
                            if (idSymbolInfo.Symbol is ITypeSymbol || idSymbolInfo.Symbol is IMethodSymbol)
                                break;
                            if (identifier.Parent is MemberAccessExpressionSyntax queueAccess
                                && queueAccess.Name.Span == identifier.Span)
                                break;
                            if (typeInfo.Type != null && typeInfo.Type.IsReferenceType && typeInfo.Type.SpecialType != SpecialType.System_String)
                            {
                                if (IsInSendEventChain(identifier, semanticModel))
                                    break;
                                diagnostics.Add(Diagnostic.Create(ReferenceTypeUsageError, identifier.GetLocation(), executeMethod.Name, typeInfo.Type.ToDisplayString()));
                            }
                            break;
                    }
                }
            }

            if (methodSyntax?.Body != null && isEntityJob)
            {
                var attribute = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                if (AttributeHelper.GetBackendTarget(structSymbol, attribute) == NativeTranspiler.BackendTarget.Cpp
                    && AttributeHelper.GetAutoSIMD(structSymbol, attribute) == NativeTranspiler.AutoSIMD.Enabled)
                    diagnostics.Add(Diagnostic.Create(AutoSimdFallsBackToPerLaneError,
                        executeMethod.Locations.FirstOrDefault() ?? structSymbol.Locations.FirstOrDefault(),
                        structSymbol.Name, NativeTranspiler.AutoSIMD.Enabled,
                        "IJobEntity AutoSIMD.Enabled emits a scalar entity body; use Disabled"));
            }

            // Chunk AutoSIMD.Enabled 没有 StraightLine 向量路径，按标量发射。显式 ChunkEnabledMask 仅标量路径支持。
            if (methodSyntax?.Body != null && isChunkJob)
            {
                var attrSymSimd = compilation.GetTypeByMetadataName("NativeTranspiler.NativeTranspileAttribute");
                if (NativeTranspiler.AutoSIMD.Enabled == AttributeHelper.GetAutoSIMD(structSymbol, attrSymSimd)
                    && AttributeHelper.GetBackendTarget(structSymbol, attrSymSimd) == NativeTranspiler.BackendTarget.Cpp)
                {
                    var semanticModelSimd = compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                    if (methodSyntax.Body.DescendantNodes().OfType<IdentifierNameSyntax>().Any(identifier =>
                        semanticModelSimd.GetSymbolInfo(identifier).Symbol is IParameterSymbol parameter
                        && parameter.Type.ToDisplayString() == Config.TypeChunkEnabledMask))
                        diagnostics.Add(Diagnostic.Create(AutoSimdFallsBackToPerLaneError, executeMethod.Locations.FirstOrDefault(),
                            structSymbol.Name, NativeTranspiler.AutoSIMD.Enabled, "explicit ChunkEnabledMask access is only supported on the scalar path; use AutoSIMD = Disabled"));
                }
            }

            // NT-05：同 ValidateMethod —— 只有 error 才算失败（warning 只上报、不阻断生成）。
            return !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        }

        /// <summary>IJobEntity Execute 参数校验：Entity 参数（DOTS 式，按值传）豁免 ref/in 要求。</summary>
        private static bool IsInvalidEntityParam(IParameterSymbol p)
        {
            if (NativeTranspiler.IsEntityType(p.Type))
                return false;   // Entity 参数按值传合法
            return (p.RefKind != RefKind.Ref && p.RefKind != RefKind.In
                && !(p.RefKind == RefKind.None && IsRelationComponentType(p.Type))) || !IsUnmanagedType(p.Type);
        }
    }
}
