using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public class CppBatchStatementTranslator : CppPointerStatementTranslator
    {
        protected override bool ContextScalarFieldsByReference => true;

        private readonly string _originalIndexName;
        private readonly string _newIndexName;
        private readonly string _originalCountName;
        private readonly string _newCountName;

        public CppBatchStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            string originalIndexName, string newIndexName, bool useFastMath = false,
            string originalCountName = null, string newCountName = null)
            : base(semanticModel, jobStruct, useFastMath)
        {
            _originalIndexName = originalIndexName;
            _newIndexName = newIndexName;
            // IJobParallelForBatch 的 Execute(int startIndex, int count)：第二个形参同样要映射到 C++
            // 侧批函数形参名 `__count`（否则体内引用 `count` 会生成未声明的标识符）。
            _originalCountName = originalCountName;
            _newCountName = newCountName;
        }

        protected override void TranslateIdentifier(IdentifierNameSyntax identifier)
        {
            string name = identifier.Identifier.Text;
            if (name == _originalIndexName && (identifier.SyntaxTree != _semanticModel.SyntaxTree
                || SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is IParameterSymbol))
            {
                _builder.Append(_newIndexName);
                return;
            }
            if (_originalCountName != null && name == _originalCountName
                && (identifier.SyntaxTree != _semanticModel.SyntaxTree
                    || SymbolHelper.GetBoundSymbol(_semanticModel, identifier) is IParameterSymbol))
            {
                _builder.Append(_newCountName);
                return;
            }
            // 委托给基类处理常量内联、指针字段和值字段
            base.TranslateIdentifier(identifier);
        }
    }
}
