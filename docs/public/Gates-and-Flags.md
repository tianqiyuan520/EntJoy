# 门控与设置键契约（Gates and Flags）

本文是**对外契约**：列出所有运行期设置键（原生 + 托管）与构建期开关，说明**默认值、语义、
能否关闭**。调度器配置**不再读取进程环境变量**；`ENTJOY_*` 名称仅作为设置键保留。
改动任何一个默认值都属于**行为变更**，必须走等价性断言（原生 20 跑 + 转译器单测 + 夹具全断言 + 默认档发射产物逐字节比对）。

> 运行时约束见 [运行时契约与已知边界](Runtime-Contracts-and-Known-Limitations.md)。
> 下文表格中的 `ENTJOY_*` 是设置键名，不是环境变量来源。代码侧通过 `JobConfig.NativeSettings`
> 或 `NativeJobScheduler.ConfigureNativeSetting` 写入；未设置时使用内置默认值。

## Relationship 验证

Release Gate 包含必需的 relationship-test：Linux 显式 Managed、Windows 显式 Native，运行 M:N 规模、三种形态长稳及批量分配预算。每次提交使用短规模，extended 输入或周期性运行使用百万边压力及每形态百万轮。实际后端、运行规模、结束标志、样本与内存上界均核对，结果作为 artifact 保存。

NativeTranspiler 回归另实际编译、运行 Debug/Release 的 Relationship C++/ISPC 样例。参数、复跑入口和预算见 [RelationshipValidation](../../tools/RelationshipValidation/README.md)。

## 性能门控

`tools/perf-guard/perf-guard.ps1` 是性能回归门控：固定 5 项负载（`ijob_ns_per_job`、`batch_single_ns_per_job`、`chunk_job_cpp_1024_us`、`query_foreach_100k_us`、`chunk_job_cpp_100k_us`），2 worker + 关分层编译，best-of-3 取最小，对 `baseline.json` 的比值超过 **1.5×** 退出码 1。它不在 CI 里，需手工跑（`powershell -NoProfile -File tools\perf-guard\perf-guard.ps1`）。

`baseline.json` 记录在提交 `e33a4f05` 的树上，`note` 字段写明录制机器、时间、CPU 负载与 worker 数。其中 `ijob_ns_per_job`、`batch_single_ns_per_job` 两臂由 `tools/JobSubmitBench` 产出，该工具现已随仓库跟踪；旧基线录制时其本地版本未入库，因此这两臂的数字仍只有同一台机器、同一份工具下的前后对比才成立；另外三臂由已跟踪的 `tools/EcsComparison` 产出。改门控或改基线都按"带时间戳的主张"处理，不当作不变量。

最近一次读数与基线对照见 [性能基线（2026-12-01）](Performance-Baseline-20261201.md) 的 K 节：门控 PASS，三项 ECS 检查为基线的 1.29–1.47×。

2026-12-20 在 AMD Ryzen 7 8845H 上于 pair 公有字段迁移后重跑完整门禁（`powershell -NoProfile -ExecutionPolicy Bypass -File tools\perf-guard\perf-guard.ps1`，3 reps best-of-each、`ENTJOY_JOB_WORKERS=2`、`DOTNET_TieredCompilation=0`、CPU 负载 26%）：9 个臂全部 `ok`，`PASS`，未重录基线。最大基线比为 `batch_single_ns_per_job` 的 1.497×（best 169.2 ns / 基线 113 ns），`ijob_ns_per_job` 为 1.218×，`chunk_job_cpp_1024_us` 为 1.041×，其余六个臂为 0.846–1.200×。完整输出保存在本次运行的 `%TEMP%\entjoy_perf_guard_full3.log`。跑门禁前须重建 `EcsComparison` 与 `JobSubmitBench` 的 Release 输出，并将同一 Release 构建的 `NativeDll.dll` 放入 `JobSubmitBench` 输出目录。

## 约定

- 解析时机：原生配置在首次 `JobScheduler.Initialize` 时冻结；之后仅 `ENTJOY_JOB_BATCH_TABLE_DUMP` 可写。
- 构建期开关**不会因 env 变化触发重新生成**：改它必须 `dotnet build-server shutdown` + `-t:Rebuild`。
- **默认开的功能一律保留其 `=0` 关闭口**（那是验收与回退的入口，不是"无意义功能"）。

---

