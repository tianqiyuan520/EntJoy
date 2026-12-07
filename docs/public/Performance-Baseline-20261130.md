# 性能基线（2026-11-30 实测）

> 本文件是 2026-11-30 批次的原始读数。当前代码（`2f492080`）上的整套重跑见 [Performance-Baseline-20261201.md](Performance-Baseline-20261201.md)；两者属不同会话，绝对耗时不可相减或相除。

本文只记录**当前代码在本机重跑出来的数字**。历史 Unity/Burst/Godot 对比一律标为「历史记录」，本机不可复现，不与本文件数字相减相除。

## 结论速览

- 任务框架（11 个横向对比）：大任务各家差距 10% 内；小任务（4096 个单元素任务）`Parallel.For` 0.0269 ms 最快、EntJoy Managed 0.0389 ms 第二、`PowerThreadPool` 11.4001 ms 最差。
- ECS 对 Arch（100 万实体，15 轮配对）：2 组件 1.0137（EntJoy 慢 1.4%）、3 组件 0.6308（EntJoy 快 37%）、原生 job 对 Arch 0.2992（快 3.3 倍）。
- 原生 job 不是无条件更快：带 `WithEnabled` 过滤、块较大时比托管 job 慢 1.5–1.8 倍。
- 瓦片成本可量化：每瓦片 24.5 ns；100 万单位的 Build 上显式 `batch=64` 比框架自动快 32%（2.3673 → 1.5970 ms）。
- Unity 对照已在本机复跑（Unity 2022.3 + Burst 1.8.28，batchmode）：100 万实体 EntJoy 536.7 µs vs Unity 834.6 µs（2 组件）、937.7 vs 1,096.9（3 组件）；属跨进程对照，非配对。
- GridSearch 战役里的 Unity 宿主工程不在本仓库内，那部分仍为历史记录，未参与任何比较。
> **后续复核（2026-11-30 晚）**：本文件是被测当天的原始读数，其中三处在复测后被推翻，结论以 `Performance-Problem-Analysis.md` 为准：
> 1. A 节 S2「EntJoy 小任务输 `Parallel.For` 45%」——取最小值复测为 0.98–1.05，差距不可复现（多框架顺序执行缺独立预热）。
> 2. F2「块越大差距越大」——真实变量是**块内启用是否混合**；按 64 实体字分流修复后原生反快 2.4–3 倍。
> 3. F5「关系写随规模劣化 2.54→3.51×」——一半来自 Tier-0 未优化代码，关分层编译后每 op +31%（426→558 ns）。
> 4. G2「原生 chunk job 比托管 foreach 快 5.5 倍」——同上，矩阵口径；配对口径下 query 1.01 倍、chunk 1.06–1.07 倍。
> 5. L 节的「15 个等待者贵 44 倍」——那是 `std::atomic::notify_all` 的平台原语微基准，不是本仓库唤醒路径（worker 常驻 spin/futex）。
> 另：H1 与 G2 的矩阵口径（每臂新建世界）含 Tier-0 与冷页，单臂比值不可与共享探针配对混比。
## 口径

| 项 | 值 |
|---|---|
| 机器 | AMD Ryzen 7 8845H（8 物理核 / 16 逻辑核），15 GB RAM |
| 系统 | Windows 11 build 26100 |
| 运行时 | .NET SDK 10.0.400；基准运行于 .NET 8.0.30（BDN）与 net10.0（JobLibsBenchmark） |
| 采样时间 | 2026-11-30 09:51–10:18 |
| 代码状态 | HEAD `50d9a6ae`（测量时；此后提交只改本文件） |
| 统计口径 | 每组内：JobLibsBenchmark 取「每轮均值」的 9 轮中位；BDN 用 `ShortRun`（3 预热/3 迭代）的 Mean±Error；1M A/B 取 15 轮成对交错的中位比值；GridSearch 取 3 次运行的中位 |
| 编译档位 | 运行时默认档（分层编译 + 动态 PGO），每次运行首行的 `[MEASURE]` 记录实际档位。同一段代码在快/慢两档之间可差 2–4 倍，因此未带档位记录的读数不能横向比较；换档过程会让单个取样窗口跨档，所以 `ComparisonTiming.Measure` 按墙钟预热 500 ms（`SteadyStateMs`）后才取样 |
| 禁止事项 | 跨批次不相减、不相除；历史文档中的外部宿主数字不参与本文件任何比较 |

## A. 任务框架横向（11 个框架 × 6 场景）

