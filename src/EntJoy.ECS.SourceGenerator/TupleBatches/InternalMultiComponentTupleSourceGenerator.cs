#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace EntJoy.ECS.SourceGenerator
{
    /// <summary>仅在 ECS 库本体编译时生成 partial EntityManager / EntityQuery 的直接实现重载。</summary>
    internal sealed class InternalMultiComponentTupleSourceGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var isEcsLibrary = context.CompilationProvider.Select(static (compilation, _) =>
            {
                var manager = compilation.GetTypeByMetadataName(Config.EntityManagerFullName);
                return manager != null && SymbolEqualityComparer.Default.Equals(manager.ContainingAssembly, compilation.Assembly);
            });
            context.RegisterSourceOutput(isEcsLibrary, static (spc, generate) =>
            {
                if (!generate) return;
                spc.AddSource("EntityManager.MultiComponent.Generated.g.cs",
                    SourceText.From(MultiComponentTupleTemplates.GenerateLibrary(), Encoding.UTF8));
            });
        }
    }
}
