# EntJoySample

**中文** · [English](README.en.md)

默认入口是 26 号 `MultiComponentBatchSample`。样例工程用 `EntJoySampleEntry` 选择入口；例如构建原生文本示例时追加 `-p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample`。

## 当前可运行状态

| 状态 | 目录 | 入口（`-p:EntJoySampleEntry=...`） | 内容 |
| --- | --- | --- | --- |
| 可运行（默认） | [26_MultiComponentBatch](26_MultiComponentBatch/README.md) | `EntJoySample.MultiComponentBatch.MultiComponentBatchSample` | 多组件元组与异质 Query 批次 |
| 可运行 | [04_NativeCollections](04_NativeCollections/CollectionsRuntimeExample.cs) | `EntJoySample.Collections.CollectionsRuntimeExample` | `NativeList.AsArray()` 视图失效与 Temp 作用域 |
| 可运行 | [18_NativeText](18_NativeText/README.md) | `EntJoySample.NativeText.NativeTextSample` | 字符串表、`FixedString64` |
| 可运行 | [19_ComponentLifecycle](19_ComponentLifecycle/README.md) | `EntJoySample.ComponentLifecycle.ComponentLifecycleSample` | `[ECSComponentLifecycle]` 自动生成 Dispose/Copy/Snapshot |
| 可运行 | [25_RequiredComponents](25_RequiredComponents/README.md) | `EntJoySample.RequiredComponentsSample.RequiredComponentsSample` | `[RequireComponent]` 自动补齐 |

这些入口只依赖托管 ECS，`-p:EnableNativeCompile=false` 即可构建并运行；CI 的 `framework-test` 作业会逐一构建并运行它们。

其余编号目录（`01`–`03`、`05`–`17`、`20`–`24`）的 C# 源码当前整体处于注释状态，不参与 `EntJoySample` 构建，也不在 CI 中运行；它们仅作为 API/行为参考保留，部分内容依赖原生转译或历史工具链。需要验证转译/原生路径时，使用 [NativeTranspilerFixture](../../tools/NativeTranspilerFixture) 等 `tools/` 下的长期回归入口，不要按本目录 README 的历史命令运行。

## 构建与运行

从仓库根目录运行。项目目标框架为 .NET 8，构建 SDK 由仓库根 `global.json` 固定为 .NET 9（分析器包仍引用 Roslyn 4.14）。

```powershell
# 默认入口（26 号）
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -o artifacts/entjoy-sample/tuple-batch
dotnet artifacts/entjoy-sample/tuple-batch/EntJoySample.dll

# 选择其他可运行入口（示例：18 号原生文本）
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample -o artifacts/entjoy-sample/native-text
dotnet artifacts/entjoy-sample/native-text/EntJoySample.dll
```

五个可运行入口的构建与运行冒烟可一次执行：`./samples/EntJoySample/check-sample.ps1 -Configuration Release`（CI 在 Release 腿运行同一脚本）。

## 导航

| 目录 | 状态 | 内容 |
| --- | --- | --- |
| [01 JobSystem](01_JobSystem) | 参考（未编译） | 调度开销、读写冲突与 Profiler |
| [02 ECS Job](02_IJobChunkECS) | 参考（未编译） | Chunk Job 与移动对比 |
| [03 NativeTranspiler](03_NativeTranspiler) | 参考（未编译） | C++、ISPC、[AutoSIMD](03_NativeTranspiler/AutoSIMDTest/README.md) |
| [04 Collections](04_NativeCollections/CollectionsRuntimeExample.cs) | **可运行** | `NativeList.AsArray()` 的生命周期及作用域内的 Temp 容器 |
| [05 GridSearch](05_Algorithms/GridSearch) | 参考（未编译） | 最近点与范围查询 |
| [06 HotField](06_HotFieldHandle) · [07 Random Access](07_EntityRandomAccess) | 参考（未编译） | SoA 与随机访问 |
| [08 ECS](08_ECS) | 参考（未编译） | `ChangedSince`、延迟结构变更、帧事件、快照钩子、共享值、启用位与关系克隆 |
| [09 SIMD](09_SIMD/MathRuntimeExample.cs) | 参考（未编译） | 大有限向量的长度和归一化 |
| [10 Native Lookup](10_EntityNativeLookup/EntityLookupExample.cs) | 参考（未编译） | `CreateNativeEntityLookup()`、`Locate[id]`、`TryResolveValidated()` |
| [11 Enable Bitmap](11_EnableBitMapNative) | 参考（未编译） | 启用位图与列写回 |
| [12 Hot Reload](12_HotReload) | 参考（未编译） | 原生模块热重载的宿主与内核源码 |
| [13 AutoSIMD](13_AutoSimdChunkWriteback) | 参考（未编译） | 列写回 |
| [15 Native Execution](15_NativeExecution/README.md) · [16 Relationship](16_Relationship/README.md) | 参考（未编译） | 原生执行和关系建模参考 |
| [17 Native Job 调度](17_NativeJobScheduling/README.md) | 参考（未编译） | `IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobChunk`、`IJobEntity` 的 API 参考 |
| [18 原生文本数据](18_NativeText/README.md) | **可运行** | `StringId`、展示层拼接与 `FixedString64` |
| [19 组件生命周期](19_ComponentLifecycle/README.md) | **可运行** | `[ECSComponentLifecycle]` 自动生成 Dispose/Copy/Snapshot |
| [20 AutoSIMD 控制流](20_AutoSimdControlFlow/README.md) | 参考（未编译） | AutoSIMD 控制流样例源码（注释状态） |
| [21 单值原生引用](21_NativeReference/README.md) | 参考（未编译） | `NativeReference` 与原生只读静态函数参考 |
| [22 原生哈希表](22_NativeHashMap/README.md) | 参考（未编译） | `NativeHashMap` 与原生只读静态函数参考 |
| [23 原生哈希集合](23_NativeHashSet/README.md) | 参考（未编译） | `NativeHashSet` 与原生只读静态函数参考 |
| [24 原生队列](24_NativeQueues/README.md) | 参考（未编译） | `NativeQueue`/`NativeRingQueue` 与原生只读静态函数参考 |
| [25 Required Components](25_RequiredComponents/README.md) | **可运行** | `[RequireComponent]` 声明依赖，创建/添加时补齐默认组件并保留显式值 |
| [26 多组件元组与异质 Query 批次](26_MultiComponentBatch/README.md) | **可运行（默认）** | 多组件 Get/Set/TryGet、值元组输入、异质 Query 读取/写入与缺列投影 |

场景与源码对应见 [示例目录](../../docs/public/EntJoySample-Examples.md)。其余目录提供专题参考和基准源码，只有上表标为「可运行」的入口会随构建运行。

[使用指南](../../docs/public/Native-Jobs-Guide.md) · [运行时契约](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [转译边界](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
