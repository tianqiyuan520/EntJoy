using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NativeTranspiler.Analyzer.Common;

namespace NativeTranspiler.Analyzer
{
    public partial class NativeTranspilerGenerator
    {
        /// <summary>
        /// 生成 CMakeLists.txt。内容未变则不写盘，避免时间戳更新触发 CMake reconfigure。
        /// </summary>
        /// <remarks>
        /// 这里的 bin 目录解析与 <see cref="EmitClangBuildScript"/> **不同**：本方法在
        /// "已配置 NativeDll 目录 / prebuilt-native" 两条分支下取项目目录上两级的 bin，
        /// 只在自动探测分支才取仓库根的 bin；bat 那边一律取仓库根。两处合并会改变产物。
        /// </remarks>
        private static void EmitCmakeLists(NativeTranspilerContext ctx, string outputDir,
            List<string> cppFiles, List<(string fileName, NativeTranspiler.IspcMathLib mathLib)> ispcFiles,
            HashSet<string> preciseCppFiles, string? prebuiltNativeDir)
        {
            if (cppFiles.Count == 0 && ispcFiles.Count == 0) return;

            var globalOptions = ctx.Options.GlobalOptions;
            string nativeDllDir;
            string solutionBinDir;
            // 优先读宿主 csproj 显式配置的 EntJoyNativeDllDir（源生成器 + 编译任务共用同一属性）
            if (globalOptions.TryGetValue("build_property.EntJoyNativeDllDir", out var configuredDllDir) && !string.IsNullOrWhiteSpace(configuredDllDir))
            {
                nativeDllDir = Path.GetFullPath(configuredDllDir);
                solutionBinDir = Path.GetFullPath(Path.Combine(ctx.GetProjectDirectory(), "..", "..", "bin"));
            }
            else if (prebuiltNativeDir != null)
            {
                nativeDllDir = prebuiltNativeDir;
                solutionBinDir = Path.GetFullPath(Path.Combine(ctx.GetProjectDirectory(), "..", "..", "bin"));
            }
            else
            {
                // 未配置时自动探测仓库根（从输出目录向上找 src/NativeDll/Exports.cpp）
                var repoRoot = CodeGenIo.FindRepoRoot(ctx.GetProjectDirectory());
                if (repoRoot == null)
                    repoRoot = Path.GetFullPath(Path.Combine(ctx.GetProjectDirectory(), "..", ".."));
                solutionBinDir = Path.GetFullPath(Path.Combine(repoRoot, "bin"));
                nativeDllDir = Path.GetFullPath(Path.Combine(repoRoot, "src", "NativeDll"));
            }

            string cmakePath = Path.Combine(outputDir, "CMakeLists.txt");
            // 增量友好排序：保留上一次 CMakeLists.txt 中已有的源文件顺序，新增文件追加到末尾。
            // 配合 CMake Unity Build（批大小 8），新增 job/method 不会打乱既有批的成员，
            // 从而 native 侧只需重编新 TU + 末尾批，而不是把所有批重编一遍。
            var existingCppOrder = CmakeGenerator.ReadExistingCppSourceOrder(cmakePath);
            bool kernelO2 = globalOptions.TryGetValue("build_property.EntJoyKernelO2", out var k) && k == "1";
            bool lto = globalOptions.TryGetValue("build_property.EntJoyLto", out var l) && l == "1";
            bool deterministicFloatingPoint = globalOptions.TryGetValue(
                    "build_property.EntJoyDeterministicFloatingPoint", out var deterministicOption)
                && (deterministicOption == "1"
                    || string.Equals(deterministicOption, "true", System.StringComparison.OrdinalIgnoreCase));
            globalOptions.TryGetValue("build_property.EntJoyMsvcExtraFlags", out var extraMsvc);
            var cmakeContent = CmakeGenerator.Generate(cppFiles, ispcFiles, preciseCppFiles, outputDir,
                solutionBinDir, nativeDllDir, existingCppOrder, prebuiltNativeDir, kernelO2, lto, extraMsvc,
                deterministicFloatingPoint);
            CodeGenIo.WriteAllTextWithRetry(cmakePath, cmakeContent);
        }

        /// <summary>
        /// 生成 run_clangcl.bat：用 ClangCL（LLVM 后端）编译。内容未变则不写盘，
        /// 避免时间戳更新触发无关重编。
        /// </summary>
        /// <remarks>
        /// 这里的 bin 目录是**独立解析**的：它总是取仓库根下的 bin（找不到根才退回
        /// 项目目录上两级），与 CMakeLists 走的 "已配置/预编译" 分支规则不同。
        /// 两处合一会改变 bat 内容。
        /// </remarks>
        private static void EmitClangBuildScript(NativeTranspilerContext ctx, string outputDir, string? prebuiltNativeDir)
        {
            var repoRoot = CodeGenIo.FindRepoRoot(ctx.GetProjectDirectory());
            string solBinDir = repoRoot != null
                ? Path.GetFullPath(Path.Combine(repoRoot, "bin"))
                : Path.GetFullPath(Path.Combine(ctx.GetProjectDirectory(), "..", "..", "bin"));
            var clangBatPath = Path.Combine(outputDir, "run_clangcl.bat");
            var options = ctx.Options.GlobalOptions;
            var arm64 = options.TryGetValue("build_property._EntJoyCmakePlatform", out var platform) && platform == "ARM64";
            var packagedRuntime = options.TryGetValue("build_property._EntJoyPackagedRuntime", out var runtime)
                && !string.IsNullOrWhiteSpace(runtime) ? Path.GetFullPath(runtime) : null;
            var clangBat = new StringBuilder();
            clangBat.AppendLine("@echo off");
            clangBat.AppendLine("cd /d \"%~dp0\"");
            clangBat.AppendLine("echo Cleaning old build cache...");
            clangBat.AppendLine("if exist build rmdir /s /q build >nul 2>nul");
            clangBat.AppendLine("echo Configuring ClangCL (LLVM backend)...");
            clangBat.AppendLine(arm64 ? "cmake -B build -T ClangCL -A ARM64" : "cmake -B build -T ClangCL -A x64");
            clangBat.AppendLine("if errorlevel 1 exit /b 1");
            clangBat.AppendLine("echo Building NativeDll + NativeTranspiled with ClangCL...");
            clangBat.AppendLine(prebuiltNativeDir == null
                ? "cmake --build build --config Release --target NativeDll --target NativeTranspiled"
                : "cmake --build build --config Release --target NativeTranspiled");
            clangBat.AppendLine("if errorlevel 1 exit /b 1");
            if (prebuiltNativeDir == null)
                clangBat.AppendLine("copy /Y build\\Release\\NativeDll.dll \"" + solBinDir + "\"");
            else if (packagedRuntime != null)
                clangBat.AppendLine("copy /Y \"" + packagedRuntime + "\" \"" + solBinDir + "\"");
            else
                clangBat.AppendLine("copy /Y \"" + Path.Combine(prebuiltNativeDir, "NativeDll.dll") + "\" \"" + solBinDir + "\"");
            clangBat.AppendLine("copy /Y build\\Release\\NativeTranspiled.dll \"" + solBinDir + "\"");
            clangBat.AppendLine("echo Done. NativeDll.dll + NativeTranspiled.dll copied to " + solBinDir);
            string clangBatContent = clangBat.ToString();
                CodeGenIo.WriteAllTextWithRetry(clangBatPath, clangBatContent);
        }
    }
}
