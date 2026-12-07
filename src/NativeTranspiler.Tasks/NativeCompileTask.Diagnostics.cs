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
        /// 生成器程序集与"产物生成时的生成器"不一致 ⇒ 本轮编译的是上一版产物。
        /// 成因：Roslyn 的 CoreCompile 内容哈希门控会让"只改生成器、不改 C# 源"的构建整轮不跑源生成器，
        /// 而本任务的哈希门控又会跳过 CMake —— 两边都跳过，且没有任何提示（实测反复踩）。
        /// 判据用内容哈希（生成器自己写在 generator.stamp 里）而不是时间戳：
        /// 单纯重编生成器但内容未变不应打扰用户。命中即报错：编译旧产物比构建失败更糟。
        /// </summary>
        private void FailIfGeneratedArtifactsStale()
        {
            try
            {
                var generatorDll = TryFindGeneratorAssembly();
                if (generatorDll == null) return;

                var stampPath = Path.Combine(NativeCodeGenDir, "generator.stamp");
                if (!File.Exists(stampPath)) return;

                string stamped = null;
                foreach (var line in File.ReadAllLines(stampPath))
                {
                    const string prefix = "generatorHash=";
                    if (line.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        stamped = line.Substring(prefix.Length).Trim();
                        break;
                    }
                }
                if (string.IsNullOrEmpty(stamped)) return;

                var current = ComputeFileHash(generatorDll);
                if (string.IsNullOrEmpty(current) ||
                    string.Equals(current, stamped, StringComparison.OrdinalIgnoreCase))
                    return;

                Log.LogError(
                    "The generator assembly changed but the generated sources were NOT regenerated " +
                    $"(stamp says {Short(stamped)}, generator is {Short(current)}). " +
                    "Roslyn's CoreCompile content-hash gating can skip the source generator entirely, and this task then " +
                    "compiles the previous artifacts. Force a full regeneration: delete the project's " +
                    ".godot\\mono\\temp\\obj\\<Configuration> (or obj\\<Configuration>), NativeTranspiler_Generated\\build " +
                    "and NativeTranspiler_Generated\\native_compile.hash, then rebuild.");
            }
            catch { /* 诊断失败不影响构建 */ }
        }

        /// <summary>取哈希前 8 位用于日志（Tasks 工程是 C# 7.3，没有范围运算符）。</summary>
        private static string Short(string hash) =>
            string.IsNullOrEmpty(hash) ? "<none>" : hash.Substring(0, Math.Min(8, hash.Length));

        /// <summary>
        /// 按仓库布局（src/NativeTranspiler.Tasks 与 src/NativeTranspiler 平级）从任务程序集位置推生成器程序集；
        /// 找不到返回 null（外部消费者可继续不配置任何东西）。
        /// </summary>
        private string TryFindGeneratorAssembly()
        {
            try
            {
                // .../src/NativeTranspiler.Tasks/bin/<Cfg>/netstandard2.0/NativeTranspiler.Tasks.dll
                var tasksDll = typeof(NativeCompileTask).Assembly.Location;
                if (string.IsNullOrEmpty(tasksDll)) return null;
                var tfmDir = Path.GetDirectoryName(tasksDll);                 // .../netstandard2.0
                if (string.IsNullOrEmpty(tfmDir)) return null;
                var cfgDir = Path.GetDirectoryName(tfmDir);                   // .../<Cfg>
                if (string.IsNullOrEmpty(cfgDir)) return null;
                var binDir = Path.GetDirectoryName(cfgDir);                   // .../bin
                if (string.IsNullOrEmpty(binDir)) return null;
                var tasksProjectDir = Path.GetDirectoryName(binDir);          // .../NativeTranspiler.Tasks
                if (string.IsNullOrEmpty(tasksProjectDir)) return null;
                var srcDir = Path.GetDirectoryName(tasksProjectDir);          // .../src
                if (string.IsNullOrEmpty(srcDir)) return null;

                var candidate = Path.Combine(srcDir, "NativeTranspiler", "bin",
                    Path.GetFileName(cfgDir), "netstandard2.0", "NativeTranspiler.dll");
                if (File.Exists(candidate)) return candidate;
                // 找不到生成器程序集：增量键与"生成器落后"检查都会静默跳过。
                // 这本身不是错误（外部消费者没有仓库布局），但必须说出来，否则"已检查"是假象。
                Log.LogMessage(MessageImportance.High,
                    $"Generator assembly not found at {candidate}; it is NOT part of the incremental hash, " +
                    "and drift between generator and generated sources cannot be detected in this build.");
                return null;
            }
            catch { return null; }
        }
    }
}