## A. 默认开启的性能功能（`=0` 关闭）

这些是**已验收**的优化，默认档即开启；`=0` 用于 A/B 与回退。**不要删它们的关闭口。**

| env | 默认 | 语义 | 作用域 |
|---|---|---|---|
| `ENTJOY_TILES_UNIFORM` | 开 | 等宽 GeneralRange **不物化** `tileBuffer`（算术推导 tile 边界） | 非 guided 的 General 路 |
| `ENTJOY_TILE_FASTPATH` | 开 | 把每-tile 的固定开销提到每批 | 同上 |
| `ENTJOY_CLAIM_ADAPT` | 开 | **逐 job 学习认领几何**（散开 / 邻近） | General 路 |
| `ENTJOY_WAKE_POLL` | 开 | 提交侧"需求感知"唤醒：有人在轮询注入器时**一个字节都不写** | 全部派发入口 |
| `ENTJOY_SPIN_NEEDS_WORK` | 开 | 大自旋窗只在"注入器里还有活"时给（否则退火 park，不抢 SMT） | worker 停靠 |
| `ENTJOY_PHYSCAP_SMALLJOB` | 开 | 小 job 的 worker 上限退到**物理核数**（避免 SMT 兄弟互抢） | 调度入口 |
| `ENTJOY_SYSTEM_READ_WRITE_ORDER` | 开 | ECS 读→写串行化（唯一被发现的静默竞态，已修 + 4 用例） | ECS 系统调度 |

`TILES_UNIFORM` 和 `TILE_FASTPATH` 默认覆盖非 guided 的 General 等宽区间。
`ENTJOY_TILES_UNIFORM_ALL=0` 将两者收窄到 `cs <= 16`，用于对照验证。
每个 tile 保持一次内核调用；guided、ECS Chunk 和 Entity 路径保留各自的布局。

## B. 已验收的策略阀（可调，非开关）

| env | 默认 | 语义 |
|---|---|---|
| `ENTJOY_JOB_WORKERS` | 逻辑核心 − 1 | worker 线程数（`>= 0` 生效） |
| `ENTJOY_CLAIM_SPAN` | **1024** | 每次认领的**元素跨度**（`=0` 关闭 ⇒ 复现旧行为）。对 `itemsPerTile ≤ 256` 生效；上限取每 worker 公平份额、下限取 `claimCap` |
| `ENTJOY_CLAIM_BATCH` | 0 = ECS 1、其余 4 | 每次认领的 tile 上限；显式值优先于默认，`step = clamp(tileCount/workers, 1, cap)` |
| `ENTJOY_TILES_PER_WORKER` | **512** | flat parallel-for 的默认 tiles/worker（**只影响 flat 路**）。64 → 512：8 worker、1e6 元素交替配对整步 −2.8～−3.5% |
| `ENTJOY_TILES_UNIFORM_ALL` | 开 | 等宽边界推导与批内快照覆盖任意 cs；`=0` 收窄到 cs <= 16 |
| `ENTJOY_KERNEL_O2` | 关 | 构建期：`=1` 关闭 ClangCL 的附加 O3 优化选项，保留基础 `/O2 /fp:fast`。默认追加 `-O3 -ffp-contract=fast`；转译内核使用 `-fno-unroll-loops`，调度器使用 `-funroll-loops`。AutoSIMD 精度目标保留独立配置 |
| `ENTJOY_JCC_TARGET_US` | 6400 | `ResolveChunkSize` 的 `two_factor` 分支唯一消费者（目标每 tile 串行量，µs） |
| `ENTJOY_SPIN_BUSY` | 8192 | busy 自旋窗（pause 次数）。**只改自旋时长，不改变语义** |
| `ENTJOY_STATS` | 开 | 诊断统计总开关（`=0` 旁路全部纯诊断 RMW）。⚠ `g_backendBatchesOutstanding` **不**受它门控 |

## C. 安全阀 / 兼容阀（默认保守）

