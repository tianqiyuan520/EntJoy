# JobConfigPrecedence

配置优先级契约测试：验证 `JobConfig` 预设、`NativeSettings` 覆盖与默认档在原生后端上的行为，并确认进程环境变量不会被采纳。

契约见 [Gates-and-Flags](../../docs/public/Gates-and-Flags.md) 的「C2. 代码侧配置」。

## 运行

需要 Windows 原生运行时。先构建 `NativeDll.dll`，再运行检查脚本（脚本会构建本工程并依次执行 `preset` / `override` / `default` 三个模式）：

```powershell
cmake -S tools/NativeDllCore -B tools/NativeDllCore/build -A x64
cmake --build tools/NativeDllCore/build --config Release
./tests/JobConfigPrecedence/check.ps1 -Configuration Release
```

`build/Release/NativeDll.dll` 是 CI `windows-test` 的默认输出路径；其他目录用 `-NativeDllPath <path>` 指定，或构建时传 `-p:EntJoyNativeDllPath=<path>`。

CI 在 `windows-test` 作业中运行本检查（`.github/workflows/jobsystem-ci.yml`）。
