# EntJoy 生产准入报告

- 基线：`dev` 分支 `1.1.0`（2027-01-02），含生产准入加固与可选代码增强。
- 范围：构建与部署、ECS/Jobs/Collections 运行时、NativeTranspiler/AutoSIMD、测试与文档门禁。
- 结论：**可以在限定范围与条件下投入生产；不能声称“零漏洞”。** 当前版本没有发现已知未修复的高危缺陷；剩余项是已文档化的设计边界，以及必须在目标平台完成的验收（尤其长稳、sanitizer 与硬件相关项）。

平台支持范围见 [生产支持矩阵](Production-Support-Matrix.md)；线程、生命周期与语义边界见 [运行时契约与已知限制](Runtime-Contracts-and-Known-Limitations.md)。

## 已关闭的问题

| 类别 | 问题 | 处置与回归证据 |
|---|---|---|
| 构建 | `tests/NativeDll.Tests` 中 9 个测试 exe 各自重编核心，4 路并行时内存耗尽 | 改为共享 OBJECT 库；核心 8 个源文件只编译一次，19 个测试 exe 链接共享对象 |
| 构建 | `Stage4_AbiCompatibility` 的 CMake 清单缺少 `JobSystem_Error.cpp`，链接失败且 CI 未覆盖 | 统一引用 `src/NativeDll/JobsCoreSources.cmake`；Stage4 构建通过；新增源清单漂移检查 |
| 构建 | Source 模式下多个项目并行编译 NativeDll 可能打满内存；`NativeCompileTask` 的 `--parallel` 无上限 | `EntJoyNativeParallelism`（默认 `min(4, 核数)`）；按 `NativeDllDir` 的跨进程编译锁；并发实测第二个项目等待后成功 |
| 运行时 | `NativeRingQueue` 的 `Count/IsEmpty/IsFull/Capacity` 在正常 SPSC 角色并发时误抛异常 | 引入只读状态门（与生产者/消费者角色兼容、与管理操作互斥）；新增角色并发与状态读取互斥回归测试 |
| 观测 | 原生装载、热重载与初始化失败原因只写 stderr；调用方无法查询后端与句柄数 | `JobScheduler.GetStatus()` 返回 `JobRuntimeStatus`（后端、线程数、NativeDll/转译模块路径与哈希、ABI、失败原因、存活原生句柄数）；加载/初始化失败路径记录原因 |
| 转译 | 随机差分发现：合法 uint 表达式生成 `simd_value<int> * unsigned int` 无法编译 | `SimdValue.h` 增加 `unsigned int` 的 `+ - *` 双向标量重载（与既有位运算重载一致） |
| 转译 | 随机差分发现：uint 局部量与 `u` 字面量比较未走无符号比较 helper | 比较选择同时依据语义 uint 类型；生成期回归用例 `UintLiteralArithmeticAndBitwiseComparisonUseVectorOperators` |
| 数学 | 缺少 `MathF.Round` / `Math.Round` 跨语言精确边界夹具 | 新增 2030 float + 4000 double 逐位向量夹具，覆盖五种中点舍入、位数上下界与阈值边界 |
| 稳定性 | 缺少长稳/句柄/分配守恒自动门禁 | `tests/SoakGate`：World/结构变更/Query/快照恢复/Job + 五类 Persistent 容器 churn；校验原生句柄、`PersistentAllocator.Allocs==Frees`、`Foreign/Stale==0`、`TrimPooledMemory` 后 `PooledBytes==0`、`ChunkMemoryPool.Trim()` 后 `ReservedBytes==0`、内存增长预算；支持 JSON 报告；已接入 `extended-stress` 60 秒门禁 |
| 治理 | ABI/版本/文档声明可能漂移 | `check-contract-constants.py` 校验 C#/C++/生成器/测试 stub 的 ABI（当前 7/10）、包版本（1.1.0）与公开文档一致；`check-native-source-manifests.py` 校验所有原生 CMake 工程使用统一源清单 |
| 测试 | AutoSIMD 缺少随机程序差分 | `tests/NativeTranspilerFuzz`：64 个确定性随机程序（int/双输入 int/uint/float/double），与 C# 参考逐元素对拍；`--salt` 支持多种子，已接入 CI 生成物一致性与 Release 回归；每个类型首个失配 job 自动缩小到 `length=index+1`、`batch=1` 并输出 `FUZZ MINIMIZED` 复现行 |
| 语义 | 原生 C++ 整数 `/`、`%` 未检查除零与有符号溢出 | 标量路径调用 `EntJoy::Arithmetic::Divide/Remainder` 守卫并映射 `DivideByZeroException`/`OverflowException`；AutoSIMD 仅对可证明安全的常量除数向量化，其余退回带守卫标量；新增 `IntegerDivisionGuardTests`、`NativeExecutionErrorMappingTests` 与转译回归 |
| 运维 | `WorldDebugServer` 无访问控制 | 默认生成随机访问令牌（`AccessToken`）并支持自定义令牌；校验 Host/Origin 与 `X-EntJoy-Token`/`?token=`，未授权 401、跨源/非本机 403；查看器页面与 E2E 脚本同步携带令牌 |
| 快照 | World 快照无总大小预算 | `WorldSnapshot.SizeBytes`/`DataBytes` 与 `WorldSnapshotLimits.MaxBytes`（默认 256 MiB）；生成或恢复超限分别抛 `InvalidOperationException`/`InvalidDataException`；新增 `WorldSnapshotLimitTests` |
| 确定性 | 缺少可选的确定性浮点构建档 | `EntJoyDeterministicFloatingPoint=true` 把所有生成 job 移入精确浮点编译单元，并移除 MSVC/Clang/GCC fast-math 标志；新增生成期 CMake 回归 |
| 诊断 | 结构 API 跨线程误用缺少即时提示 | Debug 构建可选开启 `EntityManager.RequireMainThreadStructuralAccess`，跨线程结构变更/启用位写入立即抛 `InvalidOperationException`；新增 Debug 回归 |
| 构建 | 遗留 `src/NativeDll/NativeDll.vcxproj` 不参与构建且与 CMake 清单漂移 | 删除 |