| env | 默认 | 语义 |
|---|---|---|
| `ENTJOY_NATIVE_ALLOW_MISMATCHED_FALLBACK` | 关 | 允许加载**版本不匹配**的原生库（默认拒绝；`=1` 才放行） |
| `ENTJOY_WORKER_AFFINITY` | 关 | worker 绑核（默认交 OS 自由调度，避免 SMT 双线程死绑共享执行单元） |
| `ENTJOY_JCC_ROBUST` | 关 | JCC 健壮分类（环形窗中位数 + 最小样本 + 冷却 + 双向迟滞 + 周期探针）。**价值 = 可复现性，不是速度**：同一负载 8 rep 下默认档 chunk 呈**双带**、摆 **11.2×**（更早抽样见过 ~40×），开启后压到 **1.0001×**。**已按纪律验收（6 对同会话/逐对同号/五段全看）⇒ 结论"不提默认"，理由 = 性能中性无净收益**：整步在 **median 口径 +0.054 ms（2/6）** 与 **min 口径 −0.081 ms（4/6）** 下**符号相反**、都没达到"逐对同号"；`count` 段稳定略好（5/6、−0.06 ms）。⚠ 两臂共有的 ~2× 偶发停顿是 doc12 表 16 已定性的 **GC/OS 停顿**（只污染 median 口径），**不是**本开关的缺点。⇒ 定位为**可选的可复现性阀**（显式开启可换稳定，代价是偶发停顿）；或改用**钉住 `cs`**（`ENTJOY_JOB_BATCH_TABLE` / `ENTJOY_TILES_PER_WORKER`）这条更便宜的路径。⚠ 开启后被判 mem-bound 的 job 只写**粗**成本通道（`GetPerElemCost` 可能为 0，须读 `GetCoarseCost`） |

⚠ **不在框架 env 面、但影响所有跨栈读数：主线程 assist** —— 框架只提供托管 API
`NativeJobScheduler.SetMainThreadAssistEnabled`（导出 `JobSystem_SetMainThreadAssistEnabled`），
**默认关**（`JobSystem.cpp:750 g_mainThreadAssistEnabled{false}`），框架**不解析任何 env**；战斗仓
`CPUBattleEcs` 也已不再设置该开关（早期版本用 `ENTJOY_ASSIST` 且默认开，`!= "0"` 的 opt-out 已改为 `== "1"` 的 opt-in 后被移除）
⇒ **现在的战斗基准一律 assist 关**。⇒ 引用 doc15–doc17 的读数时仍须注明它们产生于"游戏侧默认开"时期，
doc10 时代的 `ab-aligned.ps1` 则显式 pin 关；Unity 侧无对应物（B 侧 `[M4-DISCLOSE]①` 自己标了这一点）。
收益判据（同会话交替）：15 worker 配对 Σ5 **0.959（开）vs 1.052（关）**，亏损全在 Flow（393 个 BFS 薄波被等待者插入后逐波串行链被打乱）；
8 worker 126.61 vs 130.11 ms、4 worker 199.15 vs 198.32 ms —— 差在臂内极差内。
`EntJoySample/01_JobSystem/PreciseWakeBench`（`ENTJOY_ASSIST=1` 走同一 API）在 1/2/4/8/15 worker 下 p99 无稳定符号，
而计数器证明主线程确实参与（`assistExec` 60–699、`assistTiles` 2.8k–11.4k）
⇒ 该设计收益上限只有 1/(workers+1)，worker 铺满物理核后被争用抵消；**保留为 opt-in，不进默认路径**。

## C2. 代码侧配置

```csharp
JobScheduler.Initialize(new JobConfig
{
    Workers = 8,                    // 0 = 逻辑核数 − 1
    Guided = true, GuidedK = 4, GuidedFloor = 16,
    MainThreadAssist = false, WorkerAffinity = false,
    ClaimSpan = 1024,               // null = 内置默认，0 = 关闭按跨度认领
    ClaimBatch = 4,                 // null = 内置默认
    ClaimAdapt = true,              // null = 内置默认（开）
});
```

`JobConfig` 字段是预设基线，始终写入原生配置；`NativeSettings` 按键覆盖同一预设。
可空字段为 `null` 时不写该键，由内置默认值决定。

`NativeSettings` 在原生启动前写入 `JobSystemConfig` 支持的设置。键沿用 `ENTJOY_*` 命名，例如 `ENTJOY_SPIN_BUSY`、`ENTJOY_TILES_PER_WORKER`、`ENTJOY_WAKE_POLL`。

```csharp
JobScheduler.Initialize(new JobConfig
{
    NativeSettings = new Dictionary<string, string>
    {
        ["ENTJOY_SPIN_BUSY"] = "2048",       // 值按字符串传，含逗号列表的设置同样支持
        ["ENTJOY_TILES_PER_WORKER"] = "8",
        ["ENTJOY_WAKE_POLL"] = "0",
    },
});
```

