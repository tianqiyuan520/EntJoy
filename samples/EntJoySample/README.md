# EntJoySample

**中文** · [English](README.en.md)

默认入口是覆盖全部原生 Job 形态的调度示例。运行其他示例时，注释当前 `Main`，取消注释目标示例的 `Main`，然后重新构建。每个示例独立验证结果。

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
| [06 HotField](06_HotFieldHandle) · [08 Random Access](08_EntityRandomAccess) | SoA 与随机访问 |
| [09 ECS](09_ECS) | `ChangedSince`、延迟结构变更、帧事件、快照钩子、共享值、启用位与关系克隆 |
| [10 SIMD](10_SIMD/MathRuntimeExample.cs) | 大有限向量的长度和归一化 |
| [12 Native Lookup](12_EntityNativeLookup/EntityLookupExample.cs) | `CreateNativeEntityLookup()`、`Locate[id]`、`TryResolveValidated()` |
| [13 Enable Bitmap](13_EnableBitMapNative) · [14 AutoSIMD](14_AutoSimdChunkWriteback) | 启用位图与列写回 |
| [13 Hot Reload](13_HotReload) | 原生模块热重载的宿主与内核源码 |
| [16 Native Execution](16_NativeExecution/README.md) · [17 Relationship](17_Relationship/README.md) | 原生执行和关系建模参考 |
| [18 Native Job 调度](18_NativeJobScheduling/README.md) | `IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobChunk`、`IJobEntity` 的 Run/Schedule、依赖与无原生库回退 |
| [19 原生文本数据](19_NativeText/README.md) | `StringId`、展示层格式化（`伤害 1,234`）、`FixedString` 与 Snapshot |
| [20 组件生命周期](20_ComponentLifecycle/README.md) | `[ECSComponentLifecycle]` 自动生成并注册 Dispose / Copy / Snapshot |
| [21 文本诊断](21_TextDiagnostics/README.md) | Debug JSON、`DumpEntity` 文本解析与零托管分配查询 |

各可运行场景和源码对应见 [示例目录](../../docs/public/EntJoySample-Examples.md)。其余目录提供专题参考和基准源码，只有编入入口的场景会随命令执行。

[使用指南](../../docs/public/Native-Jobs-Guide.md) · [运行时契约](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [转译边界](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
