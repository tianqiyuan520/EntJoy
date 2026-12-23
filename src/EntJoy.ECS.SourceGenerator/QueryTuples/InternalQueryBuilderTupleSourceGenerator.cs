#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>只在本程序集定义 QueryBuilder 且没有引入已编译查询族时生成库内 WithAll 实例重载。</summary>
    internal sealed class InternalQueryBuilderTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterSourceOutput(context.CompilationProvider, static (spc, compilation) =>
            {
                bool isEcsLibrary = compilation.GetTypeByMetadataName(Config.QueryBuilderFullName)?.ContainingAssembly is { } queryBuilderAssembly
                    && SymbolEqualityComparer.Default.Equals(queryBuilderAssembly, compilation.Assembly)
                    && compilation.GetTypeByMetadataName(Config.QuerySelectionMetadataName) == null;
                if (!isEcsLibrary) return;
                for (int arity = Config.MinTupleArity; arity <= Config.MaxInlineQueryBuilderArity; arity++)
                    spc.AddSource($"QueryBuilderWithAllInstance_{arity}.g.cs",
                        SourceText.From(QueryBuilderTupleTemplates.GenerateInstanceMethod(arity), Encoding.UTF8));
            });
        }
    }
}
