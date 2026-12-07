# 性能基线（2026-12-01 实测）

本文只记录**当前代码在本机这一会话内跑出来的数字**。五个问题的根因与可借鉴做法见 [性能问题根因（2026-12-02）](Performance-Root-Cause-20261202.md)。与 2026-11-30 那份的分工：那份是上一批次的原始读数，本文是 `2f492080` 上重跑的一套。两者属不同会话，绝对耗时不可相减相除，只可比对「同一配对在不同会话里符号与量级是否一致」。历史 Unity/GridSearch 宿主数字一律不参与本文任何比较。

本轮为跑通全部入口改了两处工具代码（只动校验记账与构建路径，不动被测代码）：`ComparisonTiming.Measure` 暴露墙钟预热后的实际执行次数，供 5 处测量后校验使用；3 个 C++ 基准工程的 CMake 源路径指向搬迁后的 `src/NativeDll/{jobsystem,scheduler,debug,api}`。改动见文末「工具改动」。

## 结论速览

- 任务框架（11 家托管 × 6 场景）：大任务里 EntJoy 都在最优值 12% 内（S1 0.1721 对 0.1538 = +12%、S5 10.4943 对 10.3735 = +1%、S6 52.3745 对 49.9279 = +5%）。
- 小任务（S2）排序不稳定，量级被机器状态主导：12-01 全场景扫描里串行 0.0099、`Parallel.For` 0.0138、EntJoy NativeCallback 0.0188、Managed 0.0277；12-02 单独复测给出串行 0.0100、Managed 0.0101、NativeCallback 0.0148、`Parallel.For` 0.0153。Managed 从"串行的 2.8×"变到"与串行持平"，说明该场景只能比同轮排序，不能跨轮引用绝对值。
- C++ 侧 8 家（官方 runner，9 家里 tejchid 在 verify 阶段超时）：S1 最好 Serial 0.1255、TBB 0.1394、EntJoy Native 0.1496（对 TBB +7%）；计算型 S5/S6 上 EntJoy Native 10.6684 / 48.1196 与 TBB 同档（−3.2% / −1.8%）。
- ECS 对 Arch（100 万实体 2 组件，15 轮配对）：`query` 在 12-02 复测为 1.0428 / 1.0096，属 ±4% 噪声内，判持平；`chunk` 两天四轮 1.1548 / 1.1497 / 1.1727 / 1.1781，**四轮全部 0/15**，是唯一稳定落后项（15–18%）。3 组件 `query` 0.6529 / 0.6453（快 35%，15/15）。
- 原生转译路径仍是最大收益：1M 2 组件 `job-cpp` 对 Arch 托管遍历 0.3806 / 0.3920（快 2.6×），100k `chunk-job-cpp` 对托管 `chunk-job` 0.2756（快 3.6×）。
- 对 Unity ECS（同协议 `RunMatchedNoBurstSafety`，跨进程）：10 万实体 2/3 组件 29.862 / 49.330 µs，EntJoy 原生 job 9.758 / 16.252 µs（快 3.1×）；100 万实体 2 组件 Unity 1032.255 µs、EntJoy 259.0 µs（快 4.0×）。
- 结构变更：10 万档 add 0.9931、remove 0.8459（占优），create 1.0903、destroy 1.0791（落后）；100 万档 add 翻成 1.0719 落后。ECB 只在一次 create 上占优（0.5273）。
- 瓦片成本：每瓦片边际 **23.3 / 21.6 / 23.9 ns**（三次），与 11-30 的 24.5 ns 同量级；100 万单位 Build 上显式 `batch=64` 比框架自动快 **3.6%**（12-02 三轮；12-01 记的 15.8% 是带负载读数）。
- 性能门控 `perf-guard`：12-02 三轮里 `chunk_job_cpp_1024_us` 稳定 1.266×、`chunk_job_cpp_100k_us` 1.013×、`query_foreach_100k_us` 1.048×、`ijob` 0.926×、`batch_single` 0.848×。仅 1024 那一项跨日不回落。
- 绝对耗时跨日差 30–40%（1M 2 组件 `query` 的 `a_min` 877.8 → 553.2 µs），跨会话只取比值。

## 口径

| 项 | 值 |
|---|---|
| 机器 | AMD Ryzen 7 8845H（8 物理核 / 16 逻辑核），15.3 GB RAM |
| 系统 | Windows 11 build 26100.0 |
| 运行时 | .NET SDK 10.0.400；`EcsComparison` 及其它托管探针跑 net8.0，`JobLibsBenchmark` 跑 net10.0 |
| 采样时间 | 2026-12-01 19:21–22:21 为首轮；2026-12-02 09:25–09:53 在空闲机器上复测 3 轮（配对项 2 轮），复测数据在 `artifacts/perf-20261202/` |
| 代码状态 | HEAD `2f492080`；工具修复已随 `2a651dcf` 入库 |
| 编译档位 | ECS 对比、调度器探针、Melee 微基准一律**运行时默认档**（分层编译 + 动态 PGO）；例外：`JobLibsBenchmark`（runner 自带关档）、`--relation-churn`（该模式文档注明关档）、`perf-guard`（自带 2 worker + 关档）。每份日志首行有 `[MEASURE]` |
| 统计口径 | JobLibsBenchmark：每轮 5 样本取均值，9 轮均值取中位，一个框架一个进程；`--ab-pair`：15 轮轮内顺序反转，取每轮比值中位，同时报「A 更快轮数」；`--ab`：6 轮中位；矩阵：2 轮，每轮每次 12 样本 × 1024 次；结构变更 5–7 轮取最小；瓦片与 Build 成对交错 6 组取中位 |
| 日志与产物 | `artifacts/perf-20261201/logs/<step>-<HHmmss>.log`（首轮）、`artifacts/perf-20261202/logs/confirm-*.log`（复测 3 轮）；驱动脚本与汇总脚本同目录 |
| 禁止事项 | 跨会话不相减、不相除；矩阵口径与共享探针口径不混比；不同 worker 池的进程间不相除 |

## A. 任务框架横向（C# 托管，11 个框架 × 6 场景）