- 命令：`tools/JobLibsBenchmark/bin/Release/net10.0/JobLibsBenchmark.exe --workers 16 --grain 4096 --rounds 9 --csv <out.csv>`，需先置 `ENTJOY_PHYSCAP_SMALLJOB=0`
- 原始数据：`%TEMP%\joblibs-20261130-095116.csv`（2970 行，含 checksum 校验列，全部 PASS）
- 读取时间：2026-11-30 09:53
- 单位：ms/样本，越小越好

| 框架 | S1-Add(1e6) | S2-TinyBatch(4096) | S3-三阶段 | S4-单任务 | S5-Xorshift(1e5) | S6-Branch(1e5) |
|---|---|---|---|---|---|---|
| EntJoy NativeCallback | 0.1372 | 0.0557 | 0.2783 | 0.0011 | 10.2532 | 50.8949 |
| EntJoy Managed | 0.1464 | 0.0389 | 0.2888 | 0.0009 | 10.3312 | 51.0402 |
| Misaki | 0.1652 | 0.1221 | 0.2686 | 0.0015 | 10.3402 | 51.4559 |
| Parallel.For | 0.1512 | 0.0269 | 0.3546 | 0.0012 | 10.4092 | 51.0063 |
| ThreadPool | 0.1374 | 0.6537 | 0.2621 | 0.0007 | 10.3494 | 51.0271 |
| Task.Run | 0.1488 | 1.0090 | 0.2719 | 0.0006 | 10.4421 | 51.0376 |
| ZeroAlloc | 2.6826 | 3.8025 | 1.5389 | 0.0040 | 17.9120 | 59.7857 |
| PowerThreadPool | 0.8597 | 11.4001 | 2.0434 | 4.8898 | 18.6619 | 58.5679 |
| Channel+threads | 1.8459 | 1.7095 | 5.3260 | 0.1441 | 11.4931 | 52.1664 |
| Bag+threads | 1.8169 | 1.7188 | 5.1756 | 0.1471 | 11.4667 | 52.1061 |
| Serial（单线程参照） | 1.1428 | 0.1009 | 3.5149 | 0.0001 | 122.0402 | 517.3393 |

读法：

- 大任务（S1/S5/S6）各家差距在 10% 内，EntJoy 与 Misaki、Parallel.For、ThreadPool 同档。
- 小任务（S2：4096 个单元素任务）差距最大：`Parallel.For` 0.0269、EntJoy Managed 0.0389，`PowerThreadPool` 11.4001。
- EntJoy 的 native 与 managed 两条路径在纯调度场景几乎重合（0.1372 vs 0.1464），说明瓶颈不是跨语言调用。

## B. ECS 框架对比（EntJoy vs Arch）

### B1. 10 万实体，BenchmarkDotNet

- 命令：`tools/EcsComparison/bin/Release/net8.0/EcsComparison.exe --filter *SystemComparison* --job short`
- 报告：`tools/EcsComparison/BenchmarkDotNet.Artifacts/SystemComparison-20261130-095819.log`
- 读取时间：2026-11-30 10:00
- 单位：ns/次

| 方法 | 2 组件 | 3 组件 |
|---|---|---|
| EntJoy（`IForEach` 遍历） | 44,119 | 49,958 |
| Arch（同样遍历） | 43,668 | 124,999 |
| EntJoyChunk | 26,145 | 49,132 |
| ArchChunk | 25,057 | 45,666 |
| EntJoyJobCpp（原生 job 跑同一 kernel） | 8,052 | 12,981 |
| EntJoyEmptyJobCpp（空 job 开销） | 801 | 947 |

### B2. 100 万实体，成对交错 A/B

- 命令：`EcsComparison.exe --ab-pair <armA> <armB> 15 0 1000000 <components>`
- 统计口径：15 轮，轮内 A/B 顺序反转，取每轮比值的**中位**
- 原始日志：`%TEMP%\ecs-abp-1m-c2-100357.log`、`ecs-abp-1m-c3-100734.log`、`ecs-abp-1m-jobcpp-101546.log`

| 臂 A vs 臂 B | 组件 | 中位比值 | A 更快轮数 | 块数（EntJoy/Arch） |
|---|---|---|---|---|
| query vs arch-query | 2 | 1.0137（EntJoy 慢 1.4%） | 1 / 15 | 1042 / 1000 |
| query vs arch-query | 3 | 0.6308（EntJoy 快 37%） | 13 / 15 | 1303 / 1250 |
| job-cpp vs arch-query | 2 | 0.2992（EntJoy 快 3.3×） | 15 / 15 | 1042 / 1000 |

读法：

- 2 组件时两者持平；3 组件时 EntJoy 明显更快，与 B1 的趋势一致。
- 同一份 kernel 走原生 job 时是 Arch 托管遍历的 1/3.3，说明这部分收益来自转译后的内联向量化，而不是 ECS 数据结构。

