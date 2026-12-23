using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace NativeTranspiler.Analyzer.Common
{
    internal static class NativeArrayViewAccess
    {
        private static readonly AsyncLocal<string?> ActivePrefix = new();
        private static readonly ConditionalWeakTable<Compilation, string> PrefixByCompilation = new();

        // Job fields bind a NativeArrayView reference; the per-compilation prefix avoids
        // colliding with source identifiers that use the default prefix.
        public static string View(string arrayName) => (ActivePrefix.Value ?? "__ej_view_") + arrayName;
        public static string Data(string arrayName) => View(arrayName) + ".Data";
        public static string Length(string arrayName) => View(arrayName) + ".Length";
        public static string ContextName => ActivePrefix.Value is null or "__ej_view_" ? "__ctx" : ActivePrefix.Value + "ctx";

        public static IDisposable UseCollisionSafePrefix(Compilation compilation)
        {
            string prefix = PrefixByCompilation.GetValue(compilation, static c =>
            {
                var names = new HashSet<string>(c.SyntaxTrees.SelectMany(tree => tree.GetRoot().DescendantTokens())
                    .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                    .Select(token => token.ValueText), StringComparer.Ordinal);
            string candidate = "__ej_view_";
            if (names.Contains("__ctx")) candidate += "_";
            while (names.Any(name => TextScan.HasPrefix(name, candidate)))
                candidate += "_";
                return candidate;
            });
            string? previous = ActivePrefix.Value;
            ActivePrefix.Value = prefix;
            return new PrefixRestore(previous);
        }

        private sealed class PrefixRestore : IDisposable
        {
            private readonly string? _previous;
            public PrefixRestore(string? previous) => _previous = previous;
            public void Dispose() => ActivePrefix.Value = _previous;
        }
    }
}
