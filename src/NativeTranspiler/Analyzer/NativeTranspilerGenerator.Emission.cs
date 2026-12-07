using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class NativeTranspilerGenerator
    {
        /// <summary>
        /// 单个 job 的发射产物清单。并行翻译时每个 job 写自己的这一份，合并阶段按 job 顺序聚合，
        /// 保证 CMake 源清单与 bindings 的发射顺序与串行时一致。
        /// </summary>
        private sealed class JobEmitResult
        {
            public readonly List<string> CppFiles = new List<string>();
            public readonly List<(string fileName, NativeTranspiler.IspcMathLib mathLib)> IspcFiles =
                new List<(string fileName, NativeTranspiler.IspcMathLib mathLib)>();
            public readonly List<string> AutoSimdCppFiles = new List<string>();
            public readonly List<KeyValuePair<string, List<string>>> EventTypes =
                new List<KeyValuePair<string, List<string>>>();
            public readonly List<Diagnostic> Diagnostics = new List<Diagnostic>();
        }

        /// <summary>
        /// 发布前自检：CMake 将消费的每个生成单元都必须有内容。
        /// 缺失或空文件说明生成器某条发射路径没产出，构建会在链接/编译期以难以定位的方式失败；
        /// 这里在写盘之前显式失败，事务被放弃 ⇒ 磁盘保持上一轮完整产物。
        /// </summary>
        private static void VerifyGeneratedOutputs(string outputDir, List<string> cppFiles,
            List<(string fileName, NativeTranspiler.IspcMathLib mathLib)> ispcFiles)
        {
            var missing = new List<string>();
            var empty = new List<string>();

            void Check(string name)
            {
                string path = Path.Combine(outputDir, name);
                // 事务视角：本次已入账但未落盘的内容优先，避免把"刚生成"误判成缺失
                if (!CodeGenIo.TryReadGeneratedText(path, out var text))
                {
                    missing.Add(name);
                    return;
                }
                if (text.Length == 0) empty.Add(name);
            }

            foreach (var f in cppFiles) Check(f);
            foreach (var f in ispcFiles) Check(f.fileName);

            if (missing.Count == 0 && empty.Count == 0) return;

            var detail = new StringBuilder("生成产物自检失败（事务已放弃，磁盘保持生成前状态）：");
            if (missing.Count > 0) detail.Append(" 缺失=[").Append(string.Join(", ", missing)).Append(']');
            if (empty.Count > 0) detail.Append(" 空文件=[").Append(string.Join(", ", empty)).Append(']');
            throw new InvalidOperationException(detail.ToString());
        }

        /// <summary>
        /// 生成器崩溃诊断（NT026）：上报异常消息 + 调用栈，并把完整 <c>ToString()</c> 落盘到
        /// <c>%TEMP%/entjoy-native-transpiler-crash.txt</c>（消息受 MSBuild 输出长度限制，
        /// 栈可能被截断 —— 文件是完整版）。
        /// </summary>
        private static void ReportGeneratorCrash(SourceProductionContext spc, Exception ex)
        {
            var detail = ex.ToString();
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "entjoy-native-transpiler-crash.txt"), detail);
            }
            catch
            {
                // 落盘失败不影响诊断上报
            }
            var firstFrames = string.Join(" <- ", detail.Split('\n')
                .Where(l => l.TrimStart().StartsWith("at ", StringComparison.Ordinal))
                .Take(6)
                .Select(l => l.Trim()));
            spc.ReportDiagnostic(Diagnostic.Create(
                NativeTranspileValidator.GeneratorCrashError,
                Location.None,
                ex.GetType().Name,
                ex.Message,
                firstFrames));
        }

        /// <summary>
        /// F-11：写下"本次产物是哪个生成器版本生成的"（生成器程序集内容哈希）。
        /// NativeCompileTask.WarnIfGeneratedArtifactsStale 用它判定"生成器改了但产物没重新生成"：
        /// 用内容哈希而不是时间戳，避免"重编但内容未变"造成的误报。
        /// </summary>
        private static void WriteGeneratorStamp(string outputDir)
        {
            try
            {
                var asm = typeof(NativeTranspilerGenerator).Assembly;
                string hash = "";
                try
                {
                    var location = asm.Location;
                    if (!string.IsNullOrEmpty(location) && File.Exists(location))
                    {
                        using (var md5 = System.Security.Cryptography.MD5.Create())
                        using (var fs = File.OpenRead(location))
                        {
                            var bytes = md5.ComputeHash(fs);
                            var sbHash = new StringBuilder(bytes.Length * 2);
                            foreach (var b in bytes) sbHash.Append(b.ToString("x2"));
                            hash = sbHash.ToString();
                        }
                    }
                }
                catch { /* 单文件发布/无法读取位置时留空，任务侧会跳过校验 */ }

                // 同样不含时间戳：stamp 只被 `generatorHash=` 消费（NativeCompileTask.WarnIfGeneratedArtifactsStale），
                // 带时间戳会让"内容未变"也被判定为变化 ⇒ stamp 每次构建都被重写。
                var text = $"generatorVersion={asm.GetName().Version}\ngeneratorHash={hash}\n";
                var stampPath = Path.Combine(outputDir, "generator.stamp");
                    CodeGenIo.WriteAllTextWithRetry(stampPath, text);
            }
            catch { /* 版本戳是诊断信息，写失败不影响生成 */ }
        }

        /// <summary>
        /// D1：删除本次未生成、但上一次运行遗留的生成物。
        /// 覆盖两类：`SharpNative_*` 前缀的 .cpp/.h/.ispc，以及带本生成器结构体标记的顶层 .h/.ispc。
        /// 绝不触碰 build/ 缓存、CMakeLists.txt、*.bat、native_compile.hash 等由编译任务管理的文件。
        /// </summary>
        /// <remarks>
        /// ⚠ ISPC 的 `-h` 头必须按"对应 `.ispc` 还在不在"决定去留，不能按"在不在本次写出集合里"：
        /// `<X>_ispc.h` 是 ispc.exe 的产物（CMake 里是 <c>add_custom_command</c> 的 OUTPUT），
        /// 本生成器从不写它 ⇒ 它永远不在 <paramref name="expected"/> 里。早先按"不在集合就删"处理，
        /// 结果是每次生成都把全部 31 个 `*_ispc.h` 删掉 ⇒ CMake 判定 ISPC 步骤输出缺失、
        /// 全部重跑（实测改一个 job 体 31 次 ispc.exe、约 13 s，占整轮 ~19 s 的绝大部分；
        /// `.ispc` 真没了（job 被删）才连头一起删 —— D1 的原始目的（不留陈旧产物）不受影响。
        /// </remarks>
        private static void PruneStaleGeneratedFiles(string outputDir, HashSet<string> expected)
        {
            string[] exts = { ".cpp", ".h", ".ispc" };
            try
            {
                // ISPC 头（含 `_mt` 多目标变体）与它们的 `.ispc` 源一一对应：源还在就留住头。
                var ispcOwnedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in expected)
                {
                    if (!name.EndsWith(".ispc", StringComparison.OrdinalIgnoreCase)) continue;
                    ispcOwnedHeaders.Add(name.Substring(0, name.Length - ".ispc".Length) + "_ispc.h");
                }

                foreach (var path in Directory.EnumerateFiles(outputDir, "SharpNative_*"))
                {
                    string ext = Path.GetExtension(path);
                    if (Array.IndexOf(exts, ext) < 0) continue;
                    string name = Path.GetFileName(path);
                    if (expected.Contains(name) || ispcOwnedHeaders.Contains(name)) continue;
                    CodeGenIo.DeleteIfExists(path);
                    Console.WriteLine($"[NativeTranspiler] Pruned stale generated file: {name}");
                }

                // 用户结构体的产物不带 SharpNative_ 前缀（历史上是每 struct 一个文件，现在是合并文件）。
                // 只按"文件里带着本生成器的结构体标记"判定归属，避免误删同目录里别人的文件。
                foreach (var path in Directory.EnumerateFiles(outputDir))
                {
                    string ext = Path.GetExtension(path);
                    if (ext != ".h" && ext != ".ispc") continue;
                    string name = Path.GetFileName(path);
                    if (expected.Contains(name) || ispcOwnedHeaders.Contains(name)) continue;
                    // `_ispc.h` 归 ispc.exe 所有，去留只看对应 .ispc 在不在（上一轮已处理）
                    if (name.EndsWith("_ispc.h", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!HasGeneratorStructMarker(path)) continue;
                    CodeGenIo.DeleteIfExists(path);
                    Console.WriteLine($"[NativeTranspiler] Pruned stale generated file: {name}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[NativeTranspiler] Failed to prune stale files: {ex.Message}");
            }
        }

        /// <summary>
        /// 文件头是否带本生成器的结构体标记：C++ 侧是 `static_assert(... "Size mismatch for ...")`，
        /// ISPC 侧是 `__ENTJOY_ISPC_` 守卫。用来判定同目录里的文件是不是自己写的。
        /// </summary>
        private static bool HasGeneratorStructMarker(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var reader = new StreamReader(stream))
                {
                    var buffer = new char[4096];
                    int read = reader.Read(buffer, 0, buffer.Length);
                    string head = new string(buffer, 0, read);
                    return head.IndexOf("Size mismatch for ", StringComparison.Ordinal) >= 0
                        || head.IndexOf("__ENTJOY_ISPC_", StringComparison.Ordinal) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }


        /// <summary>
        /// 扫描生成物中出现的 ECS 耦合符号（词边界匹配 ⇒ 用户自定义的 MyWorldJob 之类不会误报）。
        /// 仅在编译未引用 EntJoy.ECS 时用于 NT030 自校验。
        /// </summary>
        private static List<string> EcsCouplingTokens(string generatedCode)
        {
            var found = new List<string>();
            foreach (var fullName in Config.EcsCouplingTypeFullNames)
            {
                var token = Config.CouplingToken(fullName);
                // 命名空间本身含点，按字面匹配；类型名按词边界匹配，避免命中更长的标识符。
                var pattern = token == Config.NamespaceEntJoyECS
                    ? System.Text.RegularExpressions.Regex.Escape(token)
                    : "\\b" + System.Text.RegularExpressions.Regex.Escape(token) + "\\b";
                if (System.Text.RegularExpressions.Regex.IsMatch(generatedCode, pattern))
                    found.Add(token);
            }
            return found;
        }
    }
}