## C. GridSearch 样例分阶段

- 命令：`bin\EntJoySample.exe`（`Warmup 5 / Measure 100`，WorkerCount 15）
- 统计口径：3 次运行各阶段 p50 的中位，单位 ms
- 正确性：三次运行的输出前 10 均为 `74945 21160 15114 75587 37949 80702 88467 19643 11454 87386`，退出码 0

| 阶段 | run1 | run2 | run3 | 中位 |
|---|---|---|---|---|
| BuildCore-Cold | 0.455 | 0.447 | 0.431 | 0.447 |
| BuildCore-Steady | 0.442 | 0.427 | 0.468 | 0.442 |
| BuildWall-Cold | 0.994 | 1.015 | 0.983 | 0.994 |
| Query | 0.685 | 0.678 | 0.589 | 0.678 |
| QueryCore | 0.650 | 0.647 | 0.538 | 0.647 |

## D. docs 里性能内容的盘点与可重跑判定

`docs`（含 `archive`）里带性能数字的文档共 **98 份**，按目录分组判定如下。判定只针对“能否在本机复现同一对比”，不涉及这些文档自身的正确性。

| 目录 | md 总数 | 含性能数字 | 对比对象 | 本机可重跑？ |
|---|---|---|---|---|
| `docs/archive/gridsearch-campaign` | 17 | 16 | Unity / Unity Job System | 部分：ECS 对照已在本机复跑（见 J），基于 Unity 宿主的 GridSearch 战役 ❌ 需对应宿主工程 |
| `docs/archive/jobsystem` | 22 | 18 | Unity、隐式批、JobSystem 自身基线 | 部分：自身基线可重跑（见 A/C），Unity 与隐式批部分 ❌（隐式批功能已删除） |
| `docs/archive/ecs` | 18 | 12 | Arch / Unity ECS / DefaultEcs | Arch 部分本次已重跑（见 B/F），Unity ECS 部分 ❌ |
| `docs/archive/simd` | 17 | 11 | 自身 SIMD 路径与指令级对比 | ✅ 原理可重跑，本次未逐份复跑 |
| `docs/archive/performance` | 6 | 3 | 自身阶段基线 | ✅ 已被本文件 C 节取代 |
| `docs/archive/hotfield` | 6 | 4 | 自身随机访问优化 | 部分可重跑（`--allocation-probe`、`EcsComparison` 随机访问臂） |
| `docs/archive/hotreload` / `layout` / `packaging` / `gpu-offload` | 2 / 2 / 1 / 1 | 1 / 1 / 1 / 1 | 专项 | ❌ 需对应宿主或硬件（GPU） |
| `docs/public` 既有文档 | 15 | 若干 | 实现说明中的片段数字 | 以本文件为准；片段数字属历史 |

明确不可重跑、且本次**未引用其任何数字**的代表性文档：

- `docs/archive/gridsearch-campaign/07-框架完善与托管-vs-原生对比.md`（Unity 4.71 µs/job 等）
- `docs/archive/gridsearch-campaign/10-三轴终局对比-默认档对齐档与Job调度.md`（Unity 三轴）
- `docs/archive/ecs/20260823-EntJoy三方对比与水平评估.md`（Unity ECS / DefaultEcs）
- `docs/archive/jobsystem/20260823-Unity集成基准.md`（Unity Job System）
- `docs/archive/jobsystem/20260826-JobSystem-多Job调度开销基准与分析.md`（隐含批通道已删）

`tools/EcsComparison/UnityComparison` 保留了 Unity 工程源（`Assets`/`ProjectSettings`/`Packages`），本机装有 Unity 2022.3.62f3 与 6000.3.2f1，可用 `-batchmode -executeMethod` 复跑（见 J 节命令）；GridSearch 战役里的 Unity 宿主工程不在本仓库内，那部分不可重跑。
## E. 复跑前提

- `tools/EcsComparison` 的 native 臂曾因导出名过期（`__global_namespace__` → `_g_`）整批返回 `NA`，已在 `50d9a6ae` 修复；复跑前先确认 `NativeTranspiled.dll` 含 `Get_SharpNative_Job_g_*`。
- `JobLibsBenchmark` 必须设 `ENTJOY_PHYSCAP_SMALLJOB=0`，否则程序直接抛错退出。
- 两者都会在项目目录写 `BenchmarkDotNet.Artifacts/` 与 `managed-results.csv`，属生成物，不入库。

## F. 专项模式（`tools/EcsComparison` 各 CLI 模式，2026-11-30 10:20–10:24 同机会话）

命令统一为 `EcsComparison.exe <mode> [args]`，逐条日志在 `%TEMP%\ecs-<mode>-<HHmmss>.log`。除特别说明外，实体数 100,000，`ComparisonTiming` 默认 12 样本 × 8192 次重复并报中位。

