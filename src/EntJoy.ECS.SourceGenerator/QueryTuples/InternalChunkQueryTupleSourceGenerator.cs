#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只在本程序集定义 World 时生成库内 3–16 元 Chunk 查询元组类型。</summary>
    internal sealed class InternalChunkQueryTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterSourceOutput(context.CompilationProvider, static (spc, compilation) =>
            {
                bool isEcsLibrary = compilation.GetTypeByMetadataName(Config.WorldFullName)?.ContainingAssembly is { } worldAssembly
                    && SymbolEqualityComparer.Default.Equals(worldAssembly, compilation.Assembly);
                if (!isEcsLibrary) return;
                for (int n = 3; n <= Config.MaxInlineQueryBuilderArity; n++)
                    spc.AddSource($"ChunkQueryTuple_{n}.g.cs",
                        SourceText.From(ChunkQueryTupleTemplates.GenerateTuple(n, "public"), Encoding.UTF8));
            });
        }
    }
}
