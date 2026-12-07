using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// bool 条件字段的常量特化组合：字段与取值一一对应，成对传递。
    /// </summary>
    /// <remarks>
    /// 两个平行列表分开传时容易长度不一致，且每处调用都要写两遍同样的配对循环。
    /// 收成一个对象后，配对只在这里做一次。
    /// </remarks>
    public sealed class BoolVariant
    {
        public readonly List<IFieldSymbol> Fields;
        public readonly List<bool> Values;

        public BoolVariant(List<IFieldSymbol> fields, List<bool> values)
        {
            Fields = fields;
            Values = values;
        }

        /// <summary>模板形参名：每个 bool 字段一个 constexpr 模板参数。</summary>
        public static string TemplateParamName(IFieldSymbol field) => "__b_" + field.Name;

        /// <summary>`template&lt;bool __b_A, bool __b_B&gt;` 的形参列表。</summary>
        public string TemplateParamList()
        {
            var parts = new List<string>(Fields.Count);
            for (int i = 0; i < Fields.Count; i++)
                parts.Add("bool " + TemplateParamName(Fields[i]));
            return string.Join(", ", parts);
        }

        /// <summary>实例化实参：`false, true` 这种字面量序列。</summary>
        public string TemplateArguments()
        {
            var parts = new List<string>(Fields.Count);
            for (int i = 0; i < Fields.Count; i++)
                parts.Add(Values[i] ? "true" : "false");
            return string.Join(", ", parts);
        }

        /// <summary>把字段名映射到模板形参名（供需要字符串常量的发射器使用）。</summary>
        public void BindTemplateNames(Dictionary<string, string> target)
        {
            for (int i = 0; i < Fields.Count; i++)
                target[Fields[i].Name] = TemplateParamName(Fields[i]);
        }
        /// <summary>按 true/false 文本写入目标表（供需要字符串常量的发射器使用）。</summary>
        public void BindText(Dictionary<string, string> target)
        {
            for (int i = 0; i < Fields.Count; i++)
                target[Fields[i].Name] = Values[i] ? "true" : "false";
        }
    }
}
