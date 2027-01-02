using System;
using System.Globalization;

namespace NativeTranspiler.Analyzer
{
    /// <summary>
    /// C# → C++ 数值字面量后缀归一化（Windows/LLP64 差异的唯一真值来源）。
    ///
    /// 差异背景：C# 的 `1UL` / `1L` 是 64 位（`ulong` / `long`），而 C++ 在 Windows/LLP64 下
    /// `1UL` / `1L` 只有 32 位。若不归一化，`(1UL &lt;&lt; 40) &gt;&gt; 32` 这类表达式会从 256 变成 -4，
    /// 位掩码/移位类内核会静默错值（历史实测：50,000 实体 enable 位图错 78%）。
    ///
    /// 标量转译器（<see cref="Cpp.CppPointerStatementTranslator.NormalizeNumericLiteral"/>）一直走这条规则；
    /// SIMD 表达式转译器此前漏了它 ⇒ 同一条 `SetBits` 的向量化部分仍然是错的。
    /// 现在两边共用本方法，避免再出现"同一规则两处实现、只修一处"的分叉。
    /// </summary>
    internal static class CppNumericLiteral
    {
        internal static string FormatConstant(object? value) => value switch
        {
            null => "nullptr",
            float f when float.IsNaN(f) => "std::numeric_limits<float>::quiet_NaN()",
            float f when float.IsInfinity(f) => (f < 0 ? "-" : "") + "std::numeric_limits<float>::infinity()",
            float f => RealLiteral(f.ToString("R", CultureInfo.InvariantCulture)) + "f",
            double d when double.IsNaN(d) => "std::numeric_limits<double>::quiet_NaN()",
            double d when double.IsInfinity(d) => (d < 0 ? "-" : "") + "std::numeric_limits<double>::infinity()",
            double d => RealLiteral(d.ToString("R", CultureInfo.InvariantCulture)),
            int i when i == int.MinValue => "(-2147483647 - 1)",
            uint u => u.ToString(CultureInfo.InvariantCulture) + "u",
            long l when l == long.MinValue => "(-9223372036854775807ll - 1ll)",
            long l => l.ToString(CultureInfo.InvariantCulture) + "ll",
            ulong u => u.ToString(CultureInfo.InvariantCulture) + "ull",
            bool b => b ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
        };

        private static string RealLiteral(string number)
            => number.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 ? number : number + ".0";

        /// <summary>
        /// C++ 数值字面量：按 Roslyn token 值的实际类型选择位宽与后缀；整数保留原拼写（含十六进制），
        /// 浮点以 round-trip 文本输出，避免依赖源码字面量文本后缀猜测 CLR 类型。
        /// </summary>
        internal static string FormatToken(object? value, string sourceText)
        {
            switch (value)
            {
                case float f:
                    return FormatConstant(f);
                case double d:
                    return FormatConstant(d);
                case decimal m:
                    return m.ToString(CultureInfo.InvariantCulture);
                case long l:
                    return FormatConstant(l);
                case ulong u:
                    return FormatConstant(u);
                case uint _:
                    // C# 的十进制无后缀字面量在 int.MaxValue 之上是 uint；C++ 在 LLP64 下会把同样
                    // 的十进制字面量选成 64 位 long long，必须显式加 u 固定为 32 位无符号。
                    if (sourceText.EndsWith("u", StringComparison.OrdinalIgnoreCase)) return sourceText;
                    return sourceText + "u";
                case int _:
                case short _:
                case ushort _:
                case byte _:
                case sbyte _:
                    return sourceText;
                default:
                    return sourceText;
            }
        }
    }
}
