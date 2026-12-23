using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// Compatibility facade for ISPC callers. AutoSIMD reads <see cref="SimdLoopModel"/> directly.
    /// </summary>
    internal sealed class DataParallelLoop
    {
        public SimdLoopModel Model { get; }
        public ForStatementSyntax Loop => Model.Loop;
        public string Counter => Model.Counter;
        public IntForLoop Range => Model.Range;

        private DataParallelLoop(SimdLoopModel model) => Model = model;

        public static DataParallelLoop? AnalyzeSole(BlockSyntax body, SemanticModel model, bool requireSameIndex = false)
        {
            var analyzed = SimdLoopModel.AnalyzeSole(body, model, requireSameIndex);
            return analyzed == null ? null : new DataParallelLoop(analyzed);
        }

        public static DataParallelLoop? Analyze(ForStatementSyntax loop, SemanticModel model, bool requireSameIndex = false)
        {
            var analyzed = SimdLoopModel.Analyze(loop, model, requireSameIndex);
            return analyzed == null ? null : new DataParallelLoop(analyzed);
        }

        public string DisjointRanges(string addressType) => SimdGuardEmitter.DisjointRanges(Model, addressType);

        public List<string> CppDisjointHelperCalls(bool useNativeArrayViews = false)
            => SimdGuardEmitter.CppHelperCalls(Model.AliasGuards, useNativeArrayViews);
    }
}