启动前也可单独写：`NativeJobScheduler.ConfigureNativeSetting("ENTJOY_SPIN_BUSY", "2048")`，传 `null` 清除覆盖回到内置默认；`NativeJobScheduler.GetNativeSetting(name)` 读显式设置值。未覆盖名字返回 `false`/`null`，托管回退后端恒为 `false`。除 `ENTJOY_JOB_BATCH_TABLE_DUMP` 外，原生设置必须在首次初始化前写入；初始化后再写启动型设置返回 `false`。

调试面板不由调度配置控制；代码侧用 `NativeJobScheduler.LaunchDebuggerGUI()` 直接启动。

## D. 诊断 / 器械（默认关，零开销）

调用 `NativeJobScheduler.Report()` 可输出本进程绑定的原生库、调度配置和统计摘要。

| env | 语义 |
|---|---|
| `ENTJOY_JCC_VERBOSE` | 打印 `ResolveChunkSize` 决策 + 退役学习快照 |
| `ENTJOY_DIAG_JCC` | JCC/分块**决策计数**仪器（每个 return 路径次数 + chunk 分布 + 每批 workerCount） |
| `ENTJOY_DIAG_NATIVE_PHASE` | `Complete()` 分段诊断 |
| `ENTJOY_DIAG_NATIVE_SCHED` | 原生 `Schedule` 分段 |
| `ENTJOY_DIAG_CSHARP_PHASE` / `_WINDOW` | 托管侧分段 |
| `ENTJOY_DIAG_NATIVE_BIND` | `[NATIVEJOB]` 接线/首用/批表绑定明细（默认静默，只留一行总开关状态） |
| `ENTJOY_DIAG_E1` / `_MS` | E1 worker 忙比 / 相位尾部 |
| `ENTJOY_DIAG_TIMING` | 开启计时样本采集及每 tile CPU/核心诊断，关停时打印直方图；原生活动采集也记录批次样本 |
| `ENTJOY_JOB_TILE_TRACE` | 逐 tile trace（会**关掉** tile-run 合并） |
| `ENTJOY_CLAIM_STAT` | 认领点 rdtsc 探针（量共享游标 cacheline 弹跳） |
| `ENTJOY_JOB_BATCH_TABLE` / `_DUMP` | 逐 job 内批档表（键 = 内核在本模块内的 **RVA**，非 ASLR 指针哈希）；`_DUMP` 打首见键的尺寸 |
| `ENTJOY_BATCHID_CALLBACK` | 逐批回调（把托管异常绑定到具体 batch） |
| `ENTJOY_DEBUG` | Dear ImGui 调试面板 |
| `ENTJOY_DUMP_BINDINGS` | 生成器侧：dump 形参绑定 |

启动期回显（`[SIMD]`、`[JOBBATCHTABLE]`、`[CLAIM*]`、`JobSystem|guided=…`、DLL 绑定自证）与收尾摘要（`[JOBPHYS]`/`[JOBGEN]`/`[JOBF6]`/`[JOBGEOM]`/`[JOBF2F4]`/`[JOBWAKE]`/`[JOBWAKEPOLL]`）默认不打印：调用 `NativeJobScheduler.Report()` 时一次性输出。

| **`ENTJOY_JOB_COST_CACHE`** | `=0` **真关 JCC**（`JobCostCache`）：不再调用 `ResolveChunkSize` 的按成本求和分支，未命中批表的调用点改由 `ENTJOY_TILES_PER_WORKER` 兜底。**这是"对齐档"的两个定义开关之一**（原生初值与托管默认值都读同一 env，否则 C# 的 Initialize 会盖回去）。源码见 `JobSystem_Scheduler.cpp` / `JobSystem.cpp`；证据见 doc16 §40 |
| **`ENTJOY_JOB_BATCH_BY_NAME`** | 按 **job 名**逐调用点钉死内批：`<JobName>:<batch>[, …]`。命中即 `ResolveChunkSize` **不被调用**（等价于 JCC 全关 + 逐调用点对齐）。名字 = 托管 `Type.Name`，指针由 `BindingsGenerator` 在 `NativeExports` 静态构造里经 `JobSystem_BindBatchName` 绑定 ⇒ **不随重编漂移、不含工程命名空间**（`ENTJOY_JOB_BATCH_TABLE` 的 RVA 键**会**随重编整组漂移且失败静默，只保留作诊断/兼容）。未绑上的名字**逐个打印** + `resolved=N/M`；默认档零噪声。证据见 doc16 §40/§46 |