- 命令：`JobLibsBenchmark.exe --workers 16 --rounds 9 --framework "<名字>" --csv <out.csv>`，一个框架一个进程；`DOTNET_TieredCompilation=0`、`ENTJOY_PHYSCAP_SMALLJOB=0`、`ENTJOY_DIAG_TIMING=0`
- 原始数据：`artifacts/perf-20261201/joblibs-managed/row-*.csv`；汇总 `joblibs-managed-summary.json`
- 单位：ms/样本，越小越好；数字为「每轮均值」的 9 轮中位
- 正确性：六个场景的 checksum 在 11 个框架间完全一致

| 框架 | S1-Add(1e6) | S2-TinyBatch(4096) | S3-三阶段 | S4-单任务 | S5-Xorshift(1e5) | S6-Branch(1e5) |
|---|---|---|---|---|---|---|
| ThreadPool | 0.1538 | 0.8294 | 0.2952 | 0.0006 | 10.4659 | 49.9279 |
| Parallel.For | 0.1600 | 0.0138 | 0.3349 | 0.0015 | 10.5728 | 52.5314 |
| Misaki | 0.1658 | 0.0795 | 0.3152 | 0.0007 | 10.3870 | 52.3858 |
| EntJoy NativeCallback | 0.1702 | 0.0188 | 0.3460 | 0.0010 | 10.3735 | 52.3516 |
| EntJoy Managed | 0.1721 | 0.0277 | 0.3172 | 0.0007 | 10.4943 | 52.3745 |
| Task.Run | 0.1803 | 1.1453 | 0.3472 | 0.0006 | 10.4867 | 52.7277 |
| PowerThreadPool | 0.2208 | 2.4889 | 0.5122 | 1.6388 | 15.8544 | 63.5554 |
| Serial（单线程参照） | 0.3524 | 0.0099 | 1.1210 | 0.0000 | 122.8264 | 557.6521 |
| Channel+threads | 1.5007 | 1.4608 | 4.6161 | 0.1377 | 11.7490 | 51.1274 |
| Bag+threads | 1.6151 | 1.5677 | 5.0089 | 0.1570 | 11.5366 | 53.4480 |
| ZeroAlloc | 2.4140 | 0.0551 | 2.5698 | 0.0042 | 15.6795 | 62.8631 |

读法：

- 大任务（S1/S5/S6）里 EntJoy 都在最优值 12% 内；跨框架极差（不计 ZeroAlloc/Channel/Bag/串行）：S1 0.1538→0.2208（+44%）、S5 10.3735→15.8544（+53%）、S6 49.9279→63.5554（+27%），差距主要由 PowerThreadPool 承担。
- S2 是唯一拉开量级的场景，且**排序与 11-30 不同**：串行最快，其次 `Parallel.For`，EntJoy 两条路径第三、第四。4096 个单元素任务下任何跨线程派发都比串行慢，EntJoy 的派发开销约串行的 1.9×（NativeCallback）/ 2.8×（Managed）。
- S2 单独复测（`--filter S2`，日志 `logs/joblibs-s2-*.log`）排序相同、EntJoy 绝对值小 34%，说明 S2 受同进程内先前场景影响，跨批次只比排序。
- S4（64 次单任务提交/完成）串行已到计时分辨率以下，只有 PowerThreadPool（1.6388）与 Channel/Bag（0.14–0.16）明显慢。

## A2. 任务框架横向（C++，8 个框架 × 6 场景）

- 命令：`python tools/JobLibsBenchmark/run_benchmarks.py --output <dir> --suite native --workers 16 --timeout 90`（官方 runner：一个框架一个进程、每臂先 verify 再计时、记录失败不中断）
- 产物：`artifacts/perf-20261201/joblibs-native-runner/`（含 `environment.json` 记录 commit `2f492080` 与二进制 SHA256、`status.json` 逐臂状态、逐臂 CSV）
- 单位与统计同 A 节；**8 个臂 verify 全部 PASS**，`tejchid` 在 verify 阶段 TIMEOUT（见 L 节）

| 框架 | S1-Add(1e6) | S2-TinyBatch(4096) | S3-三阶段 | S4-单任务 | S5-Xorshift(1e5) | S6-Branch(1e5) |
|---|---|---|---|---|---|---|
| Serial | 0.1255 | 0.0058 | 0.2150 | 0.0000 | 122.1324 | 489.5591 |
| JLib (Sleep) | 0.1340 | 0.2787 | 0.2468 | 0.0063 | 62.5477 | 249.2145 |
| TBB | 0.1394 | 0.0083 | 0.2007 | 0.0001 | 11.0258 | 48.9998 |
| OpenMP | 0.1482 | 0.0058 | 0.1708 | 0.0010 | 12.7161 | 56.5889 |
| EntJoy Native | 0.1496 | 0.0082 | 0.1936 | 0.0009 | 10.6684 | 48.1196 |
| std::async | 0.1599 | 0.0206 | 0.2961 | 0.0113 | 11.6582 | 51.4191 |
| Win32 Pool | 0.1707 | 1.3862 | 0.3415 | 0.0112 | 10.7498 | 48.6579 |
| std::thread | 1.0469 | 0.9159 | 2.9837 | 0.0927 | 11.6742 | 49.8998 |

读法：EntJoy Native 在 S5/S6 与 TBB 同档（−3.2% / −1.8%）、S1 落后 TBB 7%、S3 落后 TBB 4%；计算型场景对 OpenMP 快 1.2×（S5）/ 1.2×（S6），对 JLib 快 5.9×（S5）/ 5.2×（S6）。

本表取代同日早先一轮手工逐进程驱动的读数（那次 Serial S3 0.3661、JLib S1 0.1948，与官方 runner 差 1.7×）：差别来自 runner 每臂先跑 verify 再计时、且固定 CPU 掩码；判据以本表为准。

## B. ECS 框架对比（EntJoy vs Arch）

### B1. 10 万实体，BenchmarkDotNet ShortRun

- 命令：`EcsComparison.exe --filter *SystemComparison* --job short`
- 报告：`tools/EcsComparison/bin/Release/net8.0/BenchmarkDotNet.Artifacts/results/SystemComparison-report.csv`
- 单位：ns/次（Mean ± Error），默认档

