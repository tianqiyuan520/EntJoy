using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace NativeTranspiler.Analyzer.Common
{
    internal static class SystemMathCall
    {
        private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<ISymbol, bool>> ScalarRequirements = new();

        internal static bool IsMapped(IMethodSymbol method) => SimdMathCapabilities.IsMapped(method);

        internal static string RoundVariant(IMethodSymbol method) => SimdMathCapabilities.RoundVariant(method);

        internal static string CppFunction(IMethodSymbol method, bool useFastMath,
            NativeTranspiler.SimdMathPrecision? precision = null)
            => SimdMathCapabilities.CppFunction(method, useFastMath, precision);

        internal static string CppVectorKernel(string name, NativeTranspiler.SimdMathPrecision precision)
            => SimdMathCapabilities.CppVectorKernel(name, precision);

        internal static bool UsesMathLibrary(string name) => SimdMathCapabilities.UsesMathLibrary(name);

        internal static bool HasUnsupportedType(IMethodSymbol method)
            => SimdMathCapabilities.HasUnsupportedType(method);

        // Fallible expressions require scalar execution so a failing element exits before subsequent writes.
        internal static bool RequiresScalar(ISymbol entry, Compilation compilation)
            => ScalarRequirements.GetValue(compilation, _ => new(SymbolEqualityComparer.Default))
                .GetOrAdd(entry, symbol => ContainsFallibleMath(symbol, compilation));

        /// <summary>Fallible math inside one candidate loop, including called static helpers.</summary>
        internal static bool RequiresScalar(SyntaxNode candidate, SemanticModel model)
        {
            var pending = new Stack<IMethodSymbol>();
            foreach (var invocation in candidate.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target) continue;
                if (IsMapped(target) && model.GetOperation(invocation) is IInvocationOperation call && SimdMathCapabilities.CanThrow(call))
                    return true;
                QueueHelper(target, model.Compilation, pending);
            }
            return ContainsFallibleMath(pending, model.Compilation, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        }

        private static bool ContainsFallibleMath(ISymbol entry, Compilation compilation)
        {
            var pending = new Stack<IMethodSymbol>();
            if (entry is IMethodSymbol method)
                pending.Push(method);
            else if (entry is INamedTypeSymbol job)
            {
                var execute = SymbolHelper.FindExecuteMethod(job);
                if (execute != null) pending.Push(execute);
            }
            return ContainsFallibleMath(pending, compilation, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        }

        private static bool ContainsFallibleMath(Stack<IMethodSymbol> pending, Compilation compilation, HashSet<IMethodSymbol> visited)
        {
            while (pending.Count != 0)
            {
                var current = pending.Pop();
                if (!visited.Add(current)) continue;
                var syntax = SymbolHelper.GetMethodSyntax(current);
                var body = (SyntaxNode?)syntax?.Body ?? syntax?.ExpressionBody?.Expression;
                if (body == null) continue;
                var model = compilation.GetSemanticModel(body.SyntaxTree);
                foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target) continue;
                    if (IsMapped(target) && model.GetOperation(invocation) is IInvocationOperation call && SimdMathCapabilities.CanThrow(call))
                        return true;
                    QueueHelper(target, compilation, pending);
                }
            }
            return false;
        }

        private static void QueueHelper(IMethodSymbol target, Compilation compilation, Stack<IMethodSymbol> pending)
        {
            if (target.IsStatic && SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, compilation.Assembly)
                && !NativeApiSurface.SkipsEmission(target.ContainingType?.ToDisplayString()))
                pending.Push(target);
        }

    }
}
