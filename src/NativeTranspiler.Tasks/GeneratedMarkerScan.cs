using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NativeTranspiler.Tasks
{
    /// <summary>
    /// 生成物的"静默降级"扫描：生成器碰到未支持的语句/表达式会写标记而不是静默丢弃，
    /// 命中标记即让构建失败，把问题挡在"编译通过但算错"之前。
    /// </summary>
    /// <remarks>
    /// 与 MSBuild 任务解耦，便于单测覆盖扫描范围（尤其"头内联"的助手函数体）。
    /// </remarks>
    public static class GeneratedMarkerScan
    {
        private static readonly string[] Markers = { "__ENTJOY_UNSUPPORTED", "Unsupported Interlocked method" };

        /// <summary>
        /// 汇总需要扫描的生成物：调用方给的 .cpp、生成器写在输出目录的 .ispc 与 .h。
        /// `*_ispc.h` 是 ispc.exe 生成的常量头，不含翻译体，排除。
        /// </summary>
        public static string[] CollectSources(string codeGenDir, IEnumerable<string> cppFiles)
        {
            var sources = new List<string>();
            if (cppFiles != null) sources.AddRange(cppFiles.Where(f => !string.IsNullOrEmpty(f)));
            if (!string.IsNullOrEmpty(codeGenDir) && Directory.Exists(codeGenDir))
            {
                sources.AddRange(Directory.GetFiles(codeGenDir, "*.ispc"));
                sources.AddRange(Directory.GetFiles(codeGenDir, "*.h")
                    .Where(h => !Path.GetFileName(h).EndsWith("_ispc.h", StringComparison.OrdinalIgnoreCase)));
            }
            return sources.ToArray();
        }

        /// <summary>返回 `文件名(行号): 文本` 形式的命中项；空列表表示干净。</summary>
        public static IReadOnlyList<string> FindOffenders(IEnumerable<string> files)
        {
            var offenders = new List<string>();
            if (files == null) return offenders;
            foreach (var file in files)
            {
                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch { continue; }
                for (int i = 0; i < lines.Length; i++)
                {
                    foreach (var marker in Markers)
                    {
                        if (lines[i].IndexOf(marker, StringComparison.Ordinal) < 0) continue;
                        offenders.Add($"{Path.GetFileName(file)}({i + 1}): {lines[i].Trim()}");
                        break;
                    }
                }
            }
            return offenders;
        }
    }
}