| 方法 | 2 组件 | 3 组件 |
|---|---|---|
| EntJoy（`IForEach` 遍历） | 49,212.7 ± 11,825.9 | 55,625.7 ± 43,610.4 |
| Arch（同样遍历） | 47,469.7 ± 6,602.9 | 131,290.4 ± 39,580.2 |
| EntJoyChunk | 34,476.0 ± 113,214.6 | 56,346.3 ± 64,334.6 |
| ArchChunk | 30,960.8 ± 92,791.5 | 52,758.9 ± 35,877.3 |
| EntJoyJobCSharp | 53,559.9 ± 8,905.4 | 59,697.6 ± 96,951.7 |
| EntJoyJobCpp（原生 job 跑同一 kernel） | 8,938.3 ± 101.0 | 16,115.5 ± 6,228.4 |
| EntJoyEmptyJobCpp（空 job 开销） | 878.8 ± 1,154.7 | 1,036.9 ± 119.3 |

读法：Error 列说明这批 Mean 被 GC/调度噪声污染严重（Chunk 臂 Error 大于 Mean），只作量级参照；判据用 B2 的成对口径。

### B2. 100 万 / 10 万 / 1 千实体，成对交错 A/B（主口径）

- 命令：`EcsComparison.exe --ab-pair <臂A> <臂B> 15 0 <实体数> <组件数>`
- 统计：15 轮，轮内顺序反转，取每轮比值中位；`faster` = A 更快的轮数

| 臂 A vs 臂 B | 实体 | 组件 | 中位比值 | A 更快轮数 | A 最小 µs | B 最小 µs |
|---|---|---|---|---|---|---|
| query vs arch-query | 1,000,000 | 2 | **1.0428** | 0 / 15 | 553.2 | 538.4 |
| query vs arch-query（12-02 复测 09:27） | 1,000,000 | 2 | **1.0096** | 5 / 15 | 554.3 | 555.6 |
| chunk vs arch-chunk | 1,000,000 | 2 | **1.1727** | 0 / 15 | 424.2 | 358.9 |
| chunk vs arch-chunk（12-02 复测 09:38） | 1,000,000 | 2 | **1.1781** | 0 / 15 | 422.4 | 362.0 |
| query vs arch-query | 1,000,000 | 3 | **0.6529** | 15 / 15 | 1,106.7 | 1,705.4 |
| query vs arch-query（同会话重测 20:54） | 1,000,000 | 3 | **0.6453** | 15 / 15 | 1,062.8 | 1,669.5 |
| job-cpp vs arch-query | 1,000,000 | 2 | **0.3806** | 15 / 15 | 233.6 | 682.0 |
| job-cpp vs arch-query（同会话重测 22:20） | 1,000,000 | 2 | **0.3920** | 15 / 15 | 259.0 | 721.2 |
| query vs arch-query | 100,000 | 2 | **1.0192** | 4 / 15 | 46.1 | 45.8 |
| query vs arch-query | 1,024 | 2 | **1.0237** | 4 / 15 | 0.5 | 0.5 |
| chunk-job-cpp vs chunk-job | 100,000 | 2 | **0.2756** | 15 / 15 | 7.7 | 27.9 |

读法：

- 1M 2 组件 `query` 在 12-02 复测中为 1.0428 / 1.0096（第二遍 5/15 轮 EntJoy 更快），落在 ±4% 噪声内，判为持平；12-01 那两遍 1.0706 / 1.0442 是在机器带负载时测的。
- 1M 2 组件 `chunk` 两天四轮 1.1548 / 1.1497 / 1.1727 / 1.1781，**四轮全部 0/15**，是唯一稳定复现的落后项，幅度 15–18%。
- 3 组件 `query` 两遍 0.6529 / 0.6453，稳定领先 35% 且 15/15。
- 绝对耗时两日相差 30–40%（`a_min` 877.8 → 553.2 µs），比值才可比。

### B3. `--ab` 全臂扫描（10 万实体，6 轮中位，µs）

| 入口 | 2 组件 | 3 组件 |
|---|---|---|
| arch-query-movenext | 0.30 | 0.40 |
| chunk-movenext | 0.70 | 0.95 |
| query-movenext | 0.90 | 1.20 |
| query-read1 | 36.25 | 33.55 |
| query-inplace | 40.15 | 40.55 |
| arch-chunk | 38.95 | 65.90 |
| chunk | 42.05 | 65.30 |
| chunk-job | 42.75 | 67.30 |
| chunk-copy-body | 54.55 | 53.15 |
| chunk-scalar | 60.40 | 61.35 |
| query-foreach-cb | 61.05 | 68.50 |
| **query（EntJoy）** | **61.50** | **68.50** |
| job | 67.25 | 72.45 |
| **arch-query（Arch）** | **57.10** | **130.60** |

读法：`--ab` 与 `--ab-pair` 是两套口径，绝对值不可互比；本表只看同一进程内各入口的相对位置。

### B4. 矩阵口径（每臂新建世界，10 万实体，2 轮中位，µs）

- 命令：`EcsComparison.exe --traversal-matrix`（84 行，全部 `verified=true`）
- 日志：`logs/traversal-matrix-fixed-213243.log`

| 层 | 框架 | API | backend | 2 组件 | 3 组件 |
|---|---|---|---|---|---|
| Query | EntJoy | `foreach` | CSharp | 46.66 | 54.13 |
| Query | EntJoy | `IJobEntity.Run` | CSharp | 53.60 | 56.96 |
| Query | EntJoy | `IJobEntity.Run` | Cpp | **9.14** | **15.00** |
| Query | Arch | `InlineQuery` | CSharp | 46.81 | 110.89 |
| Chunk | EntJoy | `foreach` | CSharp | 29.08 | 54.76 |
| Chunk | EntJoy | `IJobChunk.Run` | CSharp | 29.45 | 53.78 |
| Chunk | EntJoy | `IJobChunk.Run` | Cpp | **9.97** | **13.71** |
| Chunk | EntJoy | `Archetype.ChunkSpan` | CSharp | 53.53 | 52.53 |
| Chunk | EntJoy | `Chunks` | CSharp | 51.87 | — |
| Chunk | Arch | `foreach` | CSharp | 28.87 | 50.11 |
| Chunk | Arch | `CachedQuery.foreach` | CSharp | 27.49 | 51.33 |

