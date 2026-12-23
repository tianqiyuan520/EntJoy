using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    [Generator]
    public partial class NativeTranspilerGenerator : IIncrementalGenerator
    {
        // 不参与发射的类型见 NativeApiSurface.SkipsEmission。

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterPostInitializationOutput(ctx =>
                ctx.AddSource($"{RuntimeApi.AttributeName}Attribute.g.cs", RuntimeApi.GenerateAttributeSource()));

            var optionsProvider = context.AnalyzerConfigOptionsProvider;

            var methodProvider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: (n, _) => n is MethodDeclarationSyntax m &&
                                         m.AttributeLists.Count > 0 &&
                                         m.Modifiers.Any(SyntaxKind.StaticKeyword),
                    transform: (ctx, ct) => GetMethodSymbol(ctx, ct))
                .Where(m => m != null).Collect()
                .Select(static (symbols, _) => DistinctMethods(symbols));

            var structProvider = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: (n, _) => n is StructDeclarationSyntax s && s.AttributeLists.Count > 0,
                    transform: (ctx, ct) => GetJobStructSymbol(ctx, ct))
                .Where(s => s != null).Collect()
                .Select(static (symbols, _) => DistinctJobs(symbols));

            var combined = context.CompilationProvider
                .Combine(optionsProvider)
                .Combine(methodProvider)
                .Combine(structProvider)
                .Select((tuple, _) => new NativeTranspilerContext(
                    tuple.Left.Left.Left, tuple.Left.Left.Right,
                    tuple.Left.Right, tuple.Right));

            context.RegisterSourceOutput(combined, EmitAll);
        }

        private static ImmutableArray<IMethodSymbol?> DistinctMethods(ImmutableArray<IMethodSymbol?> symbols)
        {
            var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var result = ImmutableArray.CreateBuilder<IMethodSymbol?>();
            foreach (var symbol in symbols)
                if (symbol != null && seen.Add(symbol)) result.Add(symbol);
            return result.ToImmutable();
        }

        private static ImmutableArray<INamedTypeSymbol?> DistinctJobs(ImmutableArray<INamedTypeSymbol?> symbols)
        {
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var result = ImmutableArray.CreateBuilder<INamedTypeSymbol?>();
            foreach (var symbol in symbols)
                if (symbol != null && seen.Add(symbol)) result.Add(symbol);
            return result.ToImmutable();
        }
    }
}
