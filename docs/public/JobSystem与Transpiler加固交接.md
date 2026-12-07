# JobSystem / NativeTranspiler 加固交接

## 现行验证口径

每次改动后必须四项全绿，缺一项都不算验证过：

```powershell
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj   # 448
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj               # 675
dotnet build samples\EntJoySample\EntJoySample.csproj --no-incremental   # 0 错误
# 原生套件：cmake -S tests\NativeDll.Tests -B <tmp> && cmake --build <tmp> --config Release，16 个 exe 退出码全 0
```

样例基线（本机 8 物理核 / 4 worker）：GridSearch `BuildCore-Cold` ≈ 0.46–0.66 ms，
查询结果固定为 `74945 21160 15114 75587 37949 80702 88467 19643 11454 87386`。
结果变了就是错的，先查生成物再查调度器。

`EntJoy.sln` 里的 `NativeDll.vcxproj` 只作导航、不参与生成配置（无 `Build.0` 映射）：
`dotnet build EntJoy.sln` 在没有 C++ 工具链的机器上会因 `Microsoft.Cpp.Default.props` 缺失而失败。
原生库用 cmake 构建（见上面的原生套件命令），或在该工程上单独生成。

构建与测试不要并发：`NativeDll.dll` 正在被重写时测试会退到托管调度器，产生假失败。
装载器已按此加固：候选路径缺失时重扫（3 次退避）、初始化前补一次装载、文件在却装不上时显式抛错；
只有本机确实没有原生库才回退托管。回退不再是静默路径。

性能读数与配置见 `Performance-Baseline-20261130.md`：11 个任务框架横向、EntJoy 对 Arch（10 万 / 100 万）、
GridSearch 分阶段、EcsComparison 各模式、Unity BatchMode 对照，以及完整战场的百万单位分工段。
跨会话与外部宿主的数字不在其中参与比较。

## 已建立的防线

| 防线 | 位置 | 守住什么 |
|---|---|---|
| 上下文镜像结构体 + `static_assert(offsetof)` | 生成 C++ | 偏移由编译器排布，C# 写入侧漂移即编译失败 |
| 分层槽宽 + 显式补位 | `AppendContextStruct` / `GetCSharpFieldSize` | NativeArray 32B、NativeList 24B（Debug 各 +8）；未知类型直接抛 |
| C# 侧具名布局常量 | 生成 `NativeExports` | 写入语句无裸偏移；名字与 C++ 成员一致 |
| 空句柄即抛 | `RequireScheduledHandle` | 原生拒绝不再变成"已完成"的假句柄 |
| 错误通道 | `jobsystem/JobSystem_Error.cpp` | C ABI 边界后仍能拿到失败原因；独立 TU 使只链接作业核心的目标也能解析 |
| 依赖回收与异常解耦 | `NativeHandleStorage.Release` | 异常不阻断依赖句柄回收 |
| 合并句柄取子批异常 | `CompleteCore` + `GetChildHandles` | Combine 句柄的 Complete 会重抛子批异常 |
| 释放未 Complete 的异常 | `ReportOrphanedJobExceptions` | 打印到 stderr，不静默吞掉 |
| 写声明 CAS 抢占 | `AtomicSafetyHandle.TryAcquireWriteContext` | 两个并行 job 不能同时"拿到"同一容器 |
| ctx 写清单常驻 | `ReleaseWritesForContext` | 登记不会落进已脱字典的清单 |
| 陈旧句柄不参与释放 | `Release` 版本校验 | 副本 Dispose 不清新主人的声明 |
| 生成物标记扫描 | `GeneratedMarkerScan` | 覆盖 `.cpp`/`.ispc`/`.h`（排除 `*_ispc.h`） |
| 生成器落后即报错 | `FailIfGeneratedArtifactsStale` | 不编译上一版产物 |
| 读标记 epoch 原子自增 | `ReleaseReadsForContext` | 并发结束的 job 不会写回过时 epoch 让旧标记复活 |
| guided 布局两处同源 | `JobSystem_Tiles.cpp` | 计数与填表用同一夹取，溢出配置下不越界 |
| 钉核从逻辑 1 起 | `ChaseLevScheduler::PinWorker` | worker 0 不与提交线程同核 |
| IJobEntity 位推进前移 | `IJobEntitySourceGenerator` | 早退改写的 `continue` 不会跳过清位（否则死循环） |
| EJ2022 / EJ2023 / EJ2024 | ECS 源生成器 | 写 `in` 参数、泛型 job、lambda 参数与 `Execute` 参数同名都在编译期报错 |
| ISPC 语义对齐 | `IspcStatementTranslator*` | `int.MinValue` 带括号、`Math.Round`→`rint`（银行家舍入）、非有限常量走 `NAN/INFINITY` |