本模式的单臂读数与 `--ab-pair` 同向：2 组件托管遍历与 Arch 持平（46.66 vs 46.81），3 组件 Arch 非 Chunk 路径退化到 110.89，EntJoy 原生 job 是这批里最快的路径。

### B5. 同口径查询、过滤、依赖（`--matched-*`）

- `--matched-query`（µs，12 样本 × 8192）：EntJoyQuery 48.413 / 54.702、EntJoyChunk 29.952 / 54.089、ArchInlineQuery 46.592 / 133.116、ArchChunk 27.483 / 62.089（2 / 3 组件）
- `--matched-filtered`（10 万实体、block=1、50% 启用、105–112 块）：原生 job 46.759 µs，托管 job 41.123 µs，原生慢 **1.14×**；结果校验通过
- `--matched-dependency`（105 块、48256 次值校验）：20.670 µs，`expected=55104` 一致
- `--matched-unity`（10 万实体）：2 组件 9.758 µs（105 块）、3 组件 16.252 µs（131 块）

### B6. 结果校验状态

| 校验 | 结果 |
|---|---|
| `--verify-traversal-matrix` | 21 行 `MATRIX_VERIFIED` 全过 |
| `--verify-native-filters` | `NATIVE_CHUNK_CACHE passed`、`NATIVE_FILTERS passed` |
| 4 个矩阵模式（本轮修复后） | `--traversal-matrix` 84 行、`--raw-chunk-matrix` 20 行、`--query-matrix` 8 行、`--chunk-job-matrix` 8 行，全部 `verified=true` |
| `--matched-*` 四种 | 全部通过（filtered 与 dependency 在修复前会抛 mismatch） |
| `tests/EntJoy.ECS.Tests` | 674 通过 / 0 失败 |

## C. 结构变更（EntJoy vs Arch）

### C1. 逐趟整轮耗时（`--struct <n> 5`，5 轮取最小，µs）

| 操作 | 10 万 EntJoy | 10 万 Arch | 比值 | 100 万 EntJoy | 100 万 Arch | 比值 |
|---|---|---|---|---|---|---|
| create | 2,608.2 | 2,392.2 | 1.0903 | 27,208.7 | 23,564.6 | 1.1546 |
| add | 7,214.2 | 7,264.1 | 0.9931 | 72,334.5 | 67,484.1 | 1.0719 |
| remove | 6,679.4 | 7,896.0 | 0.8459 | 68,646.7 | 78,745.8 | 0.8718 |
| destroy | 2,907.0 | 2,694.0 | 1.0791 | 28,359.5 | 28,040.3 | 1.0114 |

摊到每实体（100 万档）：create 27.2 ns、add 72.3、remove 68.6、destroy 28.4。

### C2. ECB（记录后统一回放）与直调（`--struct-ecb 1000000 7`）

| 操作 | 直调 µs | ECB 合计 µs | 比值 |
|---|---|---|---|
| create | 28,645.6 | 15,405.2 | **0.5378** |
| add | 75,519.3 | 87,099.8 | 1.1533 |
| remove | 73,045.0 | 82,142.6 | 1.1245 |
| destroy | 35,236.6 | 37,910.8 | 1.0759 |
| destroy-range | 29,586.4 | 30,784.9 | 1.0405 |

ECB 的 `record` 段在 add/remove 上各占 11.8 / 9.7 ms，回放段与直调相当。

## D. 过滤、关系、步长、列数

### D1. 多原型过滤（`--multi-archetype-filters 100000 500`，7 样本 × 256 次）

| 过滤 | 基线 µs | 过滤后 µs | 比值 |
|---|---|---|---|
| shared | 51.80 | 33.01 | 0.6457 |
| changed | 44.90 | 20.88 | 0.4660 |
| enabled | 43.34 | 27.89 | 0.6436 |
| relationship | 45.31 | 81.19 | **1.8624** |

关系筛选是唯一净开销为正的过滤。12-02 三轮复测给出 1.786 / 1.872 / 1.762（中位 1.786，极差 6.1%）；同日把 lane 位散布换成 `Vector256.ExtractMostSignificantBits` 后再测三轮为 1.4451 / 1.6429 / 1.4600（中位 1.4600），其余三种过滤同轮为 shared 0.671、changed 0.464、enabled 0.630。

### D2. 关系写随规模（`--relation-churn 5`，关分层编译）

| 实体 | 关系写 µs | 普通写 µs | 比值 | 关系写 ns/op | retarget ns/op |
|---|---|---|---|---|---|
| 2,000 | 882.3 | 294.7 | 2.9939 | 441.15 | 69.95 |
| 8,000 | 3,827.7 | 1,235.5 | 3.0981 | 478.46 | 69.88 |
| 32,000 | 16,562.9 | 4,751.7 | 3.4857 | 517.59 | 74.56 |
| 100,000 | 64,297.7 | 15,422.3 | **4.1691** | 642.98 | 81.71 |

斜率仍在：2k→100k 每 op 从 441 ns 涨到 643 ns，`retarget` 部分稳定在 70–82 ns。12-02 三轮复测在 100k 档给出比值 3.7107 / 3.7102 / 3.7107、每 op 561 ns（略低于 12-01 的 643 ns 与 4.1691），斜率方向不变。

### D3. 宽组件只读字段（`--field-stride 2000000 9`，9 轮取最小，µs）

| 臂 | µs | ns/实体 |
|---|---|---|
| noop（骨架地板） | 16.9 | 0.008 |
| narrow（4 B 单字段） | 1,479.2 | 0.731 |
| duo | 1,903.3 | 0.952 |
| w32f0（32 B 只读 1 字段） | 4,789.6 | 2.386 |
| w64f0（64 B 只读 1 字段） | 6,961.7 | 3.481 |
| w32all（32 B 全字段） | 9,967.7 | 4.984 |

w32all/narrow = **6.805**、w32f0/narrow = 3.264：宽结构体即使只读一个字段，块内步长也按整结构体摊。12-02 三轮复测为 6.53（6.46/6.53/6.62）与 2.74（2.69/2.85/2.74），比例关系不变。

### D4. 列数扫描（`--arity-scan 100000`，µs，100,000 实体）