### F1. 与 Arch 的同口径查询（`--matched-query`）

| 方法 | 2 组件 median | 3 组件 median |
|---|---|---|
| EntJoyQuery（`IForEach`） | 44.8 µs | 53.4 µs |
| ArchInlineQuery | 45.4 µs | 113.4 µs |
| EntJoyChunk | 27.3 µs | 51.1 µs |
| ArchChunk | 26.5 µs | 51.6 µs |

3 组件时 Arch 的非 Chunk 路径慢了 2.1 倍，Chunk 路径两者持平；2 组件时四者都在 26–45 µs，差距在 3% 内。

### F2. 带启用位图过滤时，原生 job 反而更慢（`--matched-filtered`）

同一过滤条件（`WithAll` + `WithEnabled`，50% 启用）下，原生转译 job 与托管 job 的对比：

| 组件 / 块 | 原生 job | 托管 job |
|---|---|---|
| 2 组件 / block=1 | 57.97 µs | 41.74 µs |
| 2 组件 / block=64 | 61.34 µs | 32.73 µs |
| 3 组件 / block=1 | 63.46 µs | 55.85 µs |
| 3 组件 / block=64 | 75.22 µs | 41.92 µs |

block=64 时原生慢 1.8–1.9 倍。**2026-11-30 复核**：真正的变量不是块大小而是「块内启用是否混合」——启用段长度 ≥ 块容量时原生 0.99–1.09 倍，段长 1–512（块内混合）时 1.3–1.9 倍；按 64 实体字分流后全部区间降到 0.33–0.42 倍。详见 `Performance-Problem-Analysis.md` 第 1 条。

### F3. 结构变更：10 万与 100 万实体（`--struct`）

5 轮中位，单位 µs（越小越好）：

| 操作 | 10 万 EntJoy | 10 万 Arch | 100 万 EntJoy | 100 万 Arch |
|---|---|---|---|---|
| create | 2,759 | 2,502 | 28,080 | 24,362 |
| add | 7,816 | 6,712 | 73,030 | 80,714 |
| remove | 6,914 | 7,596 | 71,982 | 77,496 |
| destroy | 2,779 | 2,812 | 29,623 | 28,718 |

10 万档 EntJoy 在 add/create 上落后 10–16%、remove 上快 9%；100 万档 add/remove 反超（快 10% / 7%），create/destroy 落后 3–15%。

该模式量的是整趟总耗时，与 `Structural-Change-Performance-Handoff.md` 的逐实体 ns/op（另一套 harness，按轮取最小）不是同一口径：把本节 add 的 100 万数字摊到每实体是 73 ns，而那篇记的是约 62 ns、比值 0.92（EntJoy 更快）。两套读数不可互算，判断当前实现请用那篇的配对法重跑，本节只提供整趟规模的量级。

### F4. ECB（记录后统一回放）与直调对比（`--struct-ecb`）

| 操作 | 规模 | 直调 µs | ECB 合计 µs | 比值 |
|---|---|---|---|---|
| create | 100 万 | 27,432 | 15,384 | 0.56 |
| add | 100 万 | 74,135 | 84,424 | 1.14 |
| remove | 100 万 | 70,302 | 81,883 | 1.16 |
| destroy | 100 万 | 29,106 | 38,777 | 1.33 |
| destroy-range | 100 万 | 28,646 | 29,857 | 1.04 |

ECB 只在“一次 create”上占优（0.56），其余操作比直调慢 4–33%。

### F5. 其它专项

| 模式 | 关键结果 |
|---|---|
| `--job-overhead`（1024 实体，2 组件） | job 1.0 µs、job-cpp 1.1 µs、chunk-job 3.1 µs、chunk-job-cpp 0.5 µs、chunk 3.3 µs |
| `--query-snapshot 1000000` | 变更后重建 740.0 µs / 复用 728.5 µs，重建增量 11.5 µs；变更时分配 199 B，复用 0 B |
| `--allocation-probe` | C++ job 0 B/call（2、3 组件）；Query 2 组件 0 B/call，3 组件 48 B/call |
| `--matched-dependency` | 依赖链 job 15.3 µs（105 块，48256 次值校验通过） |
| `--matched-unity` | 与 Unity 块几何对齐后 EntJoy 绝对耗时：2 组件 8.26 µs（105 块）、3 组件 13.77 µs（131 块） |
| `--multi-archetype-filters` | 相对基线：shared 1.24×、changed 0.47×、enabled 0.59×、relationship 1.94× |
| `--relation-churn` | 关系写 vs 普通写：2k 实体 2.54×、8k 2.77×、32k 3.11×、100k 3.51× |