## 小尺寸字节搬运的定长分支

`BufferCopy.Copy` / `Zero` 对 1/2/4/8/12/16 字节走定长字搬运，其余用 `Unsafe.CopyBlock` / `InitBlock`（memmove/memset）。结论是**保留这些分支**：依赖链测量（每次拷贝的源是上一次的目的地，测拷贝自身延迟；20M 次 × 5 组交替取中位，两次独立跑同向）下，定长分支比 `Unsafe.CopyBlock` 快 1.5–2.3×：

| 尺寸 | 定长分支 | 一律 CopyBlock |
|---|---|---|
| 4 B | 0.81–1.02 ns | 1.84–1.86 ns |
| 8 B | 0.81 ns | 1.85–1.88 ns |
| 12 B | 1.01–1.02 ns | 1.89–1.91 ns |
| 16 B | 0.86–0.88 ns | 2.03–2.04 ns |

代价在 32 B 以上：分支先做 6 次比较，比直接 memmove 慢约 0.6 ns（32 B：2.66 vs 2.09 ns）。组件尺寸集中在 ≤16 B，因此净收益成立。
## NativeDll 目录

```
src/NativeDll/
  api/         Exports, Native              （C ABI 边界）
  scheduler/   ChaseLev, MPMCInjector, SparseTileDeque, RangeTaskPool, ThreadAffinity, CpuPause
  jobsystem/   JobSystem*, JobSystem_Error, JobCostCache, JobContextPool, JobProfiler, WorkerSnapshot
  ecs/         ChunkJobData, ChunkNativeArray, EntityBatchData, EntityFilterData, NativeEntityLookup
  simd/        NativeSIMD*, SimdValue, NativeMath
  include/     NativeContainers, NativeGeneratedSupport
  runtime/     tasksys.cpp
  debug/       JobDebuggerGUI
  thirdParty/  imgui（不进 NativeDll 的 glob）
```

生成的 CMakeLists 用 `file(GLOB_RECURSE ... CONFIGURE_DEPENDS)` 收集，排除 `thirdParty` 与 `runtime/tasksys.cpp`。
增删源文件**不需要**重跑源生成器。

## 环境坑

- 改 `src/NativeDll/**` 后要删 `NativeTranspiler_Generated\build` 与 `native_compile.hash` 再构建，否则可能拿到上一次的 DLL；判断依据是 `bin\NativeDll.dll` 的时间戳。
- `dotnet msbuild -t:EntJoyCompileNative` 不会重跑源生成器，是验证"生成器落后"等门禁的唯一入口。
- 原生套件必须**重新 configure + build** 再运行；只跑现成 exe 证明不了当前源码（本轮就因此漏掉过一次链接错误）。
- `src/NativeDll/NativeDll.vcxproj` 仍在仓库里，构建时会报既有的 `C4996`（`std::atomic_*` 警告升级为错误），与 CMake 构建无关。
- `tools/JobSystemStressTest.CSharp` 用 `Exists()` 条件引用 `src/NativeDll/x64/Release/NativeDll.dll`；该目录不存在时**不报错、只是不拷**。
- ECS 测试依赖进程级单例（`World` 注册表、`TempAllocator`），新增用例先确认隔离。

## NativeExports 生成物形状

每个 job 的成员集中成一块：入口指针槽位 → `[DllImport]` 原生入口声明 → `public static JobHandle Schedule_<Job>(...)`；
调度体直接写在公开方法里，不再有只做转发的 `ScheduleNative_*`（生成物 731 → 677 行）。`NativeExports` 的成员按 job 归拢：入口槽位、`[DllImport]` 声明与 `Schedule_*` 相邻。
入口指针经 `__NativeExportSlot` 按代次缓存；解析失败由 `NativeJobCore.GetNativeExportPtr` 显式抛错
（名字不存在由 `GetExport` 抛，返回空指针另行抛），不静默返回 0。

不按 job 嵌静态类：外部 166 处引用（含各测试/样例仓库里的 `BINDINGS.g.cs`）都指向 `NativeExports.Schedule_*`，
嵌套必须保留顶层转发方法，会把刚删掉的薄包装按 job 再加回来。

## 未决项