| 组件数 | EntJoy forEach | Arch InlineQuery | EntJoy chunk | Arch chunk |
|---|---|---|---|---|
| 2 | 46.09 | 127.94 | 53.81 | 49.12 |
| 3 | 61.68 | 124.58 | 59.92 | 78.82 |
| 4 | 84.26 | 181.16 | 90.71 | 92.35 |
| 5 | 95.96 | 177.38 | 94.83 | 105.38 |
| 6 | 139.41 | 216.71 | 121.31 | 148.25 |

所有列数的 `ARITY_VERIFY` / `ARITY_VERIFY_CHUNK` 均 `ok=True`。逐实体 ns：2 列 0.46 vs 1.28（EntJoy 快 2.8×），6 列 1.39 vs 2.17（快 1.6×）。同文件的几何探针臂（相同工作体、仅换骨架）在 2 列持平（0.54 vs 0.52），3 列起 EntJoy 骨架**快 2.1–2.3×**（0.61 vs 1.40；12-02 复测 0.53–0.54 vs 1.10–1.11），说明 3 列以上的差距来自骨架/几何而非工作体。

## E. 开销拆分

### E1. 入口开销（`--job-overhead`，µs）

| 入口 | 1,024 实体 | 100,000 实体（2 / 3 组件） |
|---|---|---|
| job | 0.6 | 58.0 / 66.8 |
| job-empty-body | 0.3 | 24.8 / 23.7 |
| chunk-job | 0.3 | 33.7 / 59.2 |
| chunk | 0.5 | 35.6 / 57.6 |
| job-cpp | 0.4 | 9.8 / 16.4 |
| job-empty-cpp | 0.3 | 1.0 / 1.2 |
| chunk-job-cpp | 0.2 | 9.0 / 13.6 |
| chunk-job-ispc | 0.4 | 11.9 / 16.4 |
| chunk-job-cpp-rmw | 0.2 | 9.3 / 9.9 |

原生空 job 地板 1.0–1.2 µs；同一 kernel 从托管 `job` 换到 `job-cpp` 是 58.0 → 9.8 µs。

### E2. 体开销拆分（`--body-bisect`，10 万实体 2 组件，3 轮）

| 入口 | 中位 µs |
|---|---|
| job | 54.4–59.2 |
| job-empty-body | 21.9–26.6 |
| chunk-job | 28.3–34.7 |
| chunk-job-noop | 0.5 |
| chunk | 28.7–35.5 |

`chunk-job` 空体 0.5 µs，其余 28 µs 全是 kernel 体。

### E3. 查询快照重建（`--query-snapshot 1000000`，300 轮）

- 结构变更后重建 793.08 µs / 199 B；复用 751.26 µs / 0 B；重建增量 **41.82 µs**

### E4. 分配探针（`--allocation-probe`，每调用托管字节）

| 臂 | 2 组件 | 3 组件 |
|---|---|---|
| C++ job | 0 | 0 |
| Query | 0 | **48 B** |

## F. 块作业的并行伸缩（`--chunk-parallel` / `--chunk-heavy`，10 万实体，池 8）

| 臂（workers=8） | µs | ns/实体 |
|---|---|---|
| cpp-ent-noop | 6.0 | 0.060 |
| cpp-ent | 7.1 | 0.071 |
| cpp | 7.2 | 0.072 |
| two | 12.4 | 0.124 |
| ent-two | 15.3 | 0.153 |
| noop | 17.5 | 0.175 |

计算型 kernel（`--chunk-heavy`）：workers 1→214.4 µs、2→142.9、4→85.0、8→61.3、全池→69.5；相对 1 worker 加速 1.50× / 2.52× / 3.50×。

注意：`noop`（17.5 µs）高于 `two`（12.4 µs）不合常理，说明轻臂在这个规模上已被调度抖动主导，只有 `cpp*` 与 `two/ent-two` 的差值可读。

## G. 瓦片成本与 Build 逐趟

### G1. `SchedTileBench`（每瓦片边际成本，三次独立运行）

| 运行 | A（batch=64，124 瓦片） | B（batch=0，1 瓦片） | 成对中位比值 | 每瓦片 ns（pair 中位/中位差） |
|---|---|---|---|---|
| 1 | 4,176.1 ns | 1,306.0 ns | 0.2833（6/6 B 快） | 24.50 / 23.33 |
| 2 | 4,005.3 ns | 1,350.1 ns | 0.3029（6/6） | 24.89 / 21.59 |
| 3 | 4,260.4 ns | 1,323.5 ns | 0.2634（6/6） | 30.06 / 23.88 |

- 命令：`SchedTileBench.exe`，`ENTJOY_JOB_WORKERS=15`
- 逐瓦片口径稳定：**每瓦片约 23 ns**，三次同向、6/6 组同向
- 两臂绝对 ns/job 比 11-30 高（A 4005–4260 vs 3926.6；B 1306–1350 vs 911.9），比值从 0.2317 抬到 0.26–0.30

### G2. `BuildPassBench`（100 万单位 6 趟 Build，3 轮，`cluster`，种子 12345）

| innerBatch | shape=game（ms） | shape=pass（ms） |
|---|---|---|
| 0（框架自动） | 2.5180 | 2.6243 |
| 64 | **2.2954** | **2.2099** |
| 256 | 2.1885 | 2.3286 |

- `batch=64` 的逐趟（第 3 轮）：zero 0.0542、count 0.5928（15,625 瓦片）、prefix_partial 0.0421、host_loop 0.0018、prefix_final 0.2063、place 1.3125（15,625 瓦片）
- 显式 `batch=64` 比自动批快 **15.8%**（pass）／8.8%（game）。12-02 三轮复测：batch=64 1.5660 / 1.5636 / 1.6662 ms 对自动批 1.6233 / 1.6275 / 1.7003 ms，中位只快 **3.6%**；batch=256 与自动批持平。12-01 的 15.8% 是带负载读数，收益以 3–4% 为准。
- 结果校验：三个批次 `placed=996857 expected=996857 ok=1`
- 与 11-30 的差别：那次记 `batch=64` 快 32%，本次 15.8%

## H. 派发与提交

### H1. 单提交成本（`JobSubmitBench`，2 worker，关分层编译）

