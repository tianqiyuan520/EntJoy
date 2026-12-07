// 组件字段形态：摊平发射按标量槽重排前，先确认各列布局一致。
using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Linq;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// 摊平所需的组件布局：单字段 float/int/uint 向量包装，或 N 个同类型标量字段。
    /// 只判字段，不看语句；语句能否摊平由调用方判定。
    /// </summary>
    internal sealed class FlatShape
    {
        /// <summary>
        /// 单字段向量组件的布局：字段名、标量元素名、槽数。不是该形态则返回 false。
        /// </summary>
        internal static bool TryGetVectorField(INamedTypeSymbol type, out string fieldName, out string scalarType, out int slots)
        {
            fieldName = null;
            scalarType = null;
            slots = 0;
            var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToList();
            if (fields.Count != 1) return false;
            slots = VectorArity(fields[0].Type.Name, out scalarType);
            if (slots == 0) return false;
            fieldName = fields[0].Name;
            return true;
        }

        /// <summary>
        /// N 个同类型标量字段的组件布局：字段名按声明顺序、标量元素名、槽数。不是该形态则返回 false。
        /// </summary>
        internal static bool TryGetScalarFields(INamedTypeSymbol type, out List<string> fieldNames,
            out string scalarType, out int slots)
        {
            fieldNames = null;
            scalarType = null;
            slots = 0;
            var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToList();
            if (fields.Count < 2) return false;
            string element = ScalarElement(fields[0].Type);
            if (element == null || fields.Any(f => ScalarElement(f.Type) != element)) return false;
            fieldNames = fields.Select(f => f.Name).ToList();
            scalarType = element;
            slots = fields.Count;
            return true;
        }

        private static int VectorArity(string typeName, out string element)
        {
            element = null;
            if (typeName.Length < 2) return 0;
            char arity = typeName[typeName.Length - 1];
            if (arity is not ('2' or '3' or '4')) return 0;
            element = typeName.Substring(0, typeName.Length - 1) switch
            {
                "float" => "float",
                "int" => "int",
                "uint" => "unsigned int",
                _ => null,
            };
            return element == null ? 0 : arity - '0';
        }

        private static string ScalarElement(ITypeSymbol type)
            => type.SpecialType switch
            {
                SpecialType.System_Single => "float",
                SpecialType.System_Int32 => "int",
                SpecialType.System_UInt32 => "unsigned int",
                _ => null,
            };
    }
}
