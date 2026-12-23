#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using EntJoy.Analyzer;

namespace EntJoy.ECS.SourceGenerator
{
    // 职责：把带基列表的候选类型绑定为 JobCandidate，并完成 Execute 选择、参数分类与防御性复制分析；不发射源码。
    internal sealed partial class IJobEntitySourceGenerator : IIncrementalGenerator
    {
        // 快速语法过滤只要求 struct/record 带基列表；是否实现 IJobEntity、Execute 是否唯一由语义模型确认。
        private static bool IsCandidate(SyntaxNode node)
        {
            return node is TypeDeclarationSyntax s &&
                   (s is StructDeclarationSyntax || s is RecordDeclarationSyntax) &&
                   s.BaseList != null;
        }

        /// <summary>把类型绑定为待生成候选；非结构体、未实现 IJobEntity 或无可用 Execute 时返回 null。</summary>
        private static JobCandidate? GetJob(GeneratorSyntaxContext context, CancellationToken ct)
        {
            if (context.Node is not TypeDeclarationSyntax candidate)
                return null;

            var model = context.SemanticModel;
            if (model.GetDeclaredSymbol(candidate, ct) is not INamedTypeSymbol jobType)
                return null;
            if (jobType.TypeKind != TypeKind.Struct) return null;

            bool isEntity = jobType.AllInterfaces.Any(i => i.ToDisplayString() == Config.IJobEntityFullName);
            bool isChunk = jobType.AllInterfaces.Any(i => i.ToDisplayString() == Config.IJobChunkFullName);
            if (!isEntity && !isChunk)
                return null;

            // [NativeTranspile] 的 Job 路由到原生路径（NativeExports.Schedule_* / RunImmediate_*）
            // 非 [NativeTranspile] 的 IJobEntity 走托管路径（IJobChunk 适配器）；
            // 非 [NativeTranspile] 的 IJobChunk 无需生成（ChunkJobExtensions 直接可用）。
            var nativeTranspileAttr = jobType.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == Config.NativeTranspileAttributeFullName);
            bool isNativeTranspiled = nativeTranspileAttr != null;
            if (isChunk && !isNativeTranspiled)
                return null;

            var selection = ExecuteMethodSelector.Select(jobType, Config.Execute);
            var execute = selection.Method;
            if (execute == null || execute.Parameters.Length == 0)
                return null;

            var executeTree = execute.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree;
            if (executeTree != null && executeTree != model.SyntaxTree)
                model = model.Compilation.GetSemanticModel(executeTree);
            return new JobCandidate(jobType, execute, model, isNativeTranspiled, isEntity,
                AnalyzeDefensiveCopies(model, execute, ct), selection.Ambiguous, JobQueryFilters.Analyze(jobType, execute));
        }

        /// <summary>
        /// 标记需要保留 <c>in</c> 参数防御性副本语义的参数下标：body 经只读参数调用非 readonly
        /// 成员（方法、属性、索引器）时，逐实体必须经 <c>ref readonly</c> 局部访问，副本才由编译器产生。
        /// 纯字段读取不产生副本，不受影响。
        /// </summary>
        private static bool[] AnalyzeDefensiveCopies(SemanticModel model, IMethodSymbol execute, CancellationToken ct)
        {
            var flags = new bool[execute.Parameters.Length];
            if (execute.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is not MethodDeclarationSyntax method)
                return flags;
            var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body == null) return flags;

            var readonlyParams = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
            for (int i = 0; i < execute.Parameters.Length; i++)
            {
                var parameter = execute.Parameters[i];
                if (IsEntityParam(parameter) || parameter.RefKind == RefKind.None || parameter.RefKind == RefKind.Ref)
                    continue;
                readonlyParams[parameter] = i;
            }
            if (readonlyParams.Count == 0) return flags;

            foreach (var node in body.DescendantNodes())
            {
                ISymbol? member;
                IParameterSymbol? receiver;
                switch (node)
                {
                    case MemberAccessExpressionSyntax access:
                        member = model.GetSymbolInfo(access, ct).Symbol;
                        receiver = ResolveRootParameter(model, access.Expression, ct);
                        break;
                    case ElementAccessExpressionSyntax element:
                        member = model.GetSymbolInfo(element, ct).Symbol;
                        receiver = ResolveRootParameter(model, element.Expression, ct);
                        break;
                    default:
                        continue;
                }
                if (receiver == null || !readonlyParams.TryGetValue(receiver, out int index)) continue;
                bool mutating = member switch
                {
                    IMethodSymbol m => !m.IsReadOnly,
                    IPropertySymbol p => !p.IsReadOnly,
                    _ => false,
                };
                if (mutating) flags[index] = true;
            }
            return flags;
        }

        /// <summary>沿 <c>a.b[c]</c> 链回溯到最内层标识符，返回其参数符号。</summary>
        private static IParameterSymbol? ResolveRootParameter(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
        {
            while (true)
            {
                switch (expression)
                {
                    case IdentifierNameSyntax:
                        return model.GetSymbolInfo(expression, ct).Symbol as IParameterSymbol;
                    case MemberAccessExpressionSyntax access:
                        expression = access.Expression;
                        break;
                    case ElementAccessExpressionSyntax element:
                        expression = element.Expression;
                        break;
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        break;
                    default:
                        return null;
                }
            }
        }
    }
}