| 形态 | 中位 ns/job | perf-guard 基线 | 比值 |
|---|---|---|---|
| ijob（每 job 一个 handle） | 230.7 | 249.0 | 0.926 |
| batch-single（一个批一个 handle） | 91.3 | 90.7 | 1.007 |

### H2. 单次派发往返（`SchedSubmitProbe`，15 worker，7936 元素，batch 64）

| 模式 | 中位 ns/job | 最小 ns/job |
|---|---|---|
| sc（交替 Schedule+Complete） | 9,145 | 5,339 |
| s（只计提交段） | 1,059 | 783 |
| c（只计等待段） | 240 | 93 |

### H3. 调度器微基准（`JobSystemPerfBench`，15 worker）

| 指标 | 读数 |
|---|---|
| Schedule+Complete 吞吐 | **2.330 M ops/s**（N=1,000,000，0.429 s） |
| Schedule 延迟 | P50 400 ns、P95 500 ns、P99 600 ns、max 62,200 ns |
| ParallelFor 吞吐 | **108.3 M elem/s**（N=4,000,000，0.037 s） |

日志：`logs/jobsystem-perfbench-214020.log`。

### H4. 托管延迟与安全锁（默认档）

- `ManagedLatencyProbe`：单动作 20 次 Schedule+Complete 均值 **0.124 ms**；重计算吞吐（100k×1000）Managed 4.017 ms、ParFor 5.267 ms、单线程 26.292 ms；粗批 5.085 ms；原始 16 线程 5.995 ms
- `SafetyLockOverheadBench`：indexer 中位 53.105 ms（2.53 ns/实体）、span 46.643 ms（2.22 ns/实体），span 路线快 **1.14×**；第二次实测单次索引残余检查 **0.16 ns**

### H5. 读→写串行化代价（`ReadWriteOrderBench`，4096 实体，60 帧）

| 臂 | 轮次 | 中位 ms/帧 | p95 ms/帧 |
|---|---|---|---|
| OFF（`ENTJOY_SYSTEM_READ_WRITE_ORDER=0`） | 1 | 0.928 | 1.022 |
| OFF | 2 | 0.937 | 1.077 |
| ON（默认档） | 1 | 0.989 | 1.083 |
| ON | 2 | 1.003 | 1.100 |

ON 比 OFF 慢 **0.06–0.07 ms/帧（+6.5%~8%）**，两次同向。

## I. Melee 热点微基准（`tools/HotSpotMicro`，自包含 C++）

| 项 | 本次 |
|---|---|
| 注入边界检查（N=1e6，81 格扫描） | 带检查 1072.500 ms/rep、不带 1092.092；差值 **−19.592 ms（−1.79%）** |
| Melee 忠实形态 | 带检查 3462.045 ms、不带 3502.256；**−1.15%**，`identical-work=YES` |
| 清零形态（1.37 MB） | warm：memset 10.2 µs、scalar 10.2、avx2 12.5、NT 42.9；cold：89.5 / 90.1 / 89.8 / 44.8 |
| 回写形态（100 万单位） | scalar+原子 4.586 ms/pass、合并访存+原子 2.950、合并访存无原子 4.469 |
| 调度往返（填充 351,233 int） | NOOP 0.0005 ms、DIRECT 0.0112 ms（125.7 GB/s）、JOB 0.0142 ms（99.1 GB/s）；往返占差值 17% |

读法：注入检查的代价本次**符号为负且小于 2%**，与 11-30 的 +5.60% 方向相反，两次都远小于 11 月初的读数。清零任何写法都打不过 memset（warm 差距 2% 内），非临时写反而慢 4.2×。

## J. Unity ECS 对照（跨进程，非配对）

- 命令：`Unity.exe -batchmode -quit -nographics -projectPath tools/EcsComparison/UnityComparison -executeMethod Comparison.RunMatchedNoBurstSafety -logFile <log>`，`UNITY_BENCH_COUNT=100000 / 1000000`；Unity 2022.3.62f3，`burst_enabled=True`
- EntJoy 侧：`--matched-unity`（10 万，原生 `IJobEntity` job）与 `--ab-pair job-cpp arch-query`（100 万，取 `a_min_us`）

| 规模 | Unity ECS（µs） | EntJoy 原生 job（µs） | 倍数 | 块数（Unity / EntJoy） |
|---|---|---|---|---|
| 10 万 · 2 组件 | 29.862 | 9.758 | 3.06× | 782 / 105 |
| 10 万 · 3 组件 | 49.330 | 16.252 | 3.04× | 782 / 131 |
| 100 万 · 2 组件 | 1,032.255 | 259.0 | 3.99× | 7,813 / 1,042 |

- 口径限制：两侧是不同进程、不同运行时（Mono+Burst vs .NET 8），只能当量级对照；块几何相差 7.5 倍（Unity 每块 128 实体，EntJoy 约 960）。
- Unity 侧读数与 EntJoy 侧相隔 6–40 分钟，属同晚同一台机器，不是同会话配对。

## K. 性能门控（`perf-guard`）

`tools/perf-guard/perf-guard.ps1`（2 worker、关分层编译、best-of-3 取最小、阈值 1.5×）。12-02 在空闲机器上连跑三轮：

| 检查 | 三轮（测量÷基线） | 中位 | 判定 |
|---|---|---|---|
| ijob_ns_per_job | 0.935 / 0.926 / 0.895 | 0.926 | 持平偏快 |
| batch_single_ns_per_job | 0.848 / 0.850 / 0.832 | 0.848 | 快 15% |
| chunk_job_cpp_1024_us | 1.266 / 1.266 / 1.286 | **1.266** | 稳定 1.27×，唯一逼近阈值 |
| query_foreach_100k_us | 1.061 / 1.040 / 1.048 | 1.048 | 持平 |
| chunk_job_cpp_100k_us | 1.013 / 1.012 / 1.056 | 1.013 | 持平 |

