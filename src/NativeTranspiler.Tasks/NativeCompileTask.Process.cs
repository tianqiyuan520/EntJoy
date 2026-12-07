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

        private static StringComparison PathComparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static string NormalizeDirPath(string path) => Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private (int ExitCode, string Output, string Error) RunProcess(
            string fileName, string[] arguments, string workingDir,
            bool cleanseDotnetMSBuildEnv = false)
        {
            var argsString = string.Join(" ", arguments.Select(CommandLineQuoting.QuoteArgument));

            var startInfo = new ProcessStartInfo(fileName, argsString)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // 本任务常由 dotnet build（MSBuild 宿主）触发。dotnet SDK 会把 MSBuild 相关环境
            // 变量注入进程并被子进程继承，导致 cmake -S/-B 探测 VS 时拿到错误的 VCTargetsPath
            //（指向 C:\Program Files\dotnet\sdk\...\Microsoft\VC\v170），配置必然失败。
            // 这里把这一类变量从子进程环境中移除，让 CMake 用 vswhere 重新探测真实 VS。
            if (cleanseDotnetMSBuildEnv && startInfo.EnvironmentVariables != null)
            {
                string[] dotnetInjected = {
                    "VCTargetsPath", "VCTargetsPath32", "VCTargetsPath64",
                    "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildExtensionsPath",
                    "VisualStudioVersion", "VSINSTALLDIR", "VCINSTALLDIR",
                };
                foreach (var key in dotnetInjected)
                    startInfo.EnvironmentVariables.Remove(key);
            }

            using (var process = new Process { StartInfo = startInfo })
            {
                process.Start();
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
            }
        }

    }
}
