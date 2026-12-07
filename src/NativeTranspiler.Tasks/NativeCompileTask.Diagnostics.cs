using Microsoft.Build.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace NativeTranspiler.Tasks
{
    public partial class NativeCompileTask
    {

        /// <summary>
        /// 扫描生成物里的"静默失败"标记。生成器碰到未支持的语句/表达式形态会写标记而非静默丢弃；
        /// 命中即让构建失败，把问题挡在"编译通过但算错"之前。
        /// 只认前缀，不再逐个列举标记名 —— 历史上新增一类静默降级却忘了加进扫描表，
        /// 结果产物照样算错且构建成功。
        /// </summary>
        private bool CheckGeneratedMarkers(string[] generatedFiles)
        {
            var offenders = GeneratedMarkerScan.FindOffenders(generatedFiles).ToList();

            if (offenders.Count == 0)
                return true;

            Log.LogError(
                "NativeTranspiler generated silently-degraded code — refusing to compile and ship it. " +
                "Unsupported constructs are emitted as markers (prefix __ENTJOY_UNSUPPORTED) instead of " +
                "dropping the statement / returning a silent 0; either fix the generator or avoid the " +
                "construct in the affected job.");
            foreach (var line in offenders.Distinct().Take(40))
                Log.LogError("  " + line);
            return false;
        }

        /// <summary>
        /// 产物由哪个生成器生成，就以那条记录为准复核：stamp 里带着生成器程序集的绝对路径与内容哈希。
        /// 生成器程序集在同一次构建里被替换、而 Roslyn 内容哈希门控跳过了重新生成，此时产物属于旧版，
        /// 编译它会得到与源码不一致的 C++，因此直接失败并给出可执行的下一步。
        /// 路径来自实际加载的程序集，不做配置目录推断；记录为空（单文件发布等）时放弃校验。
        /// </summary>
        private void FailIfGeneratedArtifactsStale()
        {
            try
            {
                var stampPath = Path.Combine(NativeCodeGenDir, "generator.stamp");
                if (!File.Exists(stampPath)) return;

                string stampedPath = null;
                string stampedHash = null;
                foreach (var line in File.ReadAllLines(stampPath))
                {
                    if (line.StartsWith("generatorPath=", StringComparison.Ordinal))
                        stampedPath = line.Substring("generatorPath=".Length).Trim();
                    else if (line.StartsWith("generatorHash=", StringComparison.Ordinal))
                        stampedHash = line.Substring("generatorHash=".Length).Trim();
                }
                if (string.IsNullOrEmpty(stampedPath) || string.IsNullOrEmpty(stampedHash)) return;
                if (!File.Exists(stampedPath)) return;
                var current = ComputeFileHash(stampedPath);
                if (string.IsNullOrEmpty(current) ||
                    string.Equals(current, stampedHash, StringComparison.OrdinalIgnoreCase))
                    return;

                Log.LogError(
                    "Generated C++ was produced by a different generator assembly than the one now present: " +
                    $"{stampedPath} ({Short(stampedHash)} -> {Short(current)}). " +
                    "The artifacts do not match the current generator. Regenerate before compiling them: " +
                    "touch any source file included in the project (or delete its obj/<Configuration>) and rebuild.");
            }
            catch { /* 诊断失败不影响构建 */ }
        }

        /// <summary>取哈希前 8 位用于日志（Tasks 工程是 C# 7.3，没有范围运算符）。</summary>
        private static string Short(string hash) =>
            string.IsNullOrEmpty(hash) ? "<none>" : hash.Substring(0, Math.Min(8, hash.Length));

        /// <summary>stamp 记录的生成器程序集路径；无记录返回 null。</summary>
        private string StampedGeneratorPath()
        {
            try
            {
                var stampPath = Path.Combine(NativeCodeGenDir, "generator.stamp");
                if (!File.Exists(stampPath)) return null;
                foreach (var line in File.ReadAllLines(stampPath))
                {
                    if (line.StartsWith("generatorPath=", StringComparison.Ordinal))
                    {
                        var path = line.Substring("generatorPath=".Length).Trim();
                        return string.IsNullOrEmpty(path) ? null : path;
                    }
                }
            }
            catch { /* 诊断失败不影响构建 */ }
            return null;
        }

        /// <summary>本次产物对应的生成器程序集（来自 stamp），存在才返回。</summary>
        private string StampedGeneratorAssembly()
        {
            var path = StampedGeneratorPath();
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? path : null;
        }

    }
}
