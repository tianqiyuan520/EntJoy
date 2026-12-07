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

        /// <summary>运行 clang-cl --version 获取版本号（如 "19.1.5"）；失败返回空串。</summary>
        private static string GetClangVersion(string clangClPath)
        {
            try
            {
                var psi = new ProcessStartInfo(clangClPath, "--version")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string outText = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return ""; }
                    // 首行形如 "clang version 19.1.5 (5)" 或 "Apple clang version 15.0.0"
                    var firstLine = outText.Split('\n').FirstOrDefault();
                    if (firstLine == null) return "";
                    int idx = firstLine.IndexOf("version", StringComparison.OrdinalIgnoreCase);
                    return idx >= 0 ? firstLine.Substring(idx + 7).Trim() : firstLine.Trim();
                }
            }
            catch
            {
                return "";
            }
        }

        /// <summary>从 CMake 缓存文件读出最终使用的编译器身份（ClangCL/Clang 或 MSVC + 版本）。</summary>
        private static string GetConfiguredToolchain(string buildDir)
        {
            // 优先读 CMakeFiles/CMakeCXXCompiler.cmake（含 CMAKE_CXX_COMPILER_ID / VERSION）
            var compilerFile = Directory.GetFiles(buildDir, "CMakeCXXCompiler.cmake", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (compilerFile != null)
            {
                string id = "";
                string version = "";
                foreach (var line in File.ReadAllLines(compilerFile))
                {
                    if (line.StartsWith("set(CMAKE_CXX_COMPILER_ID ", StringComparison.OrdinalIgnoreCase))
                    {
                        int q1 = line.IndexOf('"');
                        int q2 = q1 >= 0 ? line.IndexOf('"', q1 + 1) : -1;
                        if (q1 >= 0 && q2 > q1) id = line.Substring(q1 + 1, q2 - q1 - 1);
                    }
                    else if (line.StartsWith("set(CMAKE_CXX_COMPILER_VERSION ", StringComparison.OrdinalIgnoreCase))
                    {
                        int q1 = line.IndexOf('"');
                        int q2 = q1 >= 0 ? line.IndexOf('"', q1 + 1) : -1;
                        if (q1 >= 0 && q2 > q1) version = line.Substring(q1 + 1, q2 - q1 - 1);
                    }
                }
                if (!string.IsNullOrEmpty(id))
                {
                    string label = id == "Clang" ? "ClangCL (LLVM)" : id;
                    return string.IsNullOrEmpty(version) ? label : $"{label} {version}";
                }
            }

            // 兜底：读 CMakeCache.txt 的 generator toolset
            var cache = Path.Combine(buildDir, "CMakeCache.txt");
            if (File.Exists(cache))
            {
                foreach (var line in File.ReadAllLines(cache))
                {
                    if (line.StartsWith("CMAKE_GENERATOR_TOOLSET", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf('=');
                        string toolset = idx >= 0 ? line.Substring(idx + 1).Trim() : "";
                        if (!string.IsNullOrEmpty(toolset))
                            return toolset == "ClangCL" ? "ClangCL (LLVM)" : toolset;
                    }
                }
            }
            return "unknown";
        }

        private static bool HasGeneratedBuildSystem(string buildDir)
        {
            if (!Directory.Exists(buildDir))
                return false;

            // Cover the common single- and multi-config CMake generators. A cache
            // alone is insufficient: interrupted configuration may leave it behind.
            if (File.Exists(Path.Combine(buildDir, "build.ninja")) ||
                File.Exists(Path.Combine(buildDir, "Makefile")))
                return true;

            var visualStudioSolutions = Directory.GetFiles(buildDir, "*.sln", SearchOption.TopDirectoryOnly);
            if (visualStudioSolutions.Length > 0)
                return File.Exists(Path.Combine(buildDir, "ALL_BUILD.vcxproj"));

            return false;
        }

        /// <summary>
        /// 探测 Visual Studio 内置 ClangCL 工具链（VC.Llvm.Clang 组件）。
        /// 用 vswhere 查安装路径并验证 clang-cl.exe 存在；找不到返回 null（回退 MSVC）。
        /// </summary>
        private static string DetectClangClPath()
        {
            if (Path.DirectorySeparatorChar != '\\')
                return null;

            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string vswhere = Path.Combine(programFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere))
                return null;

            try
            {
                var psi = new ProcessStartInfo(vswhere,
                    "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Llvm.Clang -property installationPath")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string vsPath = p.StandardOutput.ReadToEnd().Trim();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
                    if (string.IsNullOrEmpty(vsPath))
                        return null;
                    var clang = Path.Combine(vsPath, "VC", "Tools", "Llvm", "x64", "bin", "clang-cl.exe");
                    return File.Exists(clang) ? clang : null;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>读取 CMakeCache.txt 中记录的 generator toolset（如 "ClangCL"）；无缓存/无记录返回 null。</summary>
        private static string GetCacheToolset(string buildDir)
        {
            var cache = Path.Combine(buildDir, "CMakeCache.txt");
            if (!File.Exists(cache))
                return null;
            foreach (var line in File.ReadAllLines(cache))
            {
                if (line.StartsWith("CMAKE_GENERATOR_TOOLSET", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = line.IndexOf('=');
                    return idx >= 0 ? line.Substring(idx + 1).Trim() : null;
                }
            }
            return null;
        }

        /// <summary>读取 CMakeCache.txt 中记录的源目录（CMAKE_HOME_DIRECTORY）；无缓存/无记录返回 null。</summary>
        private static string GetCacheHomeDirectory(string buildDir)
        {
            var cache = Path.Combine(buildDir, "CMakeCache.txt");
            if (!File.Exists(cache))
                return null;
            foreach (var line in File.ReadAllLines(cache))
            {
                if (line.StartsWith("CMAKE_HOME_DIRECTORY:INTERNAL=", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = line.IndexOf('=');
                    return idx >= 0 ? line.Substring(idx + 1).Trim() : null;
                }
            }
            return null;
        }

        private bool IsCMakeAvailable()
        {
            try
            {
                var result = RunProcessWithTimeout("cmake", new[] { "--version" }, Environment.CurrentDirectory, 5000);
                return result.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>从 startDir 向上探测，返回包含 src/NativeDll/Exports.cpp 的 NativeDll 路径；找不到返回 null。</summary>
        private static string FindNativeDllDir(string startDir)
        {
            var dir = new DirectoryInfo(startDir);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "src", "NativeDll");
                if (File.Exists(Path.Combine(candidate, "Exports.cpp")))
                    return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