`--struct`、`--struct-ecb`、`--query-snapshot`、`--job-overhead`、`--chunk-layout` 均可用第二个参数覆盖实体数，本次 100 万档即通过该参数得到。

## G. 矩阵与校验模式（2026-11-30 10:25–10:27 同机会话）

所有模式均由 `tools/EcsComparison/bin/Release/net8.0/EcsComparison.exe` 直接运行，日志在 `%TEMP%\ecs-<mode>-<HHmmss>.log`。

### G1. 校验（先确认“测的是对的实现”，再看数字）

| 模式 | 结果 |
|---|---|
| `--verify-traversal-matrix` | `MATRIX_VERIFIED` 21 行：EntJoy/Arch × Query/Chunk × foreach/InlineQuery/IJobEntity.Run/IJobChunk.Run/Archetype.ChunkSpan/CachedQuery.foreach/Chunks，含 Cpp 与 CSharp 两个 backend |
| `--verify-native-filters` | `NATIVE_CHUNK_CACHE passed`（空/建/删/退役/再空）、`NATIVE_FILTERS passed`（entity/chunk、Run/Schedule、关系 + 两个 Enabled 过滤、尾部、重绑、目标回收、依赖） |

### G2. 各 API 的绝对耗时（2 轮中位，µs）

| 模式 | 框架 | API | backend | 1,024 实体 | 100,000 实体（2 组件 / 3 组件） |
|---|---|---|---|---|---|
| `--query-matrix` | EntJoy | `foreach` | CSharp | 5.24 / 6.02 | 44.70 / 52.99 |
| `--chunk-job-matrix` | EntJoy | `IJobChunk.Run` | Cpp | 0.55 / 0.53 | **8.10 / 12.35** |
| `--raw-chunk-matrix` | EntJoy | `Archetype.ChunkSpan` | CSharp | 3.11 / 3.10 | 51.47 / 50.77 |
| `--raw-chunk-matrix` | EntJoy | `Chunks` | CSharp | 3.93 / — | 49.49 / — |
| `--raw-chunk-matrix` | Arch | `CachedQuery.foreach` | CSharp | 3.36 / 3.43 | **26.01 / 47.08** |

（`--query-matrix` 与 `--raw-chunk-matrix` 的单元格为“2 组件 / 3 组件”，`Chunks` 只测 2 组件。）
**同会话配对复测（2026-11-30 16:25，`--ab-pair`，9 轮中位，2 组件）**：

| 配对 | 1,024 实体 | 100,000 实体 |
|---|---|---|
| `query` vs `arch-query` | 0.6 / 0.5 µs = 1.01× | 46.7 / 46.1 µs = 1.01× |
| `chunk` vs `arch-chunk` | 0.4 / 0.3 µs = 1.06× | 30.4 / 28.0 µs = 1.07× |

配对口径下熵值都在 1.01–1.07 倍，上表矩阵口径的数字（尤其 10 万统计 51.47 vs 26.01）只作历史记录，不再作为结论依据。

读法：

- 原生 chunk job（`IJobChunk.Run` + Cpp）是这批里最快的路径：10 万实体 8.10 µs，比托管 `foreach` 的 44.70 µs 快 5.5 倍。**2026-11-30 复核**：这两个数都出自矩阵口径（每臂新建世界，含 Tier-0 与冷页），5.5 倍不可当作稳态比值；同会话配对下 `query` 与 `arch-query` 只有 1.01 倍，chunk 路径也只有 1.06–1.07 倍。
- 手工 `Archetype.ChunkSpan` 在矩阵口径下 10 万实体 51.47 µs、Arch `CachedQuery.foreach` 26.01 µs。**2026-11-30 复核：这个 2 倍差距是测量口径造成的，不是稳态差距。** 同一份代码换成共享探针的成对交错（`--ab-pair chunk arch-chunk 9 0 100000 2`）是 26.2 vs 24.2 µs（1.08×）；矩阵口径每臂新建世界、首轮吃 Tier-0 JIT 与冷页，EntJoy 首轮 32.5 µs、稳态 26.5 µs，Arch 首轮即 24.8 µs。块容量扫描（同一配对）才是真实信号：容量 256 → 1.50×、默认 → 1.08×、4096 → 0.94×。

### G3. 体开销拆分（`--body-bisect`，3 轮中位）

| 入口 | 中位 µs |
|---|---|
| job | 51.00 |
| job-empty-body | 22.00 |
| chunk-job | 27.60 |
| chunk-job-noop | 0.50 |
| chunk | 28.60 |

