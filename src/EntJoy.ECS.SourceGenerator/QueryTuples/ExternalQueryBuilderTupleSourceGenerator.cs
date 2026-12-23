#nullable enable
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只为引用 ECS 的消费方按显式 WithAll 调用点生成高元 ref 扩展。</summary>
    internal sealed class ExternalQueryBuilderTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var arities = ArityScan.For(context, Config.WithAllMethod, Config.QueryBuilderFullName);
            context.RegisterSourceOutput(context.CompilationProvider.Combine(arities), static (spc, input) =>
            {
                var compilation = input.Left;
                bool isConsumer = compilation.GetTypeByMetadataName(Config.QueryBuilderFullName)?.ContainingAssembly is { } queryBuilderAssembly
                    && !SymbolEqualityComparer.Default.Equals(queryBuilderAssembly, compilation.Assembly);
                if (!isConsumer) return;
                var unique = new SortedSet<int>();
                foreach (int n in input.Right)
                    if (n > Config.MaxInlineQueryBuilderArity) unique.Add(n);
                foreach (int n in unique)
                    spc.AddSource($"QueryBuilderWithAll_{n}.g.cs",
                        SourceText.From(QueryBuilderTupleTemplates.GenerateRefExtension(n), Encoding.UTF8));
            });
        }
    }
}
