#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>仅在引用 ECS 的消费方编译时，扫描显式高元调用并生成 internal 扩展方法。</summary>
    internal sealed class ExternalMultiComponentTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var requestedArities = context.SyntaxProvider.CreateSyntaxProvider(
                    predicate: static (node, _) => IsHighArityCandidate(node),
                    transform: static (ctx, ct) => GetRequestedArity(ctx, ct))
                .Where(static arity => arity > 0)
                .Collect();
            var isConsumer = context.CompilationProvider.Select(static (compilation, _) =>
            {
                var manager = compilation.GetTypeByMetadataName(Config.EntityManagerFullName);
                return manager != null && !SymbolEqualityComparer.Default.Equals(manager.ContainingAssembly, compilation.Assembly);
            });
            context.RegisterSourceOutput(isConsumer.Combine(requestedArities), static (spc, input) =>
            {
                if (!input.Left) return;
                foreach (int arity in input.Right.Distinct().OrderBy(x => x))
                    spc.AddSource($"MultiComponentAndQueryBatch_{arity}.g.cs",
                        SourceText.From(MultiComponentTupleTemplates.GenerateConsumer(arity), Encoding.UTF8));
            });
        }

        private static bool IsHighArityCandidate(SyntaxNode node)
            => node is InvocationExpressionSyntax invocation
                && invocation.Expression is MemberAccessExpressionSyntax member
                && member.Name is GenericNameSyntax generic
                && generic.TypeArgumentList.Arguments.Count > Config.MaxInlineBatchTupleArity;

        private static int GetRequestedArity(GeneratorSyntaxContext context, CancellationToken cancellationToken)
        {
            if (context.Node is not InvocationExpressionSyntax invocation
                || invocation.Expression is not MemberAccessExpressionSyntax member
                || member.Name is not GenericNameSyntax generic)
                return -1;
            int arity = generic.TypeArgumentList.Arguments.Count;
            if (arity <= Config.MaxInlineBatchTupleArity) return -1;
            var type = context.SemanticModel.GetTypeInfo(member.Expression, cancellationToken).Type;
            string name = type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
            if (name.StartsWith("global::", StringComparison.Ordinal)) name = name.Substring("global::".Length);
            string method = generic.Identifier.Text;
            if (name == Config.EntityManagerFullName && (method == "Get" || method == "Set" || method == "TryGet"))
                return arity;
            if (name == Config.EntityQueryFullName && (method == "SetComponents" || method == "ToComponentTupleArray"))
                return arity;
            return -1;
        }
    }
}
