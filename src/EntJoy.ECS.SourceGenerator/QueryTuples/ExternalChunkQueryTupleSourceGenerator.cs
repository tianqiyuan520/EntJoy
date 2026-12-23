#nullable enable
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只为引用 ECS 的消费方生成本程序集缺失的高元 Chunk 查询类型。</summary>
    internal sealed class ExternalChunkQueryTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var queryArities = ArityScan.For(context, Config.QueryMethod, Config.WorldFullName);
            var chunkArities = ArityScan.For(context, Config.QueryChunksMethod, Config.WorldFullName);
            var collected = context.CompilationProvider.Combine(queryArities.Combine(chunkArities));
            context.RegisterSourceOutput(collected, static (spc, input) =>
            {
                var compilation = input.Left;
                bool isConsumer = compilation.GetTypeByMetadataName(Config.WorldFullName)?.ContainingAssembly is { } worldAssembly
                    && !SymbolEqualityComparer.Default.Equals(worldAssembly, compilation.Assembly);
                if (!isConsumer) return;
                bool hasCanonicalQuerySurface = compilation.GetTypeByMetadataName("EntJoy.ECS.ChunkEnumerable`16") != null;
                var unique = new SortedSet<int>();
                foreach (var arities in new[] { input.Right.Left, input.Right.Right })
                    foreach (var n in arities)
                        if (n > 2 && (!hasCanonicalQuerySurface || n > Config.MaxInlineQueryBuilderArity))
                            unique.Add(n);
                foreach (var n in unique)
                    spc.AddSource($"ChunkQueryTuple_{n}.g.cs",
                        SourceText.From(ChunkQueryTupleTemplates.GenerateTuple(n, "internal"), Encoding.UTF8));
            });
        }
    }
}