## 本会话验证记录

以下为实际执行并检查退出码的结果（本机 Windows x64，Release；日志位于被忽略的 `artifacts/audit-20270102/`，不随仓库分发）：

- `NativeTranspiler.Tests` Release：**884/884**（含整数除法守卫、安全常量向量化与确定性浮点 CMake 回归）
- `EntJoy.ECS.Tests` Release：managed **1143/1143**、native **1143/1143**；Debug 新增线程归属断言定向测试 **2/2**
- `HotReload.Tests` Release：**8/8**
- 原生 CTest：**21/21**（含 `RoundDigitsBoundaryTests` 与 `IntegerDivisionGuardTests`）
- `tests/NativeTranspilerFuzz`：默认 salt 0：`FUZZ PASS: jobs=64 cases=92160`；salt 1、2 各 64 个程序、92160 组对照全部通过；生成 C++ 中 64/64 为 `AutoSIMD: vectorized`，0 个 scalar fallback
- `tests/SoakGate`：native 短跑与 managed 短跑均 PASS；native 实测 `allocs==frees`、`foreign=0`、`stale=0`、`pooledBytesAfterTrim=0`、`chunkReservedBytesAfterTrim=0`
- `Stage4_AbiCompatibility` CMake 构建成功；9 个原生 CMake 工程 configure 成功
- 文档/流程检查：`check-native-source-manifests.py`、`check-contract-constants.py`、`check-public-docs.py`、`actionlint`、`DocLinksCheck`、`ToolsGuideCheck`、`Test-GateWiring.ps1` 全部通过

## 仍需目标平台验收的风险

