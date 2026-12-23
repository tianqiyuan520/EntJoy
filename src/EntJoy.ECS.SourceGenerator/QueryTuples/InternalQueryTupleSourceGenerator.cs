#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只在本程序集定义 World 且没有引入已编译查询族时生成库内查询元组类型。</summary>
    internal sealed class InternalQueryTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterSourceOutput(context.CompilationProvider, static (spc, compilation) =>
            {
                bool isEcsLibrary = compilation.GetTypeByMetadataName(Config.WorldFullName)?.ContainingAssembly is { } worldAssembly
                    && SymbolEqualityComparer.Default.Equals(worldAssembly, compilation.Assembly)
                    && compilation.GetTypeByMetadataName(Config.QuerySelectionMetadataName) == null;
                if (!isEcsLibrary) return;
                for (int arity = 1; arity <= Config.MaxInlineQueryBuilderArity; arity++)
                    spc.AddSource($"QueryTuple_{arity}.g.cs",
                        SourceText.From(QueryTupleTemplates.GenerateTuple(arity, "public"), Encoding.UTF8));
            });
        }
    }
}