即：`job` 里约 29 µs 是 kernel 体、22 µs 是遍历与调用开销；`chunk-job` 的空体只有 0.50 µs，体占其 27 µs 的绝大部分。

## H. 完整遍历矩阵与全臂扫描（2026-11-30 10:27–10:30 同机会话）

### H1. `--traversal-matrix`（84 行结果，4 轮中位，100,000 实体）

| 层 | 框架 | API | backend | 2 组件 µs | 3 组件 µs |
|---|---|---|---|---|---|
| Query | EntJoy | `foreach` | CSharp | 53.95 | 62.50 |
| Query | EntJoy | `IJobEntity.Run` | CSharp | 56.97 | 69.33 |
| Query | EntJoy | `IJobEntity.Run` | Cpp | **9.30** | **15.92** |
| Query | Arch | `InlineQuery` | CSharp | 52.96 | 142.98 |
| Chunk | EntJoy | `foreach` | CSharp | 34.23 | 57.69 |
| Chunk | EntJoy | `IJobChunk.Run` | CSharp | 30.52 | 57.29 |
| Chunk | EntJoy | `IJobChunk.Run` | Cpp | **9.06** | **13.55** |
| Chunk | EntJoy | `Archetype.ChunkSpan` | CSharp | 53.31 | 54.97 |
| Chunk | EntJoy | `Chunks` | CSharp | 55.16 | — |
| Chunk | Arch | `foreach` / `CachedQuery.foreach` | CSharp | 30.87 / 35.42 | 55.47 / 57.87 |

日志：`%TEMP%\ecs-traversal-matrix-102748.log`。该模式下每个臂新建世界，读数与 `--ab-pair` 的共享探针不同，两种口径不可互比。

### H2. `--ab` 全臂扫描（100,000 实体，6 轮中位，µs）

| 入口 | 2 组件 | 3 组件 |
|---|---|---|
| arch-query-movenext | 0.2 | 0.3 |
| chunk-movenext | 0.4 | 0.6 |
| query-movenext | 0.6 | 0.8 |
| query-read1 | 26.4 | 26.2 |
| query-inplace | 27.5 | 27.6 |
| chunk | 27.8 | 49.7 |
| arch-chunk | 26.9 | 48.0 |
| chunk-job | 27.2 | 49.6 |
| chunk-copy-body | 41.5 | 41.4 |
| chunk-scalar | 46.7 | 45.8 |
| chunk-foreach-cb | 46.1 | 50.5 |
| query-foreach-cb | 45.0 | 50.8 |
| **query（EntJoy）** | **45.3** | **50.6** |
| **arch-query（Arch）** | **45.7** | **129.3** |
| job | 51.4 | 52.4 |

日志：`%TEMP%\ecs-ab-full-102853.log`。与 B1/B2 结论一致：2 组件持平，3 组件时 Arch 的非 Chunk 路径显著变慢。

## I. 另外两个同源基准：瓦片扇出与 Build 逐趟（2026-11-30 10:33–10:34）

### I1. `tools/SchedTileBench`（瓦片数对单次调度的影响）

- 命令：`SchedTileBench.exe`，`ENTJOY_JOB_WORKERS=15`，6 组成对交错（A/B 顺序每轮反转）
- 日志：`%TEMP%\schedtilebench-103323.log`
- 两臂只差 `innerBatch`：A=`64`（124 瓦片）、B=`0`（框架自动，1 瓦片）

| 臂 | 每 job 中位 | p95 | 瓦片/ job |
|---|---|---|---|
| A（batch=64） | 3,926.6 ns | 4,417.3 ns | 124 |
| B（batch=0） | 911.9 ns | 1,305.2 ns | 1 |

成对中位比值 0.2317（B 更快，6/6 组同向），**每瓦片边际成本 24.5 ns**（成对中位 24.7 ns）。

### I2. `tools/BuildPassBench`（100 万单位的 6 趟 Build，批次扫描）

- 命令：`BuildPassBench.exe`，`ENTJOY_JOB_WORKERS=15 BENCH_N=1000000 BENCH_ROUNDS=3 BENCH_BATCHES=0,64,256`，分布 `cluster`，种子 12345
- 日志：`%TEMP%\buildpassbench-103334.log`
- 3 轮中位，ms：

| innerBatch | shape=game | shape=pass |
|---|---|---|
| 0（框架自动） | 2.3673 | 1.9644 |
| 64 | **1.5970** | **1.5576** |
| 256 | 1.6374 | 1.6157 |

`batch=64` 的逐趟拆分（第 3 轮，合计 1.5418 ms）：zero 0.0408、count 0.4427（15625 瓦片）、prefix_partial 0.0171、host_loop 0.0019、prefix_final 0.1129、place 0.9265（15625 瓦片）。

