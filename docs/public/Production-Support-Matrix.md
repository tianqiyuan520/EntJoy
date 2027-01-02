# 生产支持矩阵

本文记录当前仓库（HEAD）在各平台上的**验证范围与支持声明**。未经下表列出的平台/组合按“未验证”处理；未验证不等于已知有问题，但不能作为生产承诺。

关闭项、验证记录与准入条件汇总见 [生产准入报告](Production-Readiness-Report.md)。

## 原生产品与运行时

| 平台 | 原生运行时 | 托管回退（不写 `[NativeTranspile]`） | CI 验证 |
|---|---|---|---|
| Windows x64 | NuGet 打包 `NativeDll.dll`，支持 | 支持 | 完整：框架测试 Debug/Release、原生 CTest Release、ECS native 后端（main assist 0/1）、Stage/ABI、NativeTranspilerFixture（C++/ISPC）、Godot 4.4.1 样例、NuGet 消费、压力 |
| Windows ARM64 | NuGet 打包 `NativeDll.dll`，支持 | 支持 | NuGet 消费冒烟（windows-11-arm）；不跑完整 CTest 套件 |
| Linux x64 | 不发布原生 NuGet 资产；可从源码构建 NativeDll | 支持 | 框架测试 Debug/Release（托管回退）、`linux-debug` CTest、ASan+UBSan、TSan、生成内核 ASan/UBSan、数学门禁 |
| Linux ARM64 | 不发布原生 NuGet 资产；可从源码构建 | 支持 | `arm64-native`：CTest（RelWithDebInfo）+ WakeLiveness 重复 20 次；无真机性能门禁 |
| macOS / Android / iOS | 不支持（未提供构建与验证） | 理论上可用，未在 CI 验证 | 无 |
| Windows x86 / 其它架构 | 不支持 | 未验证 | 无 |

## 关键验证强度

- **x64 Windows 原生**：验证最完整，包含 CTest、ABI/生命周期回归、ECS native 后端、转译 C++/ISPC 内核与 NuGet 消费。
- **Linux x64 原生**：CI 以 clang 的 RelWithDebInfo 构建，跑 ASan+UBSan、TSan、Debug CTest 与生成内核 sanitizer；不是发行包验证。
- **ARM64 原生**：Linux ARM64 跑完整 CTest 套件与唤醒存活；Windows ARM64 仅跑 NuGet 消费冒烟。**未用真机验证性能**。
- **AVX512**：CI 只做编译门禁；数值正确性在本地 Windows Intel SDE 验证，不是 CI 门禁。
- **NEON 数学**：逻辑正确性通过 qemu 验证，没有真机性能读数；性能相关承诺需在目标 ARM64 设备复测。
- **浮点与数学**：`MathPrecision=Fastest/High` 为近似实现，`IEEE` 也可能因 FMA/归约顺序出现末位差异；C++ 与 AutoSIMD 的整数 `/`、`%` 已检查除零与有符号溢出并映射托管异常，ISPC 后端仍按宿主算术语义。需要逐位确定性或异常语义时，关闭 AutoSIMD/原生路径或自行对拍；`EntJoyDeterministicFloatingPoint=true` 可禁用生成原生代码的 fast-math。
- **性能**：基准与回归门禁针对特定 Windows x64 机器与配置；`perf-guard` 为手动门禁，不代表跨平台性能。
- **长稳/泄漏**：发布准入要求目标平台执行 sanitizer、压力与长稳；CI 的自动门禁不覆盖 72 小时长稳。`tests/SoakGate` 提供循环 World/结构变更/快照/Job churn 的句柄与内存稳定性检查（退出码非 0 即失败）：

  ```powershell
  dotnet run -c Release --project tests/SoakGate/SoakGate.csproj -- --seconds 60 --max-growth-mb 128
  ```

  原生后端需先把 `NativeDll.dll` 复制到 SoakGate 输出目录；周度 `extended-stress` 作业已包含 60 秒的 soak gate。

## 未声明支持

- 原生 DLL 的跨平台 ABI 复用、跨平台浮点逐位一致、跨平台性能等价；
- 未经 CI 覆盖的 OS/架构上的原生构建与运行；
- 未在目标平台复测时的 AVX512/NEON 性能；
- 多租户/同进程多套隔离运行时（调度器、TempAllocator、句柄页等是进程级状态）。

## 生产准入门槛

在目标平台发布前至少满足：

1. 使用同一构建产出的托管程序集、`NativeDll`（ABI 7）与 `NativeTranspiled`（ABI 10）；启动后用 `JobScheduler.GetStatus()` 确认实际后端、原生加载路径与 ABI；
2. 目标平台跑通 Release Gate、sanitizer（如可用）与长稳/句柄守恒检查；
3. 对未验证平台/形态明确降级到托管或关闭 AutoSIMD，并在发布说明中标注。