1. `NativeArray<T>` 的 Span 路径按能力登记声明：`AsSpan()` 登记写、`AsReadOnlySpan()` 登记读；误用（只读拿 `AsSpan`、写入拿 `AsReadOnlySpan`）分别表现为误报和漏检，规则见 `Runtime-Contracts-and-Known-Limitations.md`。
2. 关系的 `Slot1..N` 注入在独立 partial 声明里，字段顺序由编译器决定（CS0282）；槽位按数组访问，因此 `Target` 必须是第一个字段，`ComponentTypeManager` 注册时按偏移逐项校验并直接报出哪一项错了。
3. 原生调度器 guided 批次逐块认领（`claimCapOverride = 1`）：头部 tile 最大，连领会把几个最大块压给同一 worker；`W×k` 用 64 位计算并夹取，`k` 上限 64。
4. `PersistentAllocator` 按原始负载地址记录存活，块本身不带代际：裸 `void*` 调用方若长期保存旧指针，地址复用后无法自证身份。容器不在此列——`Dispose` 前按安全句柄判活，陈旧副本是幂等空操作，用例 `ContainerDisposeGuardTests.StaleCopyOfDisposedContainer_AfterAddressReuse_MustNotFreeLiveBlock` 同时验证「地址确实被复用」与「分配器 `Free` 计数不变」。
5. `IJobEntity` 的内联重写按名字替换，但按作用域处理遮蔽：lambda / 局部函数参数在其体内停用重命名，同名不再误读列。
6. `Run(query)` / `Schedule(query)` 的 `world` 参数默认落到 `World.DefaultWorld`（`[ThreadStatic]`）：不显式传就会用同线程最近创建的世界，表现为"作业跑到别的世界"。用例一律显式传，生产代码同样建议显式。


## 已完成的历史未决项

- 隐式批 `ImplicitBatch` 已删除：收集层、`SetImplicitBatchEnabled`/`EndFrame`、`Complete`/`IsCompleted` 两处 flush、原生 `JobSystem_SetImplicitBatchEnabled` 与 `JobSystem_FlushPendingSubmits` 的绑定与**导出本身**一并移除（DLL 里已无这两个符号）；原生调度器内部的 pending 收集机制（`g_implicitBatchEnabled`、`g_pendingBatches`、`SubmitOrPending`、`FlushPendingSubmits` 及 7 处调用点）与 `ImplicitBatchTests`、两个 bug 阶段一并删除，`SubmitOrPending` 的 3 个调用点改回直接 `SubmitBatch`。`BatchScope` 保留（显式成批，仍有用例）。
- 两套 `Initialize` 收敛：唯一序列在 `NativeJobScheduler.Initialize`，失败策略由 `SchedulerInitPolicy` 参数决定——`AllowFallback`（`JobScheduler.Initialize` 用，静默回退托管）与 `RequireNativeIfPresent`（原生入口默认，文件在就必须装载成功）。`JobScheduler` 里重复的 30 行序列已删。
- `BoolVariants` 不再按组合发 2^n 份函数体：每个 job 发一份 `template<bool __b_<Field>...>` 实现体 + 每个变体一个实例化包装，变体名与 adapter 运行时分发不变（`ClosestPoint.cpp` 1287 → 669 行）。
- 命中原型列表只剩一份真相：调度路径复用 `EntityQuery` 的缓存（按 `ArchetypeSetVersion` 刷新），旧的第二套字典与 256 条清空策略已删。
- chunk 扫描收敛一份：`ChunkJobCollector.CollectMatchingChunks` + 线程本地复用缓冲，调度路径不再每次提交分配 `List<Chunk>(128)`。
- 原生直调快路径已删除：提交统一经 `AllocContextFor`，同会话交替配对 `GridSearch-BuildWall-Cold` p50 中位 1.062 → 1.042 ms，无回退。
- `AsSpan` 的写检测边界：改为按能力登记（`AsSpan` 写、`AsReadOnlySpan` 读），并补了可写 Span 的拦截用例。
- `even` 钉核与提交线程同核：worker i 改钉 `2*i+1`。
- 物理核代表只覆盖处理器组 0：现在遍历 `GroupCount` 全部组。
- guided 头块连领：guided 批次 `claimCapOverride = 1`。
- `tools/JobSystemStressTest.CSharp` 缺 DLL 静默跳过拷贝：改为构建期硬失败并给出获取方式。
- lambda 参数与 `Execute` 参数同名被误替换：内联重写改为按作用域处理遮蔽。
- 删除 `ImplicitBatch` 后，下游战场工程 `ComputeShaderBattleSimulation` 的 NP-4g 探针仍在调 `NativeJobScheduler.SetImplicitBatchEnabled` / `EndFrame` / `ImplicitBatch.SetEnabled`，编译失败；该臂已从探针移除，保留 ①逐 job、②Schedule×N+Complete×N、④显式批。
- `tools/EcsComparison` 的 5 处导出名仍是旧约定 `Get_SharpNative_Job__global_namespace__*`，而生成器现发 `Get_SharpNative_Job_g_*`：基准整批返回 `NA` 而不报错，已改齐。