这些不是当前工作树的已知未修缺陷，但未在本机完成，不能当作已验收：

1. **72 小时长稳**：在目标平台用 `tests/SoakGate` 的 `--seconds 259200 --report <path>` 运行并归档报告；当前 CI 的 `extended-stress` 只有 60 秒门禁。
2. **原生 sanitizer 与压力**：Linux x64 的 ASan+UBSan、TSan、生成内核 sanitizer 由 CI 作业提供；本会话未在本机复跑，Windows 原生 sanitizer 不在自动门禁内。
3. **真机与硬件差异**：Windows ARM64 只有 NuGet 消费冒烟；Linux ARM64 的 CTest 覆盖不含真实性能；AVX512 仅在本地 SDE 验证数值、非 CI 门禁；NEON 仅有 qemu 数值验证，性能需真机复测。
4. **性能与确定性**：性能基线与 `perf-guard` 针对特定 Windows x64 机器且为手动门禁；AutoSIMD 浮点结果可能因 FMA/近似数学出现 ULP 差异；整数 `/`、`%` 在 C++/AutoSIMD 标量路径已检查除零与有符号溢出，ISPC 后端仍按宿主算术语义；逐位确定性或跨平台一致语义必须关闭 AutoSIMD/原生或自行对拍，需要严格流程可用 `EntJoyDeterministicFloatingPoint=true`。
5. **未验证平台**：macOS / Android / iOS 无原生构建与验证；Windows x86 不支持；这些平台上的“理论上托管回退”不构成生产承诺。
6. **输入信任边界**：外部快照、自定义 `ReadSnapshot` 钩子、本地调试 HTTP 服务与原生库搜索路径需由应用层隔离；`WorldDebugServer` 仅限可信本机调试，不得暴露到网络。
7. **契约边界**：ECS 结构变更仅主线程；Job 依赖须无环；异常仅在抛出句柄的 `Complete` 传播；未释放句柄/容器会泄漏；Job 间冲突检测只覆盖写-写；`SharedBlob` 普通拷贝共享释放额度；`NativeHashMap` 键按原始字节（含 padding）比较；`Temp/TempJob` 帧末回收。以上按 [运行时契约](Runtime-Contracts-and-Known-Limitations.md) 使用，属于调用方责任。

## 生产准入条件

1. 使用同一次构建产出的托管程序集、`NativeDll`（ABI 7）与 `NativeTranspiled`（ABI 10）；启动后调用 `JobScheduler.GetStatus()` 核对实际后端、原生加载路径与 ABI。
2. 目标平台通过 Release Gate、可用的 sanitizer、压力与长稳（72 小时）验收，并保存报告；未通过前不启用对应原生/AutoSIMD 路径。
3. 遵守运行时契约：显式声明 Job 依赖、结构变更留在主线程、按所有权释放容器与句柄、关闭 AutoSIMD 或使用 IEEE/Disabled 处理确定性敏感路径。
4. 不把外部快照/Mod/调试接口当作可信输入；原生库目录保持可信。
5. 保留回退与灰度能力（纯托管回退、关闭 AutoSIMD），并在发布说明中列出已验证平台与未验证平台。

## 重新验证命令

```powershell
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj -c Release
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj -c Release
dotnet test tests\HotReload.Tests\HotReload.Tests.csproj -c Release
python tests\NativeTranspilerFuzz\generate.py --check
./tests/NativeTranspilerFuzz/run-multi-seed.ps1 -Salts '1,2' -Configuration Release
dotnet run -c Release --project tests\SoakGate\SoakGate.csproj -- --seconds 60 --max-growth-mb 128 --report artifacts\soak-report.json
python .github\scripts\check-contract-constants.py
python .github\scripts\check-native-source-manifests.py
```

本轮本地验证使用的原生编译均按 `-p:EntJoyNativeParallelism=2` 限制并发，避免复现早期构建内存峰值。