读法：在这条 100 万单位的 Build 上，**显式 `batch=64` 比框架自动（batch=0）快 32%**（2.3673 → 1.5970 ms）；成本主要在 `place`（0.93 ms）与 `count`（0.44 ms），两者各自都是 15625 瓦片。这两项与 I1 的“每瓦片 24.5 ns”相乘为 0.77 ms，与实测的 1.37 ms 同一量级但不等——说明瓦片成本之外还有 kernel 体内存访问。

## J. Unity 对照（本机 Unity 编辑器 + Burst，2026-11-30 12:00–12:07）

Unity 在本机可用：`C:\Program Files\Unity\Hub\Editor\2022.3.62f3c1`（工程 `tools/EcsComparison/UnityComparison`，`com.unity.entities 1.4.6`，Burst 1.8.28，安全检关闭）。

- 命令：`Unity.exe -batchmode -quit -nographics -projectPath tools/EcsComparison/UnityComparison -executeMethod Comparison.RunMatchedNoBurstSafety -logFile <log>`
- 实体数用环境变量 `UNITY_BENCH_COUNT` 覆盖（本次为 `1000000`），`Measure` 里读数 12 样本 × 8192 次重复取中位
- 日志：`%TEMP%\unity-matched-120028.log`（10 万）、`%TEMP%\unity-matched-1m-120324.log`（100 万）

### J1. 100 万实体

| 侧 | 2 组件 | 3 组件 | 块数 |
|---|---|---|---|
| Unity ECS（Burst，`IJobEntity.Run`） | 834.6 µs | 1,096.9 µs | 7,813 |
| EntJoy（`IForEach` 遍历，`--ab-pair` 15 轮中位） | 536.7 µs | 937.7 µs | 1,042 / 1,303 |

### J2. 10 万实体（同工程同方法，用于验证量级一致）

| 侧 | 2 组件 | 3 组件 | 块数 |
|---|---|---|---|
| Unity ECS（Burst） | 23.9 µs | 32.4 µs | 782 |
| EntJoy（`--matched-unity`） | 8.26 µs | 13.77 µs | 105 / 131 |

### J3. 口径限制（必读）

- **跨进程，非同会话配对**：Unity 走 `Unity.exe -batchmode`（Mono + Burst JIT），EntJoy 走 .NET 8 进程。两者的绝对耗时受各自运行时影响，只能当量级对照，**不得与本文件里的配对比值混用**。
- **块几何不同**：Unity 每块 128 实体（100 万时 7,813 块），EntJoy 每块约 960 实体（1,042 块）。块数差 7.5 倍，遍历骨架的固定开销分摊方式不同。
- 两边都在同一台机器、同一时段测量，均取中位；Unity 侧 `burst_enabled=True`、`safety_checks=False`。

读法：10 万档 EntJoy 领先 2.9×（2 组件）/ 2.4×（3 组件），100 万档收窄到 1.56× / 1.17×——块数放大后 EntJoy 的每块固定开销成为主要成本，与 G 节“`Archetype.ChunkSpan` 随块数放大”的观察一致。

## K. Melee 热点的微基准与调度开销（`tools/HotSpotMicro`，2026-11-30 12:12–12:15）

`tools/HotSpotMicro` 是独立 C++ 微基准（不链接任一栈），数据形状照 Melee 邻居扫描：N=1,000,000 槽位、784×448 哈希格、81 格扫描、`OUTER_CAP=64`。构建：`cmake -S tools/HotSpotMicro -B build -G "Visual Studio 17 2022" -A x64 && cmake --build build --config Release`。

### K1. 注入的边界检查（`HotSpotMicro`）

| 臂 | ms/rep | 候选/单位 |
|---|---|---|
| 带注入检查 | 752.198 | 8.4 |
| 不带检查 | 712.323 | 8.4 |
| 差值 | **+39.875（+5.60%）** | 工作量相同 |

同一检查在更忠实的 kernel（`MeleeFaithful`，137.8 候选/单位、25.3 入选）里：2211.424 vs 2222.779 ms，**−0.51%**，`identical-work=YES`。即该检查的成本取决于 kernel 形态，在忠实形态下可忽略。

### K2. 唤醒成本随等待者数（多 worker 信号）

| 等待者数 | `notify_all` µs/次 |
|---|---|
| 0 | 0.005 |
| 4 | 0.053 |
| 15 | **2.349** |

15 个等待者比 4 个贵 44 倍：唤醒本身与等待线程数近似线性放大。**2026-11-30 复核**：这是 `HotSpotMicro` 对 `std::atomic::notify_all` 的平台原语测量，不是本仓库的唤醒路径——worker 常驻 spin/futex（`JobSystem_Scheduler.cpp:502`），热路径没有 `notify_all`；真实负载里 20 万次提交只广播 222 次（`[JOBWAKEPOLL] skips=200414 wakes=222`）。此条不适用于 EntJoy。