⚠ **补登说明（2026-10-07）**：这两个开关是 doc15–doc17 里"**对齐档**"（JCC 全关 + batchSize 逐调用点与 Unity 一致）
的**唯一定义器件**。此前它们只出现在 gridsearch 的战役文档中，不在本契约表里 ⇒ 引用"对齐档"读数时
**必须同时给出这两个 env**，否则无法复现。

⚠ **`=0` 不是"Unity 粒度"**：
Unity 的 `IJobParallelFor.Schedule(n, 0)` 里那个 `0` 是**再平衡粒度**参数——其 C# 层**每个 CPU 核只调度一个 native job**，
batch 在核内顺序执行、空闲核按"偷一半"再平衡（[Unity 手册](https://docs.unity3d.com/2020.1/Documentation/Manual/JobSystemParallelForJobs.html)），
所以 `0` **不等于** `innerloopBatchCount=1`。用本开关把内批钉成 `1`（"对齐档"的旧做法）会让 EntJoy 的 work item 数
比 Unity 实际细 2–3 个数量级（实测 Flow 3,162 → 702,392），是**诊断臂**而非对齐；Unity 侧自己在 Integrate 上也不用 `0`
（`BattleBenchM4Entry.cs:462` 改成 `64` 并注明"照抄 A 的 0 会更慢"）。

诊断读数的**用法要点**：`[JOBWAKE] skipped=` 在 `wakePoll=ON`（默认）时**恒为 0** ——
真正的跳过数见 `[JOBWAKEPOLL]`。`[JOBF2F4] applied` 记录等宽边界推导和批内快照的使用批次数，`uniformAll` 表示区间大小覆盖范围。

## E. 构建期开关（生成器 / MSBuild）

| 开关 | 默认 | 语义 |
|---|---|---|
| `ENTJOY_LTO` | 关（`== "1"` 才开） | 给 `NativeTranspiled` 开 LTO（MSVC `/GL`+`/LTCG` 等价物）；生成器把开关写进 CMake |
| `ENTJOY_NT_SNAP_DIR` | — | 发射面快照目录（夹具的 emit-snapshot 基线） |
| `EntJoyAutoSimdMeasured` | error | AutoSIMD 显式放行（默认对未测量内核报错） |
| `ENTJOY_MSVC_EXTRA_FLAGS` | — | 追加给 MSVC/真机构建的额外开关（**实验用**：R21/R27/R28/R34 用它试过 `/Os`、`/GS-`、`/Qpar-`）。⚠ 真机 `NativeTranspiled` 是 **clang-cl** 编的（VS 自带 LLVM），**MSVC 专属开关会被静默忽略** ⇒ 用它得到的"空结果"不等于"MSVC 也这样"（doc16 §44.16） |

⚠ **2026-10-07 有一条"加了又撤"的开关，记在这里以免后人重走**：曾实现过构建期属性
`EntJoyNativeUnityBatch`（`0` = 交付档单 TU / `N>0` = 每 N 个发射件一批的"开发档"，两档各占
`build` / `build-batchN` 目录与独立哈希清单）。**同日撤销**，因为实测它解决错了问题：
"改一个 job 体 ~20 s"的真因是生成器 D1 清理误删 `ispc.exe` 的产物 `SharpNative_*_ispc.h`
（见下），**修那个 bug** 后端到端 **19.8–22.8 s → 9.5 s**；而该开关最好的一档反而**更慢**
（同一处改动：批 0 = **2.70 s** / 1 个 unity obj，批 8 = **4.89 s** / 18 个 —— 小 TU 各付一次编译器启动）。
⇒ **交付档单 TU（`CMAKE_UNITY_BUILD_BATCH_SIZE 0`）保持不变，也不需要暴露成开关**；
`set(...)` 用普通形式（非 CACHE）即可：它**遮蔽**缓存项，天然免疫"旧缓存把交付档改掉"。

⚠ **同日撤回一条原读数**：曾写成"单 TU 13.4 s → 批 8 3.3 s（本仓实测）"，**不成立**，已删。
那份对照比较的是两份**不同代**的生成工程文件（`build` 的 `ZERO_CHECK.vcxproj` 停在 2026-09-13、
`.vcxproj` 停在 10-07 22:57，而 CMakeLists 已 23:19），且 `cmake --build --target NativeTranspiled`
**不跑 ZERO_CHECK** ⇒ 老目录的工程文件根本不参与重生成。
**真因（2026-10-07 已修）**：生成器的 D1 清理（`PruneStaleGeneratedFiles`）按"不在本次写出集合里就删"，
而 `SharpNative_*_ispc.h` 是 **`ispc.exe -h` 的产物**（CMake `add_custom_command` 的 OUTPUT）、生成器从不写它
⇒ 每次生成把这 31 个头删光 ⇒ CMake 判定 31 个 ISPC 步骤输出缺失、全部重跑（≈13 s）。
修复后：生成后头数 0 → **31**，原生 **15.9 s → 2.80 s**，端到端 **19.8–22.8 s → 9.5 s**。
增量生成与构建检查见 [NativeTranspiler 翻译边界与诊断](NativeTranspiler-Boundaries-and-Diagnostics.md)。

> **codegen 的三个开关已删除、行为已固定**（2026-10-04，不再是可配置项）：
> · `ENTJOY_VALUE_BIND` → 固定为"字段**参与某处循环的行程数**则按值绑定"；
> · `ENTJOY_SCALAR_RESTRICT` → 固定为**窄档**（只给出现在循环内的纯值字段形参加 `__restrict`）；
> · `ENTJOY_LIST_RESTRICT` → 固定为**开**（仅当该 job 只有一个 NativeList 且其长度决定行程数；
>   两个可能别名 ⇒ 加 restrict 就是说谎/UB）。
> 三者都是已验收的默认档行为，删的只是"选另一支"的历史臂；详见 doc13 §5.4/§5.4b。

`AutoSIMD.Enabled` 的 C++ 作业与静态数组循环统一进入 AutoSIMD 自动 lowering：入口按作业形态选择可用策略，统一的 provenance 为 `// AutoSIMD: vectorized`，拒绝时写 `// AutoSIMD: scalar fallback: <原因>`。`IJobParallelFor` / `IJobFor` 批函数、`IJob`、普通 `IJobChunk` 与静态数组循环都由同一 AutoSIMD 请求覆盖；不能安全向量化的形态发射标量 C++。`IJobEntity` 或显式 `ChunkEnabledMask` 组合报告 NT031 并使用标量意图。当前没有实验性环境开关或版本选择。完整状态与边界见 [AutoSIMD 实现交接](AutoSIMD-Implementation-Handoff.md) 和 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md)。

