# EntJoy Tools 目录导览

`tools/` 是开发与验证工作区，不是产品运行库。它包含长期回归夹具、手动基准/E2E 和证据采集脚本；部分本地专属工程被 `.gitignore` 排除，所以本地存在不表示已入库。产品边界见[架构地图](../docs/public/Architecture-and-Project-Layout.md)。

## CI 使用的长期回归工具

以下目录由 [.github/workflows/jobsystem-ci.yml](../.github/workflows/jobsystem-ci.yml) 或原生数学工作流直接构建/运行，修改公共 ABI、调度、原生翻译或数学时必须核对其回归结果。

| 目录 | 职责 | 入口 |
|---|---|---|
| [NativeDllCore](NativeDllCore) | 构建 C++ 原生运行时核心，供测试和消费夹具注入 | `CMakeLists.txt` |
| [NativeTranspilerFixture](NativeTranspilerFixture) | 真实 C# Job → 转译 → 原生编译 → 运行断言，含正/负向夹具 | `NativeTranspilerFixture.csproj`、`negative-check.ps1` |
| [RelationshipValidation](RelationshipValidation/README.md) | 关系查询/写入与多目标场景的正确性及成本验证 | `RelationshipValidation.csproj` |
| [MathUlpCheck](MathUlpCheck/README.md) | 数学函数误差与 ISA 行为核对 | 工作流调用 CMake；说明见目录 README |
| [ISPCWidthBoundaryTest](ISPCWidthBoundaryTest) | ISPC 宽度、尾部与边界行为 | `install.ps1` |
| [JobSystemBugTests](JobSystemBugTests) | 调度、生命周期、ABI、异常/挂起与批存储的阶段夹具 | 各 `Stage*` 子目录 |
| [JobSystemStressTest](JobSystemStressTest) | C++ 调度并发/退出压力 | `CMakeLists.txt` |
| [JobSystemStressTest.CSharp](JobSystemStressTest.CSharp/JobSystemStressTest.CSharp.csproj) | 托管压力与 NativeDll 对照 | 项目文件 |

CI 命令以工作流为准，Windows 原生路径需要对应 MSVC/CMake 工具链；不要把旧文档里的命令当作当前跨平台承诺。

## 手动性能、对照与 E2E

以下目录在仓库中有明确用途与历史记录，但不在默认 CI 主回归中全部执行，按需手动运行；其历史数字只属于对应报告批次。

| 目录 | 用途 | 入口/说明 |
|---|---|---|
| [EcsComparison](EcsComparison) | 与 Arch、Unity/原生实现的遍历、过滤、步长和结构变更对照 | `EcsComparison.csproj`、各 `*.ps1`、原生/Unity 子目录 |
| [InspectorE2E](InspectorE2E/README.md) | 只读 Inspector 浏览器端到端验证 | `InspectorE2E.csproj`；配合 `tests/InspectorE2E/inspector-e2e.mjs` |
| [JobLibsBenchmark](JobLibsBenchmark/README.md) | 与第三方 Job 库对照 | 需本地准备完整工程/依赖；仓库只跟踪部分源码 |
| [JobSubmitBench](JobSubmitBench/JobSubmitBench.csproj) | 提交路径微基准 | 项目文件 |
| [JobSystemPerfBench](JobSystemPerfBench) | 原生调度器原语性能夹具 | `CMakeLists.txt` |
| [perf-guard](perf-guard/perf-guard.ps1) | 配对性能门禁脚本与[基线](perf-guard/baseline.json) | 按需运行；是否属于发布门禁看当前工作流 |
| [SafetyInterceptProbe](SafetyInterceptProbe/SafetyInterceptProbe.csproj) | 容器并发访问/拦截探针 | 项目文件 |
| [SafetyLockOverheadBench](SafetyLockOverheadBench/SafetyLockOverheadBench.csproj) | 安全锁开销测量与最小复现 | 项目文件及 `repro/` |

这些工具保留历史证据，不保证每项能脱离原机器/依赖独立运行。需要删除或归档时先确认最近引用、对应性能报告与工作流依赖。

## 本地专属

`.gitignore` 默认忽略 `tools/*`，仅显式放行长期工具；例如工作流注释提到的 `HotReloadProbe` 是本机专属脚手架，不在仓库中。运行生成的 `build*/`、原生产物与基准结果也不要提交。

## 维护规则

- 新产品功能与构建输入不放进 `tools/`；这里不放运行库公共 API。
- 增删工具目录时同步本表的职责、入口与分类，并运行 [tools 导览覆盖检查](../tests/ToolsGuideCheck/check.ps1)：每个跟踪的 `tools/<目录>/` 必须在本文件有链接；新增长期门禁工具时同时更新 CI 和根 README 的 Tests/Tools 入口。
- 性能工具报告必须带批次、配置、输入和测量口径；不能把历史工具结果当当前基线。
- 只调整文件/说明时，至少运行对应工具构建或文档链接检查；涉及公共运行库或原生重构时，按[架构地图](../docs/public/Architecture-and-Project-Layout.md)走完整回归，并用[重构行为基线](../docs/public/Refactor-Behavior-Baseline.md)对照测试与生成快照。
