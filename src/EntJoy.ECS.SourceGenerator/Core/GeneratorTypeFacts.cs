using Microsoft.CodeAnalysis;

namespace EntJoy.ECS.SourceGenerator
{
    internal static class GeneratorTypeFacts
    {
        /// <summary>生成代码位于被生成类型之外，只能引用当前程序集可访问且非泛型的类型链。</summary>
        internal static bool IsAccessibleAndNonGeneric(INamedTypeSymbol type)
        {
            for (var current = type; current != null; current = current.ContainingType)
            {
                if (current.IsGenericType) return false;
                if (current.IsFileLocal) return false;
                if (current.DeclaredAccessibility is not (
                    Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                    return false;
            }
            return true;
        }
    }
}
