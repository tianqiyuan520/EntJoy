# EntJoySample 示例目录

示例工程位于 `samples/EntJoySample`，全部示例代码编译进同一个项目。**唯一可执行入口是 `05_Algorithms/GridSearch`**；其余入口方法与从该入口不可达的文件都以 `//` 整段注释保留在原处，需要时取消注释即可。

切换入口：`samples/EntJoySample/EntJoySample.csproj` 的 `<StartupObject>`。

## 示例一览

「活动」= 该目录下仍在编译的 `.cs` 文件数（其余文件已整份注释）。

| 目录 | .cs | 活动 | 状态 |
|---|---|---|---|| `samples/EntJoySample/01_JobSystem/CSharpJobManagedContextTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/HeavyJob` | 1 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/IJobChunkScheduleOverheadTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/JobProfilerTest` | 1 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/ParallelRwConflictTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/PreciseWakeBench` | 1 | 0 | 停用 |
| `samples/EntJoySample/01_JobSystem/SchedulerCompareTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/02_IJobChunkECS/EcsPhase3Test` | 4 | 0 | 停用 |
| `samples/EntJoySample/02_IJobChunkECS/IJobChunkMoveCompareTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/02_IJobChunkECS/SimpleIJobChunkTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/02_IJobChunkECS/SpritesRandomMoveLikeTest` | 2 | 0 | 停用 |
| `samples/EntJoySample/03_NativeTranspiler/AutoSIMDTest` | 4 | 2 | 部分停用 (2/4) |
| `samples/EntJoySample/03_NativeTranspiler/HintLikelyTest` | 4 | 0 | 停用 |
| `samples/EntJoySample/03_NativeTranspiler/ISPCMT` | 2 | 0 | 停用 |
| `samples/EntJoySample/03_NativeTranspiler/MovementTest` | 8 | 0 | 停用 |
| `samples/EntJoySample/03_NativeTranspiler/StaticMethodTest` | 1 | 0 | 停用 |
| `samples/EntJoySample/04_NativeCollections/AtomicTest` | 1 | 0 | 停用 |
| `samples/EntJoySample/04_NativeCollections/NativeColletionStructTest` | 1 | 0 | 停用 |
| `samples/EntJoySample/04_NativeCollections/NativeListTest` | 1 | 0 | 停用 |
| `samples/EntJoySample/05_Algorithms/GridSearch` | 2 | 2 | **活动入口** |
| `samples/EntJoySample/06_HotFieldHandle` | 3 | 0 | 停用 |
| `samples/EntJoySample/08_EntityRandomAccess` | 2 | 0 | 停用 |
| `samples/EntJoySample/09_ECS/Benchmarks` | 5 | 0 | 停用 |
| `samples/EntJoySample/09_ECS/Common` | 1 | 1 | 活动 |
| `samples/EntJoySample/09_ECS/Jobs` | 5 | 4 | 部分停用 (4/5) |
| `samples/EntJoySample/10_SIMD` | 2 | 0 | 停用 |
| `samples/EntJoySample/12_EntityNativeLookup` | 2 | 1 | 部分停用 (1/2) |
| `samples/EntJoySample/13_EnableBitMapNative` | 1 | 1 | 活动 |
| `samples/EntJoySample/13_HotReload` | 2 | 1 | 部分停用 (1/2) |
| `samples/EntJoySample/14_AutoSimdChunkWriteback` | 1 | 1 | 活动 |
| `samples/EntJoySample/15_Envelope` | 1 | 1 | 活动 |
| `samples/EntJoySample/16_NativeExecution` | 2 | 0 | 停用 |
| `samples/EntJoySample/17_Relationship` | 4 | 3 | 部分停用 (3/4) |

## 停用规则

- 入口：只保留 `05_Algorithms/GridSearch/TestGridSearch.cs` 的 `Main`，其余 `Main` 方法注释。
- 不可达：以 `TestGridSearch.Main` 为起点做类型引用可达性分析，不可达且不含 `[NativeTranspile]` 的文件整份注释。
- `[NativeTranspile]` 的 job/方法即使没有托管调用方也保持活动——生成器按它们产出原生代码，注释掉会让生成物消失。

## 停用原因（重名）

`02_IJobChunkECS/IJobChunkMoveCompareTest` 与 `03_NativeTranspiler/AutoSIMDTest` 定义了同名 job 与组件
（`MovePosition`、`MoveVelocity`、`HeavyJobChunkCpp`、`HeavyJobEntityCpp`）。生成器以简单名为键，
两者同时参与编译会产生重复的导出声明（`CS0102`），因此前者已整份停用。

## 相关文档

- 生成器边界与诊断：`docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md`
- 门禁开关：`docs/public/Gates-and-Flags.md`
- Job 用法：`docs/public/Native-Jobs-Guide.md`
