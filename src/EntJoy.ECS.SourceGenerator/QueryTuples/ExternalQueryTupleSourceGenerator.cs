#nullable enable
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只为引用 ECS 的消费方生成本程序集缺失的高元查询元组类型。</summary>
    internal sealed class ExternalQueryTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var arities = ArityScan.For(context, Config.QueryMethod, Config.WorldFullName);
            context.RegisterSourceOutput(context.CompilationProvider.Combine(arities), static (spc, input) =>
            {
                var compilation = input.Left;
                bool isConsumer = compilation.GetTypeByMetadataName(Config.WorldFullName)?.ContainingAssembly is { } worldAssembly
                    && !SymbolEqualityComparer.Default.Equals(worldAssembly, compilation.Assembly);
                if (!isConsumer) return;
                bool hasCanonicalQuerySurface = compilation.GetTypeByMetadataName("EntJoy.ECS.QuerySelection`16") != null;
                var unique = new SortedSet<int>();
                foreach (int arity in input.Right)
                    if (arity > 2 && (!hasCanonicalQuerySurface || arity > Config.MaxInlineQueryBuilderArity))
                        unique.Add(arity);
                foreach (int arity in unique)
                    spc.AddSource($"QueryTuple_{arity}.g.cs",
                        SourceText.From(QueryTupleTemplates.GenerateTuple(arity, "internal"), Encoding.UTF8));
            });
        }
    }
}
