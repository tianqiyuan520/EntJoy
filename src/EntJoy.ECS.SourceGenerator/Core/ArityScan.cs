using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>按方法名扫描泛型实参个数：把增量管线的三段样板收敛成一次调用，各生成器共用同一份判定。</summary>
    internal static class ArityScan
    {
        public static IncrementalValueProvider<ImmutableArray<int>> For(
            IncrementalGeneratorInitializationContext context,
            string methodName,
            string receiverFullName)
            => context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: (node, _) => TupleQuerySyntax.IsCandidate(node, methodName),
                    transform: (ctx, ct) => TupleQuerySyntax.GetArity(ctx, ct, receiverFullName))
                .Where(static arity => arity > 0)
                .Collect();
    }
}
