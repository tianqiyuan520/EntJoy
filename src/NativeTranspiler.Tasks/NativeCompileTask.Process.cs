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

        /// <summary>规范化目录路径：绝对化、统一分隔符、去掉末尾分隔符，用于跨格式比较。</summary>
        private static string NormalizeDirPath(string path)
        {
            return Path.GetFullPath(path).Replace('/', '\\').TrimEnd('\\');
        }

        private (int ExitCode, string Output, string Error) RunProcessWithTimeout(
            string fileName, string[] arguments, string workingDir, int timeoutMilliseconds,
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
                var output = new System.Text.StringBuilder();
                var error = new System.Text.StringBuilder();

                using (var outputWaitHandle = new System.Threading.AutoResetEvent(false))
                using (var errorWaitHandle = new System.Threading.AutoResetEvent(false))
                {
                    process.OutputDataReceived += (sender, e) =>
                    {
                        if (e.Data == null) outputWaitHandle.Set();
                        else output.AppendLine(e.Data);
                    };
                    process.ErrorDataReceived += (sender, e) =>
                    {
                        if (e.Data == null) errorWaitHandle.Set();
                        else error.AppendLine(e.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (process.WaitForExit(timeoutMilliseconds))
                    {
                        outputWaitHandle.WaitOne(5000);
                        errorWaitHandle.WaitOne(5000);
                    }
                    else
                    {
                        process.Kill();
                        output.Append("ERROR: Process timed out and was killed.");
                        error.Append("ERROR: Process timed out and was killed.");
                    }

                    return (process.ExitCode, output.ToString(), error.ToString());
                }
            }
        }
    }
}
