using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// IJobEntity（原生）Execute 体内的翻译器。
    ///
    /// 与 IJob/IJobParallelFor 一样，把 job 字段里的容器映射到 NativeArrayView：
    /// `Out[i]` → `__ej_view_Out.Data[i]`，`Out.Length` → `__ej_view_Out.Length`，
    /// `Out.GetUnsafePtr()` → `__ej_view_Out.Data`；裸指针字段保留 `name_ptr`。
    ///
    /// 沿用 <see cref="CppPointerStatementTranslator"/> 的指针与算术翻译，只增加实体路径入口。
    /// </summary>
    public sealed class CppEntityStatementTranslator : CppPointerStatementTranslator
    {
        protected override bool ContextScalarFieldsByReference => true;

        protected override bool SupportsNativeArrayForEach => false;

        public CppEntityStatementTranslator(SemanticModel semanticModel, INamedTypeSymbol jobStruct,
            bool useFastMath = false)
            : base(semanticModel, jobStruct, useFastMath)
        {
        }
    }
}
