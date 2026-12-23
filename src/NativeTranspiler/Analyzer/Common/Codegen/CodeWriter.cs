using System.Text;

namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// 带缩进跟踪的源码写入器：调用点只写这一行的内容，前导空格由层级决定。
    /// </summary>
    /// <remarks>
    /// 只包一个已有的 <see cref="StringBuilder"/>，不改变拼接顺序，因此产物逐字节不变。
    /// 块结构用 <see cref="Open"/> / <see cref="Close"/> 表达，读起来与它发射的 C++ 同形。
    /// </remarks>
    internal sealed class CodeWriter
    {
        private readonly StringBuilder _sb;

        internal CodeWriter(StringBuilder sb, int level)
        {
            _sb = sb;
            Level = level;
        }

        /// <summary>当前层级，1 = 函数体内一级 = 4 空格。</summary>
        internal int Level { get; private set; }

        /// <summary>写一行，前面按层级补空格。</summary>
        internal void Line(string text) => LineAt(Level, text);

        /// <summary>
        /// 在指定层级写一行，与当前层级无关。
        /// 用于"缩进层级与括号不吻合"的段落，例如标签排在右括号之前却按外层缩进的情况。
        /// </summary>
        internal void LineAt(int level, string text) => AppendAt(_sb, level, text);

        // 逐行片段可能来自按 \n 拆分的 Windows 文本，末尾仍带 \r；AppendLine 会再补一组行尾。
        /// <summary>
        /// 不建实例的逐行发射：适合一段平铺输出、没有块结构的发射函数。
        /// 配 <c>using static NativeTranspiler.Analyzer.Common.CodeWriter;</c> 后调用点写作 <c>LineAt(sb, 1, "…")</c>。
        /// </summary>
        internal static void AppendAt(StringBuilder sb, int level, string text)
            => sb.Append(' ', level * 4).AppendLine(text.TrimEnd('\r'));

        /// <summary>写开块头、写 <c>{</c>，然后进入下一层。</summary>
        internal void Open(string header)
        {
            Line(header);
            Line("{");
            Level++;
        }

        /// <summary>退出本层并写 <c>}</c>；<paramref name="suffix"/> 直接接在右括号之后（如 <c>;</c>）。</summary>
        internal void Close(string suffix = "")
        {
            Level--;
            Line("}" + suffix);
        }
    }
}
