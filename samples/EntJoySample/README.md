# EntJoySample

**中文** · [English](README.en.md)

默认入口是 26 号 `MultiComponentBatchSample`。样例工程用 `EntJoySampleEntry` 选择入口；例如构建 NativeHashMap 示例时追加 `-p:EntJoySampleEntry=EntJoySample.NativeHashMapSample.NativeHashMapSample`。21–24 号样例同时演示 `EntJoy.Collections` 的直接用法与受支持的原生只读 Job；原生构建包含生成的 C++ 内核。

## 构建与运行

从仓库根目录运行。项目目标框架为 .NET 8，构建需要带 Roslyn 4.14 或更高版本的 .NET SDK。原生构建还需要 CMake、Visual Studio C++ 工具链和项目中 ISPC 内核所需的 `ispc`。

```powershell
$env:CMAKE_BUILD_PARALLEL_LEVEL = '1'
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -o artifacts/entjoy-sample/native
dotnet artifacts/entjoy-sample/native/EntJoySample.dll
```

只构建托管路径时使用单独的输出目录。

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EnableNativeCompile=false -o artifacts/entjoy-sample/managed
dotnet artifacts/entjoy-sample/managed/EntJoySample.dll
```

调度示例的 `Scheduler:` 输出标记调度器和生成内核的可用状态。两种构建的示例结果应一致。

## 导航

| 目录 | 内容 |
| --- | --- |
| [01 JobSystem](01_JobSystem) | 调度开销、读写冲突与 Profiler |
| [02 ECS Job](02_IJobChunkECS) | Chunk Job 与移动对比 |
| [03 NativeTranspiler](03_NativeTranspiler) | C++、ISPC、[AutoSIMD](03_NativeTranspiler/AutoSIMDTest/README.md) |
| [04 Collections](04_NativeCollections/CollectionsRuntimeExample.cs) | `NativeList.AsArray()` 的生命周期及作用域内的 Temp 容器 |
| [05 GridSearch](05_Algorithms/GridSearch) | 最近点与范围查询 |
| [06 HotField](06_HotFieldHandle) · [07 Random Access](07_EntityRandomAccess) | SoA 与随机访问 |
| [08 ECS](08_ECS) | `ChangedSince`、延迟结构变更、帧事件、快照钩子、共享值、启用位与关系克隆 |
| [09 SIMD](09_SIMD/MathRuntimeExample.cs) | 大有限向量的长度和归一化 |
| [10 Native Lookup](10_EntityNativeLookup/EntityLookupExample.cs) | `CreateNativeEntityLookup()`、`Locate[id]`、`TryResolveValidated()` |
| [11 Enable Bitmap](11_EnableBitMapNative) | 启用位图与列写回 |
| [12 Hot Reload](12_HotReload) | 原生模块热重载的宿主与内核源码 |
| [13 AutoSIMD](13_AutoSimdChunkWriteback) | 列写回 |
| [15 Native Execution](15_NativeExecution/README.md) · [16 Relationship](16_Relationship/README.md) | 原生执行和关系建模参考 |
| [17 Native Job 调度](17_NativeJobScheduling/README.md) | `IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobChunk`、`IJobEntity` 的 Run/Schedule、依赖与无原生库回退 |
| [18 原生文本数据](18_NativeText/README.md) | `StringId`、展示层拼接（`伤害 1234`）与 `FixedString64` |
| [19 组件生命周期](19_ComponentLifecycle/README.md) | `[ECSComponentLifecycle]` 自动生成并注册 Dispose / Copy / Snapshot |
| [20 AutoSIMD 控制流](20_AutoSimdControlFlow/README.md) | 中文注释与输出，展示 varying 循环提前返回、多语句掩码分支副作用与通用生成器回退 |
| [21 单值原生引用](21_NativeReference/README.md) | EntJoy.Collections 直接读写/复制/快照；原生标量 Job 只读 `.Value` |
| [22 原生哈希表](22_NativeHashMap/README.md) | EntJoy.Collections 直接增删改查/复制/快照；原生标量 Job 只读 Count/Capacity/ContainsKey/TryGetValue |
| [23 原生哈希集合](23_NativeHashSet/README.md) | EntJoy.Collections 直接增删查/复制/快照；原生标量 Job 只读 Count/Capacity/Contains |
| [24 原生队列](24_NativeQueues/README.md) | EntJoy.Collections FIFO 扩容与有界拒绝；原生标量 Job 只读状态与 TryPeek |
| [25 Required Components](25_RequiredComponents/README.md) | `[RequireComponent]` 声明依赖，创建/添加时补齐默认组件并保留显式值 |
| [26 多组件元组与异质 Query 批次](26_MultiComponentBatch/README.md) | 多组件 Get/Set/TryGet、值元组输入、异质 Query 读取/写入与缺列投影 |

各可运行场景和源码对应见 [示例目录](../../docs/public/EntJoySample-Examples.md)。其余目录提供专题参考和基准源码，只有编入入口的场景会随命令执行。

[使用指南](../../docs/public/Native-Jobs-Guide.md) · [运行时契约](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [转译边界](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
