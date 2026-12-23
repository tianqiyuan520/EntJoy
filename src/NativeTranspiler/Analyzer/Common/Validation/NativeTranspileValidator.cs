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
    /// <summary>类型与关系校验规则：非托管/关系类型和局部声明判定；入口见 Method/Job，调用能力见 Calls，诊断契约见 Descriptors。</summary>
    public static partial class NativeTranspileValidator
    {
        private static bool IsNativeReferenceValueWrite(MemberAccessExpressionSyntax memberAccess, SemanticModel semanticModel)
        {
            if (memberAccess.Name.Identifier.ValueText != Config.Value) return false;
            bool isReceiver = NativeTranspiler.IsNativeReference(semanticModel.GetTypeInfo(memberAccess.Expression).Type)
                || semanticModel.GetSymbolInfo(memberAccess.Expression).Symbol switch
                {
                    IFieldSymbol field => NativeTranspiler.IsNativeReference(field.Type),
                    ILocalSymbol local => NativeTranspiler.IsNativeReference(local.Type),
                    IParameterSymbol parameter => NativeTranspiler.IsNativeReference(parameter.Type),
                    _ => false
                };
            if (!isReceiver) return false;
            return memberAccess.Parent is AssignmentExpressionSyntax assignment && assignment.Left == memberAccess
                || memberAccess.Parent is PrefixUnaryExpressionSyntax prefix && prefix.Operand == memberAccess
                    && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                || memberAccess.Parent is PostfixUnaryExpressionSyntax postfix && postfix.Operand == memberAccess
                    && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression));
        }

        /// <summary>解析局部声明类型：优先类型语法的语义类型，空结果回退到声明符号；ref 局部在可空上下文可能取不到语法类型。</summary>
        private static ITypeSymbol? ResolveLocalType(SemanticModel model, LocalDeclarationStatementSyntax localDecl)
        {
            var t = model.GetTypeInfo(localDecl.Declaration.Type).Type;
            if (t != null) return t;
            foreach (var v in localDecl.Declaration.Variables)
                if (model.GetDeclaredSymbol(v) is ILocalSymbol ls) return ls.Type;
            return null;
        }

        /// <summary>是否为 `ref` 局部（初始化器是 `ref expr`）。</summary>
        private static bool IsRefLocal(LocalDeclarationStatementSyntax localDecl)
        {
            foreach (var v in localDecl.Declaration.Variables)
                if (v.Initializer?.Value is RefExpressionSyntax) return true;
            return false;
        }

        public static bool IsUnmanagedType(ITypeSymbol type)
        {
            if (type is IPointerTypeSymbol)
                return true;
            if (NativeTranspiler.IsEntJoyNativeContainerType(type))
                return true;
            if (NativeTranspiler.IsNativeQueueFamily(type))
                return true;

            var fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (fullName == "EntJoy.Mathematics.float2" ||
                fullName == "EntJoy.Mathematics.int2" ||
                fullName == "EntJoy.Mathematics.uint2")
                return true;

            if (type.IsValueType && !type.IsReferenceType)
            {
                if (type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or
                    SpecialType.System_SByte or SpecialType.System_Byte or
                    SpecialType.System_Int16 or SpecialType.System_UInt16 or
                    SpecialType.System_Int32 or SpecialType.System_UInt32 or
                    SpecialType.System_Int64 or SpecialType.System_UInt64 or
                    SpecialType.System_Single or SpecialType.System_Double or
                    SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
                    return true;

                if (type.TypeKind == TypeKind.Enum)
                    return true;

                if (type.TypeKind == TypeKind.Struct)
                {
                    // System 命名空间下的值类型（Guid/decimal/DateTime/Int128/Half/Vector3 等）没有 C++ 映射。
                    for (var ns = type.ContainingNamespace; ns != null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
                        if (ns.Name == "System" && ns.ContainingNamespace?.IsGlobalNamespace == true)
                            return false;
                    var namedType = (INamedTypeSymbol)type;
                    foreach (var field in namedType.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
                    {
                        if (!IsUnmanagedType(field.Type))
                            return false;
                    }
                    return true;
                }
            }
            return false;
        }

        public static bool IsUnmanagedTypeOrVoid(ITypeSymbol type) =>
            type.SpecialType == SpecialType.System_Void || IsUnmanagedType(type);

        /// <summary>
        /// 判断关系声明是否通过 Multiple 或 MaxTargets 启用多目标。
        /// 分析器不引用 EntJoy.ECS 程序集，通过 MetadataName + 特性名匹配识别。
        /// </summary>
        public static bool IsMultiRelationType(ITypeSymbol type, Compilation compilation)
        {
            if (type is not INamedTypeSymbol namedType || namedType.TypeKind != TypeKind.Struct) return false;
            if (!namedType.AllInterfaces.Any(i => i.ToDisplayString() == Config.TypeIRelationComponent)) return false;
            return namedType.GetAttributes().Any(ad =>
                ad.AttributeClass?.ToDisplayString() == Config.TypeRelationshipComponentAttribute &&
                ad.NamedArguments.Any(arg => (arg.Key == "Multiple" && arg.Value.Value is true)
                    || (arg.Key == "MaxTargets" && arg.Value.Value is int capacity && capacity > 0)));
        }

        public static bool IsRelationComponentType(ITypeSymbol type) =>
            type.AllInterfaces.Any(value => value.ToDisplayString() == Config.TypeIRelationComponent);

        /// <summary>
        /// 判断是否为「托管列表模式」多值关系（[RelationshipComponent(Multiple = true)] 且未指定 MaxTargets 或 MaxTargets &lt; 2）。
        /// 托管模式数据在 EntityManager 托管列表，不进 chunk 列 → Job 不可读，需 NT017 拦截。
        /// 定长多槽列模式（MaxTargets ≥ 2）占 chunk 列，Job 可读，不拦截。
        /// </summary>
        public static bool IsManagedMultiRelationType(ITypeSymbol type, Compilation compilation)
        {
            if (!IsMultiRelationType(type, compilation)) return false;
            foreach (var attr in type.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() != Config.TypeRelationshipComponentAttribute) continue;
                foreach (var namedArg in attr.NamedArguments)
                {
                    if (namedArg.Key == "MaxTargets" && namedArg.Value.Value is int v && v >= 2)
                        return false;   // 定长多槽列模式 → Job 可读
                }
                return true;   // MaxTargets 缺失或 < 2 → 托管模式
            }
            return true;
        }
    }
}
