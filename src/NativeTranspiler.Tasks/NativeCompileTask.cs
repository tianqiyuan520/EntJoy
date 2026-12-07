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
    public partial class NativeCompileTask : Microsoft.Build.Utilities.Task
    {
        [Required]
        public string NativeCodeGenDir { get; set; }

        /// <summary>
        /// 可选：宿主项目显式配置的原生 NativeDll 源码目录（含 Exports.cpp）。
        /// 未配置时由 NativeCompileTask 从仓库结构自动探测（向上找 src/NativeDll/Exports.cpp）。
        /// 用户也可绕过此任务，直接用 CMake 编译 NativeTranspiler_Generated 中的 CMakeLists.txt。
        /// </summary>
        public string NativeDllDir { get; set; }

        /// <summary>
        /// 可选："true" 表示 NativeDll 由 NuGet 包预编译提供 —— 本任务只负责产出 NativeTranspiled.dll，
        /// 不再要求 build\Release\NativeDll.dll 存在（该 DLL 由包 props 复制到输出目录）。
        /// </summary>
        public string PrebuiltNative { get; set; }

        public ITaskItem[] ExtraDependencies { get; set; }

        public override bool Execute()
        {
            var normalizedDir = Path.GetFullPath(NativeCodeGenDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var isWindows = Path.DirectorySeparatorChar == '\\';
            var lockIdentity = isWindows ? normalizedDir.ToUpperInvariant() : normalizedDir;
            var mutexName = (isWindows ? @"Local\" : "") +
                "EntJoy.NativeCompile." + ComputeTextHash(lockIdentity);

            using (var compileMutex = new System.Threading.Mutex(false, mutexName))
            {
                var lockTaken = false;
                try
                {
                    Log.LogMessage(MessageImportance.Low, $"Waiting for native compilation lock: {normalizedDir}");
                    try
                    {
                        lockTaken = compileMutex.WaitOne(TimeSpan.FromMinutes(15));
                    }
                    catch (System.Threading.AbandonedMutexException)
                    {
                        // The previous owner exited during compilation. The lock is
                        // ours and the normal cache/build-system checks repair state.
                        lockTaken = true;
                    }

                    if (!lockTaken)
                    {
                        Log.LogError($"Timed out waiting for another native compilation of '{normalizedDir}'.");
                        return false;
                    }

                    return ExecuteLocked();
                }
                finally
                {
                    if (lockTaken)
                        compileMutex.ReleaseMutex();
                }
            }
        }

        private bool ExecuteLocked()
        {
            Log.LogMessage(MessageImportance.High, $"Checking native code directory: {NativeCodeGenDir}");

            if (!Directory.Exists(NativeCodeGenDir))
            {
                Log.LogWarning($"Directory '{NativeCodeGenDir}' does not exist. Creating it...");
                Directory.CreateDirectory(NativeCodeGenDir);
            }

            var cmakeListsPath = Path.Combine(NativeCodeGenDir, "CMakeLists.txt");
            if (!File.Exists(cmakeListsPath))
            {
                Log.LogError($"CMakeLists.txt not found at {cmakeListsPath}. Skipping native compilation.");
                return false;
            }

            var cppFiles = Directory.GetFiles(NativeCodeGenDir, "*.cpp");
            if (cppFiles.Length == 0)
            {
                Log.LogMessage(MessageImportance.High, "No .cpp files found. Skipping native compilation.");
                return true;
            }

            // 生成物静默失败自检（必须早于增量哈希短路 —— 否则"上一轮生成的坏产物 + 本轮直接跳过"
            //   会让坏内核被当成最新版本交付）。
            //   见 NativeTranspiler.Analyzer.Common.UnsupportedMarkers），而不是静默丢弃语句或返回 0。
            //   `.ispc` 一并扫描：ISPC 产物同样有静默降级通道。
            // `.h` 也要扫：被入口调用的助手方法走"头内联"，翻译后的函数体整段落在这里，
            // 只扫 .cpp/.ispc 会让这些体内的静默降级标记逃过构建期拦截。
            // ispc.exe 产出的 `*_ispc.h` 是生成的常量头，不含翻译体，排除掉避免误报。
            var generatedSources = GeneratedMarkerScan.CollectSources(NativeCodeGenDir, cppFiles);
            if (!CheckGeneratedMarkers(generatedSources))
                return false;

            // 生成器变了但产物没重新生成 → 本轮编译的其实是上一版产物（Roslyn 的 CoreCompile 内容哈希门控
            //   会让"只改生成器、不改 C# 源"的构建整轮不跑源生成器）。这件事必须报出来，不能静默。
            FailIfGeneratedArtifactsStale();

            if (!IsCMakeAvailable())
            {
                Log.LogWarning("CMake not found in PATH. Skipping native compilation.");
                return true;
            }

            // 基于内容哈希的增量检测
            var dependencies = CollectDependencies(NativeCodeGenDir);
            // 将 hash 文件存在项目根目录下，避免被 CMake 清理 build 目录时删除
            var hashFile = Path.Combine(NativeCodeGenDir, "native_compile.hash");
            var buildDir = Path.Combine(NativeCodeGenDir, "build");
            var expectedNativeDll = Path.Combine(buildDir, "Release", "NativeDll.dll");
            var expectedGeneratedDll = Path.Combine(buildDir, "Release", "NativeTranspiled.dll");
            // prebuilt-native 模式（NuGet 包消费）：NativeDll 由包提供，本工程只产出 NativeTranspiled.dll
            bool prebuiltNative = string.Equals(PrebuiltNative, "true", StringComparison.OrdinalIgnoreCase);
            bool nativeDllExpected = !prebuiltNative;
            if (IsUpToDateByHash(dependencies, hashFile)
                && (!nativeDllExpected || File.Exists(expectedNativeDll))
                && File.Exists(expectedGeneratedDll))
            {
                Log.LogMessage(MessageImportance.High, "Native code is up-to-date (content hashes unchanged). Skipping CMake build.");
                return true;
            }
            if ((nativeDllExpected && !File.Exists(expectedNativeDll)) || !File.Exists(expectedGeneratedDll))
            {
                Log.LogMessage(MessageImportance.High, prebuiltNative
                    ? "Native output missing (NativeTranspiled.dll). CMake build required."
                    : "Native output missing (NativeDll.dll / NativeTranspiled.dll). CMake build required.");
            }

            // 分离 CMakeLists.txt 和其他依赖的检测：
            // 如果只有 .cpp/.h/.ispc 改了，但 CMakeLists.txt 没变且 CMakeCache.txt 存在，则跳过 configure
            var cmakeListsHash = ComputeFileHash(cmakeListsPath);
            var savedCmakeListsHash = GetSavedFileHash(hashFile, cmakeListsPath);
            bool cmakeListsUnchanged = (savedCmakeListsHash != null && savedCmakeListsHash == cmakeListsHash);

            bool cmakeCacheExists = File.Exists(Path.Combine(buildDir, "CMakeCache.txt"));
            bool cmakeBuildSystemExists = HasGeneratedBuildSystem(buildDir);

            // 工具集选择：默认优先 ClangCL（LLVM 后端），比 MSVC 多出循环代数简化/强度削减等优化，
            // 已实测重计算场景 0.647ms → 0.050ms（与 Burst 打平）。
            // 仅当 vswhere 检测到 VS 且装有 LLVM 组件时用 -T ClangCL；否则回退默认工具集（MSVC）。
            string clangClPath = DetectClangClPath();
            bool useClangCl = clangClPath != null;

            // cache 里记录的工具集与期望不一致时，必须清空 build 目录重新配置，
            // 否则 CMake 会因 generator toolset 不匹配直接失败。
            string cachedToolset = GetCacheToolset(buildDir);
            bool cacheToolsetMatches = cachedToolset == null || ((cachedToolset == "ClangCL") == useClangCl);

            // 若 CMakeCache.txt 记录的源目录（CMAKE_HOME_DIRECTORY）与当前生成目录不一致
            //（例如整个工程被移动/复制过），原地 reconfigure 会沿用旧绝对路径，必须重建缓存。
            // 而 NativeCodeGenDir 可能带尾部反斜杠。
            string cachedHome = GetCacheHomeDirectory(buildDir);
            bool cmakeHomeMatches = cachedHome == null ||
                string.Equals(NormalizeDirPath(cachedHome), NormalizeDirPath(NativeCodeGenDir), StringComparison.OrdinalIgnoreCase);

            if (cmakeCacheExists && cmakeBuildSystemExists && cmakeListsUnchanged && cacheToolsetMatches)
            {
                Log.LogMessage(MessageImportance.High, "CMakeLists.txt unchanged, cache valid. Skipping configure, running build only.");
            }
            else
            {
                // 只在缓存/工程文件缺失、工具集不匹配或源目录变化时才清空 build 目录（全量重编）。
                // 若只是 CMakeLists.txt 内容变化（新增/重命名/删除 job 或 method 导致源列表变化），
                // 新增的 TU 与受影响的 Unity 批，避免每次结构调整都触发 ~30s 全量重编。
                bool cacheInvalid = !cmakeCacheExists || !cmakeBuildSystemExists || !cacheToolsetMatches || !cmakeHomeMatches;
                if (cacheInvalid)
                {
                    if (cmakeCacheExists && !cmakeBuildSystemExists)
                        Log.LogMessage(MessageImportance.High, "CMake cache exists but generated build files are missing. Reconfiguring.");
                    else if (!cmakeHomeMatches)
                        Log.LogMessage(MessageImportance.High, "CMake cache points to a different source directory.");
                    else if (!cacheToolsetMatches)
                        Log.LogMessage(MessageImportance.High, "Native toolset changed.");

                    // 清理旧的 build 目录（无论 cache 是否存在），避免路径缓存冲突
                    if (Directory.Exists(buildDir))
                    {
                        Log.LogMessage(MessageImportance.High, "Cleaning build directory for fresh configure...");
                        Directory.Delete(buildDir, true);
                    }
                    Directory.CreateDirectory(buildDir);
                }
                else
                {
                    // CMakeLists.txt 变了但缓存还有效：不清目录，直接在原 cache 上 reconfigure。
                    // 注意此时不要 Delete(buildDir)，否则上一步的全量编译成果全部作废。
                    Log.LogMessage(MessageImportance.High,
                        "CMakeLists.txt changed but cache is valid — reconfiguring in place (incremental obj cache preserved).");
                }

                // CMake 配置
                var configureArgs = new List<string>
                {
                    "-S", NativeCodeGenDir,
                    "-B", buildDir
                };
                if (useClangCl)
                {
                    configureArgs.Add("-T");
                    configureArgs.Add("ClangCL");
                    string version = GetClangVersion(clangClPath);
                    Log.LogMessage(MessageImportance.High,
 $"Native toolchain: ClangCL (LLVM backend) {version} — {clangClPath}");
                }
                else
                {
                    Log.LogMessage(MessageImportance.High,
                        "⚠ Native toolchain: ClangCL 未检测到，回退默认工具集 (MSVC)。" +
                        "提示：安装 Visual Studio 的 “C++ Clang tools for Windows (VC.Llvm.Clang)” 组件后，" +
                        "可获得 LLVM 的循环代数简化/强度削减优化（重计算场景可提升 10 倍以上）。");
                }

                Log.LogMessage(MessageImportance.High, $"Running CMake configure: cmake {string.Join(" ", configureArgs)}");
                var configureResult = RunProcessWithTimeout("cmake", configureArgs.ToArray(), NativeCodeGenDir, 120000,
                    cleanseDotnetMSBuildEnv: true);
                if (configureResult.ExitCode != 0)
                {
                    Log.LogError($"CMake configuration failed.\nOutput: {configureResult.Output}\nError: {configureResult.Error}");
                    return false;
                }
            }

            // CMake 构建
            // Only build NativeTranspiled (skip NativeDll if unchanged — saves ~15s ClangCL startup)
            var buildArgs = new string[] { "--build", buildDir, "--config", "Release", "--parallel", "--target", "NativeTranspiled" };
            Log.LogMessage(MessageImportance.High, $"Running CMake build: cmake {string.Join(" ", buildArgs)}");
            var buildResult = RunProcessWithTimeout("cmake", buildArgs, NativeCodeGenDir, 600000,
                    cleanseDotnetMSBuildEnv: true);
            if (buildResult.ExitCode != 0)
            {
                // A cancelled/overlapping IDE build can leave CMakeCache.txt behind
                // while deleting Visual Studio's generated project files. Repair the
                // generated build system once before reporting a hard failure.
                Log.LogWarning($"CMake build failed. Reconfiguring once before retry.\nOutput: {buildResult.Output}\nError: {buildResult.Error}");
                var repairArgs = new List<string> { "-S", NativeCodeGenDir, "-B", buildDir };
                if (useClangCl)
                {
                    repairArgs.Add("-T");
                    repairArgs.Add("ClangCL");
                }
                var repairResult = RunProcessWithTimeout("cmake", repairArgs.ToArray(), NativeCodeGenDir, 120000,
                    cleanseDotnetMSBuildEnv: true);
                if (repairResult.ExitCode != 0)
                {
                    Log.LogError($"CMake repair configuration failed.\nOutput: {repairResult.Output}\nError: {repairResult.Error}");
                    return false;
                }

                buildResult = RunProcessWithTimeout("cmake", buildArgs, NativeCodeGenDir, 600000,
                    cleanseDotnetMSBuildEnv: true);
                if (buildResult.ExitCode != 0)
                {
                    Log.LogError($"CMake build failed after repair.\nOutput: {buildResult.Output}\nError: {buildResult.Error}");
                    return false;
                }
            }

            // CMake 报成功不等于产物真的落地：目标名/输出目录变更、或并行 clean 删掉产物时，
            // 这里不校验就会让构建变绿、运行时才抛 DllNotFoundException。
            if (nativeDllExpected && !File.Exists(expectedNativeDll))
            {
                Log.LogError($"Native compilation reported success but '{expectedNativeDll}' is missing. " +
                             $"Build directory: {buildDir}");
                return false;
            }
            if (!File.Exists(expectedGeneratedDll))
            {
                Log.LogError($"Native compilation reported success but '{expectedGeneratedDll}' is missing. " +
                             $"Build directory: {buildDir}");
                return false;
            }

            SaveHashManifest(dependencies, hashFile);
            Log.LogMessage(MessageImportance.High, "Native compilation succeeded.");

            // 最终确认实际使用的编译器（读 CMakeCache 记录）
 Log.LogMessage(MessageImportance.High, $"Native build toolchain confirmed: {GetConfiguredToolchain(buildDir)}");
            return true;
        }
    }

    /// <summary>
    /// Windows 命令行参数的引号规则（纯函数，便于单测）。
    ///
    /// 规则来自 CRT / <c>CommandLineToArgvW</c>：反斜杠只在紧跟引号时有转义含义，
    /// 因此"闭合引号前的那串反斜杠"必须倍增，否则会把闭合引号吃掉。
    /// </summary>
    public static class CommandLineQuoting
    {
        /// <summary>
        /// 把单个参数转成可直接拼进命令行的片段。
        ///
        /// ⚠ 旧实现 <c>a.Contains(' ') ? "\"" + a + "\"" : a</c> 有三个洞：
        /// ① 只在"含空格"时加引号 —— 含 <c>&amp;</c>/<c>(</c>/<c>;</c>/TAB 等照样能改变命令行结构；
        /// ② 不做反斜杠转义 —— 参数以 <c>\</c> 结尾时该反斜杠会吃掉闭合引号
        /// （<c>"…NativeTranspiler_Generated\"</c> 里的 <c>\"</c> 被解析成字面引号）；
        /// 而仓库自带的参数正是
        /// <c>NativeCodeGenDir="$(MSBuildProjectDirectory)\NativeTranspiler_Generated\"</c>
        /// （见 <c>src/EntJoy.Jobs/msbuild/EntJoy.Jobs.targets</c>），永远以 <c>\</c> 结尾
        /// ⇒ 只要项目路径含空格，<c>cmake -S</c> / <c>-B</c> 就整体解析错位；
        /// ③ 内嵌 <c>"</c> 无法安全表达（需要 <c>\"</c> 且反斜杠倍增）⇒ 这里直接抛错，
        /// 不让一个畸形参数静默变成"另一个参数"。
        /// </summary>
        public static string QuoteArgument(string a)
        {
            if (a == null) throw new ArgumentNullException(nameof(a));
            if (a.IndexOf('"') >= 0)
                throw new ArgumentException(
                    "命令行参数不能包含双引号（无法安全转义；请改用不含 \" 的路径/取值）: " + a, nameof(a));
            if (a.Length == 0) return "\"\"";

            // 先剥掉尾部分隔符：对目录参数语义等价，却是"闭合引号前反斜杠"这类陷阱的常见来源。
            // 例外：盘符根（`C:\`）与 UNC 根不能剥成 `C:` / 空串，否则含义就变了。
            string s = a;
            while (s.Length > 0 && (s[s.Length - 1] == '\\' || s[s.Length - 1] == '/'))
            {
                string candidate = s.Substring(0, s.Length - 1);
                if (candidate.Length == 0 || candidate[candidate.Length - 1] == ':') break;
                s = candidate;
            }

            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in s)
            {
                if (c == '\\') { backslashes++; continue; }
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
            // 结尾的反斜杠必须倍增（2n 个 ⇒ 解析回 n 个字面反斜杠，且不转义闭合引号）。
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