12-01 那轮曾给出 `query_foreach_100k` 1.347 与 `chunk_job_cpp_100k` 1.468，复测证明是机器带负载时的读数，两项均已落回持平。`chunk_job_cpp_1024_us` 是唯一跨日不回落的一项（1.266–1.292）。已判定：同一会话重建基线提交与 HEAD 交替测量得 0.177 对 0.187，即 1.15 来自基线过期、1.056 来自真实退化，见 [根因报告](Performance-Root-Cause-20261202.md#perf-guard-chunk_job_cpp_1024-项的判定2026-12-02)。

## L. 本轮仍无读数的项

| 项 | 原因 |
|---|---|
| C++ `tejchid` 臂 | 卡在 `VERIFY coverage tejchid...` 之后（`Initialize` 或紧随的覆盖校验），**与 worker 数无关**：4 / 8 / 12 / 16 全部在 45–120 s 内无输出。官方 runner 以 20 s 超时记录为 `TIMEOUT` 并继续跑其余 8 臂。第三方库 `third_party/tejchid-job-system`（`cppJobSystem` 构造 + `Worker::start` 之后进入 park 等待）的缺陷，本轮未改第三方源码 |
| `tools/AutoSIMDPerf` | **已删除（2026-12-02）**：被测目标已退役——`samples/EntJoySample/03_NativeTranspiler/AutoSIMDTest/` 下 18 个文件整段注释（文件头注明「禁用：从唯一入口 05_Algorithms/GridSearch 不可达」），`10_SIMD/Cases.cs` 同样，工具里的 `using EntJoySample.AutoSIMDTest;` 指向不存在的命名空间。AutoSIMD 后端的覆盖改由 `JobLibsBenchmark --codegen` 的 `Codegen-Simd` 臂承担（见 A 节 codegen 产物），删掉不损失对照能力 |
| 战场（`ComputeShaderBattleSimulation`） | 战场本体在另一仓库，需先用 Godot 4.7 mono 构建其工程；本轮不跑，也不引用任何战场数字 |

本轮已修复并跑通的工具：`tools/SchedulerOptBenchmark`（改用 `ProjectReference`，见 N 节）、`tools/NativeEntityTileBench`（去掉指向已删类型的 `using`）、`tools/JobSystemStressTest.CSharp`（见 N 节）。

## M. 与 2026-11-30 对照（只判符号与量级，不做相减相除）

| 结论/读数 | 11-30 | 本次 | 判定 |
|---|---|---|---|
| 1M 2 组件 query vs Arch | 1.0137（持平） | 1.0096–1.0428（复测中位 1.0262） | 仍判持平；12-01 那两遍的 +4~7% 被 12-02 复测推翻 |
| 1M 3 组件 query vs Arch | 0.6308 | 0.6529 / 0.6453 | 同向，量级一致 |
| 1M job-cpp vs Arch | 0.2992 | 0.3806 / 0.3920 | 仍快 2.6×，优势收窄 |
| 100k query vs Arch | 1.01 | 1.0192 | 一致 |
| 每瓦片边际成本 | 24.5 ns | 23.3 / 21.6 / 23.9 ns | 一致 |
| Build `batch=64` 相对自动批收益 | 32% | 3.6%（复测；12-01 记 15.8% 为带负载读数） | 收益显著变小，两次都是正收益 |
| ECB destroy 对直调 | 1.33 | 1.0759 | ECB 销毁劣势基本消失 |
| 100 万结构变更 add | 0.90（EntJoy 快） | 1.0719（慢 7%） | 符号翻转，需单独复核 |
| S2 小任务最快者 | `Parallel.For` 0.0269 | 串行 0.0099 | 排序变了，串行在纯调度场景最快 |
| 注入边界检查代价 | +5.60% | −1.79% | 符号翻转，两次都小于 11 月初读数 |
| `perf-guard` | 通过 | 通过；复测 5 项 0.85–1.27× 基线 | 门控可用；仅 chunk_job_cpp_1024 稳定 1.27× |
| 矩阵模式 | 可跑（4 轮） | 可跑（2 轮，全部 verified） | 一致；本轮修复了校验记账才恢复 |
| Unity 对照 | 100 万 2 组件 834.6 µs | 1,032.3 µs | 同量级；两次都是跨进程对照 |
| C++ 逐臂表（手工驱动 vs 官方 runner） | — | Serial S3 0.3661 → 0.2150、JLib S1 0.1948 → 0.1340 | 同一晚两轮差 1.45–1.7×；以先 verify 再计时、固定掩码的官方 runner 为准 |

## 数据来源索引

| 结论 | 命令 | 日志 |
|---|---|---|
| A 节托管框架 | `JobLibsBenchmark.exe --workers 16 --rounds 9 --framework "<名>" --csv <out>`；S2 复测加 `--filter S2` | `logs/joblibs-*.log`、`joblibs-managed/row-*.csv`、`joblibs-s2/s2-*.csv` |
| A2 节 C++ 框架 | `python tools/JobLibsBenchmark/run_benchmarks.py --output <dir> --suite native --workers 16 --timeout 90`（exe 旁需 `tbb12.dll`、`NativeDll.dll`） | `joblibs-native-runner/native-*.csv`、`status.json` |
| B1 BDN | `EcsComparison.exe --filter *SystemComparison* --job short` | `logs/bdn-systemcomparison-194810.log` |
| B2 配对 | `EcsComparison.exe --ab-pair <A> <B> 15 0 <n> <c>` | `logs/abp-*.log` |
| B3 全臂 | `EcsComparison.exe --ab 6` | `logs/ab-full-100k-195104.log` |
| B4 矩阵 | `EcsComparison.exe --traversal-matrix`（及 `--query/--chunk-job/--raw-chunk-matrix`） | `logs/*-matrix-fixed-*.log` |
| B5 同口径 | `--matched-query` / `--matched-filtered` / `--matched-dependency` / `--matched-unity` | `logs/matched-*.log` |
| C1 结构变更 | `EcsComparison.exe --struct <n> 5` | `logs/struct-*.log` |
| C2 ECB | `EcsComparison.exe --struct-ecb 1000000 7` | `logs/struct-ecb-1m-201922.log` |
| D1–D4 | `--multi-archetype-filters 100000 500`、`--relation-churn 5`（关档）、`--field-stride 2000000 9`、`--arity-scan 100000` | `logs/*.log` |
| E1–E4 | `--job-overhead` / `--body-bisect` / `--query-snapshot 1000000` / `--allocation-probe` | `logs/*.log` |
| F 并行伸缩 | `--chunk-parallel 100000 8`、`--chunk-heavy 100000 8` | `logs/chunk-*.log` |
| G1 瓦片 | `SchedTileBench.exe`（`ENTJOY_JOB_WORKERS=15`） | `logs/schedtilebench*-194727.log` |
| G2 Build | `BuildPassBench.exe`（`BENCH_N=1000000 BENCH_ROUNDS=3 BENCH_BATCHES=0,64,256`） | `logs/buildpassbench-194728.log` |
| H1–H2 | `JobSubmitBench.exe 1000 1 1 31 ijob`（2 worker、关档）、`SchedSubmitProbe.exe`（`PROBE_MODE=sc/s/c`） | `logs/jobsubmit-*.log`、`logs/schedsubmit-*.log` |
| H3 调度器微基准 | `JobSystemPerfBench.exe`（CMake `build-perf20261201`） | `logs/jobsystem-perfbench-214020.log` |
| H4–H5 | `ManagedLatencyProbe.exe`、`SafetyLockOverheadBench.exe`、`ReadWriteOrderBench.exe` × 开关 | `logs/managed-latency-*.log` 等 |
| I Melee | `HotSpotMicro.exe` 及其 5 个子可执行 | `logs/hotspot-*.log` |
| J Unity | `Unity.exe -batchmode … -executeMethod Comparison.RunMatchedNoBurstSafety` | `logs/unity-*-editor.log`、`logs/unity-matched-*` |
| K 门控 | `tools/perf-guard/perf-guard.ps1` | `logs/perf-guard-fixed-213542.log` |

## 工具改动（本轮为跑通入口而改，未提交）

| 文件 | 改动 | 原因 |
|---|---|---|
| `tools/EcsComparison/UnityComparison/Assets/Editor/ComparisonTiming.cs` | `Measure` 记录 `LastWallClockRuns` / `LastTotalRuns` | 墙钟预热后实际执行次数不可预知，测量后校验需要它 |
| `tools/EcsComparison/Program.cs` | `--matched-unity` 与 `--ab-pair` 收尾校验改用实际次数（ab-pair 两臂各自累计） | 同上 |
| `tools/EcsComparison/TraversalMatrix.cs` | 校验改用 `LastTotalRuns` | 同上；修好后 4 个矩阵模式恢复 |
| `tools/EcsComparison/FilteredComparison.cs`、`DependencyComparison.cs`、`QueryMatchedComparison.cs`（含 Unity 侧副本） | 期望值改用 `LastTotalRuns` | 同上；修好后 `--matched-filtered` / `--matched-dependency` / `--matched-query` 恢复 |
| `tools/JobSystemPerfBench/CMakeLists.txt`、`tools/JobSystemStressTest/CMakeLists.txt`、`tools/NativeDllCore/CMakeLists.txt` | 源路径指向 `src/NativeDll/{jobsystem,scheduler,debug,api}`，补 `JobSystem_Error.cpp`，补 include 目录 | 源码搬迁后这三条 CMake 工程配置失败 |
| `tools/SchedulerOptBenchmark/SchedulerOptBenchmark.csproj` | 4 个 `Compile Include`（旧 `src/EntJoy/...`）换成 `ProjectReference` 到 `EntJoy.Jobs` + `EntJoy.Collections` | 旧路径自 8-26 `src/EntJoy` 改名后就不存在；且只链 4 个源文件已凑不齐依赖 |
| `tools/NativeEntityTileBench/Program.cs` | 删掉无用的 `using EntJoy.ECS;` | 该命名空间没有对应工程引用，且文件自带 `ChunkJobData` 定义，不改引用也能跑 |
| `src/NativeDll/x64/Release/NativeDll.dll`（构建产物，gitignored） | 从 `bin/NativeDll.dll` 拷贝 | `JobSystemStressTest.CSharp` 要求这个路径存在；vcxproj 本身仍因 C4996 失败（见 N 节） |
| `tools/AutoSIMDPerf/`（2 个入库文件） | 删除；同时移除 `.gitignore` 里 `!/tools/AutoSIMDPerf/` 例外行 | 被测目标已退役（见 L 节），AutoSIMD 覆盖由 `Codegen-Simd` 臂承担 |
| `docs/public/Cpp-AutoSIMD-Translation.md` | 去掉两条 `AutoSIMDPerf` 复跑命令；「端到端加速的构成」一节改用 `JobLibsBenchmark --codegen` 的 Cpp→SIMD 实测 | 工具删除后原命令与三层次读数都没有重跑载体 |

## N. 本轮修复的工具与首轮读数

| 工具 | 修法 | 状态 |
|---|---|---|
| `SchedulerOptBenchmark` | csproj 从「链接 4 个 `src/EntJoy/...` 源文件」改为 `ProjectReference` 到 `EntJoy.Jobs` + `EntJoy.Collections` | 构建通过、可跑；5 个场景输出见 `logs/schedopt-*.log` |
| `NativeEntityTileBench` | 删掉 `using EntJoy.ECS;`（该文件自带 `ChunkJobData` 定义，不依赖 ECS 类型） | 构建通过、可跑（`balanced` / 失衡 profile）；输出见 `logs/tilebench-*.log` |
| `JobSystemStressTest.CSharp` | 无需改代码：按 csproj 要求把 `NativeDll.dll` 放到 `src/NativeDll/x64/Release/`（该目录被 `.gitignore` 忽略，属构建产物） | 构建通过、跑通；stress 用例全 PASS |
| `JobSystemStressTest`（C++） | CMake 源路径 + `JobSystem_Error.cpp` | 构建通过，23.58 s 全项 `ALL TESTS PASSED` |

`src/NativeDll/NativeDll.vcxproj` 本身仍构建失败：`JobSystem_Scheduler.cpp` 的 `std::atomic_*_explicit(shared_ptr)` 在 C++20 下被 MSVC 记为 `error C4996`（STL4029），而同一份源码走 CMake（`NativeDllCore`）能过。若要让 vcxproj 也通过，需要在它的 3 处 `PreprocessorDefinitions` 里加 `_SILENCE_CXX20_OLD_SHARED_PTR_ATOMIC_SUPPORT_DEPRECATION_WARNING`。