⚠ **已删除、不要再引用**：`ENTJOY_PACK_SCALARS`（默认关且开启即构建失败，整条通路已删）、
`ENTJOY_SCHED_PRIO`、`ENTJOY_COMPLETE_SPIN`(+`_ADAPT`/`_BIGNS`)、`ENTJOY_SPIN_HOT_US`、
`ENTJOY_WAKE_POLL_NEED`、`ENTJOY_DEFER_WAKE`、`ENTJOY_CLAIM_BLOCK`、`ENTJOY_CLAIM_GUIDED`、
`ENTJOY_CLAIM_SLICE`、`ENTJOY_TILE_STRIDE`、`ENTJOY_JCC_MEMBOUND_COARSE`、`ENTJOY_PHYSCAP_MAXELEM`。
删除判据与逐条证据见 doc13 §5。

## F. 未决（保留观察）

| env | 默认 | 状态 |
|---|---|---|
| `ENTJOY_GUIDED_TILES` / `_K` / `_FLOOR` | 关 | driven by `g_guidedEnabled`（**guided 的 tile 尺寸**策略，chunk ∝ 剩余）。与已删的 `ENTJOY_CLAIM_GUIDED`（**认领预算**收缩）是**不同机制**；文档对该轴**无否证结论** ⇒ 暂不删。它经公开导出 `JobSystem_ConfigureGuided` + 托管 `NativeJobScheduler.SetGuidedEnabled` 暴露 ⇒ 删除会动 ABI，需单独决策 |
| `ENTJOY_FORCE_INNER_BATCH` | 0 = 关 | 强制显式内批 + 跳过 JCC；同时是 `JOB_BATCH_TABLE` 未命中时的**活回退支** |