### K3. 调度往返（`DispatchCost`，需把 `NativeDll.dll`、`NativeTranspiled.dll` 放在 exe 旁）

主体是填充 351,233 个 int（1.40 MB），两臂代码相同：

| 臂 | ms/rep | 带宽 |
|---|---|---|
| NOOP（空体，调度地板） | 0.0015 | — |
| DIRECT（提交线程直接执行） | 0.0111 | 127.0 GB/s |
| JOB（经一次 `IJob`） | 0.0132 | 106.5 GB/s |

`JOB − DIRECT = +0.0021 ms`，其中调度往返占 69%（`NOOP = 0.0015 ms`）。结论：小主体下走 JobSystem 的代价主要是往返，不是执行。

### K4. 清零与 count/place 形态

`ZeroCost`（351,233 int = 1,372 KB，warm）：memset 10.5 µs、标量循环 11.3 µs、avx2 12.1 µs、非临时写 42.9 µs；cold（48 MB 抖动）分别为 90.6 / 85.5 / 81.5 µs。
`ZeroCodegen` 同规模 warm：memset 10.40、`rep stosb` 10.60、`rep stosd` 10.50、标量 10.70、avx2 10.90、非临时 39.80 µs。
`CountPlaceShape`（100 万单位）：标量成员+原子 3.619 ms/pass，合并访存+原子 **2.014 ms/pass**，合并访存+无原子 3.588 ms/pass。

读法：清零在这一规模上**任何写法都打不过 memset**（warm 差距 3% 内），非临时写反而慢 4 倍；Melee 的关键不是清零策略，而是 K1 的检查形态与 K2 的唤醒成本。

## L. 完整战场：EntJoy 臂本机实测（Unity 臂缺工程，仅有历史参照）

战场本体在另一工程 `E:\GODOT\Project\ComputeShaderBattleSimulation`（Godot 4.7 mono，引用本仓库的 `EntJoy.*` 工程），场景 `res://CPUBattle/Scenes/CPUBattleEcs.tscn`，1,000,000 单位。

- 命令：`Godot_v4.7-stable_mono_win64_console.exe --path <战场工程> --resolution 1280x720 res://CPUBattle/Scenes/CPUBattleEcs.tscn`
- 无人值守钩子：`CPUBATTLE_AUTODEPLOY=5`、`CPUBATTLE_AUTOEXIT=170`（场景默认 `BattleEnabled=false`，靠钩子自动布阵并退出）
- 执行配置：`JobWorkerCount=15`，内核臂 `C++`（`CPUBATTLE_CS_KERNEL` 未设），渲染 RD + GDExtension 桥
- 日志：`%TEMP%\cpubattleecs-run2-123354.log`（162 个窗口，其中 159 个有步进）；读取时间 2026-11-30 12:37
- 统计口径：窗口步均（每窗口 8–9 步）取中位，单位 ms/步

| 分段 | 中位 ms/步 | 占比 |
|---|---|---|
| Melee | 84.44 | 73.3% |
| Flow | 20.42 | 17.7% |
| Build | 3.05 | 2.6% |
| Integrate | 2.80 | 2.4% |
| MarkDead | 0.84 | 0.7% |
| **总计** | **115.27** | 100% |

范围：总步 50.99–140.07 ms（早段存活单位少，故下限偏低）。另一次 90 秒短跑的三个窗口为 121.68 / 123.68 / 121.70 ms，与长跑中位同量级。

### L1. Unity 侧

磁盘上没有 Unity 战场工程（全盘只有一个与本战场无关的 `E:\UnityProject\UnityLearningTang`），因此**本次没有 Unity 的战场数字**。可引用的只有历史会话值：`docs/gridsearch/06-Unity-Burst对比实测.md` 记录 2026-09-27 同会话 6 对相位对齐的 Unity 125.05 ms/步、EntJoy 123.72 ms/步（B/A=1.011）。该值属历史记录，**不与本节的 115.27 相减或相除**。

### L2. 复跑前提

战场工程编译前要先修掉它对已删除 `ImplicitBatch` API 的引用：`CPUBattle/Scripts/CPUBattleNativeProbeChunk.cs` 的 NP-4g 探针里，③ 隐式批臂（`NativeJobScheduler.SetImplicitBatchEnabled` / `EndFrame` / `ImplicitBatch.SetEnabled`）已随本仓库删除该功能而移除，探针保留 ①逐 job、②Schedule×N+Complete×N、④显式批三臂。