# Native Job：怎么写、怎么配

> 适用对象：用 `[NativeTranspile]` 把 C# Job 转译为 C++/ISPC 并在原生调度器上运行的开发者。
> 相关文档：[NativeTranspiler：边界、诊断与回归防线](NativeTranspiler-Boundaries-and-Diagnostics.md)（诊断清单与已知边界）、[EntJoy 运行时契约与已知限制](Runtime-Contracts-and-Known-Limitations.md)（运行时契约）。
> 可运行参考：`tests/NuGetJobsConsumer`（Jobs-only，包消费）、`tests/NuGetConsumer`（ECS 侧，包消费）、`tools/NativeTranspilerFixture`（生成器回归夹具与 ISPC / AutoSIMD 对照）、`samples/EntJoySample`（18/25/26 号托管示例；其余编号目录为参考源码）。

---

## 1. 先选消费方式

原生编译任务根据源目录、目标架构、工具集和生成工程文件检查 CMake 配置。任务等待 CMake 退出，并发读取标准输出和标准错误，完整收集诊断后返回退出码。构建耗时由工具执行情况决定。

| 方式 | 适用 | 前置 |
|---|---|---|
| **NuGet 包**（推荐仓库外项目） | `PackageReference` 一条引用 `EntJoy.ECS`（含 ECS）或 `EntJoy.Jobs`（只写 Job） | 写 `[NativeTranspile]` 需本机 **CMake + MSVC（或 ClangCL）**；ISPC 可选。不写 native job 则**零工具链** |
| **源码引用**（仓库内项目） | `<Import …\src\EntJoy.Jobs\msbuild\EntJoy.Jobs.props|.targets>` | 同上；另需 CMake/MSVC 构建 `NativeDll.dll`（或让它走包内预编译件） |

两种方式下 `[NativeTranspile]` 的**写法完全一致**；差别只在"分析器/任务/原生头与导入库从哪来"。

包从哪来：发布到 **nuget.org**（`dotnet add package EntJoy.ECS` / `EntJoy.Jobs`，可匿名还原）与 **GitHub Packages**
（镜像源；该 feed 即使包公开也必须带 classic PAT，且建议配 `packageSourceMapping`）。发布由 `v*` tag 触发，
发布与还原凭据见[运行时契约与已知限制](Runtime-Contracts-and-Known-Limitations.md#nuget-contract)，诊断与边界见[边界、诊断与回归防线](NativeTranspiler-Boundaries-and-Diagnostics.md#diagnostics)。

---

## 2. 怎么写

### 2.1 最小示例（数组 job）

```csharp
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;          // [NativeTranspile] 与 BackendTarget 由生成器注入到本编译单元

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct AddJob : IJobParallelFor
{
    public NativeArray<int> Values;   // 字段必须 unmanaged（NativeArray/NativeList/裸指针/POD）
    public int Delta;

    public void Execute(int index)
    {
        Values[index] += Delta;
    }
}

// 调度：生成器为每个 [NativeTranspile] job 生成同名扩展方法（走 native），
//       非 [NativeTranspile] 的同名 job 走托管/原生 C# 回调路径。
new AddJob { Values = values, Delta = 1 }.Schedule(values.Length, 64).Complete();
```

要点：

- **只写 unmanaged 字段/参数/局部量**（组件是 `struct`，容器用 `NativeArray`/`NativeList`/裸指针；`UnsafeList<T>` 会被 NT051 拒绝）。
  托管类型（`string`、class、普通数组、委托、`switch` 表达式、`static readonly` 引用类型）会被**拦截并给出替代写法**（NT003/NT006），不会静默跳过。
- **不要用 `checked { }` 等未支持构造**：生成器会写出 `__ENTJOY_UNSUPPORTED_*` 标记，`NativeCompileTask` **拒绝编译**（构建失败，报错含文件与行号），避免"编过但算了个寂寞"。
- **调度 API 由生成器提供**：同一 job 在"托管执行"与"native 执行"下结果必须一致（`tests/NuGetConsumer` 里就有这种成对断言）。
- **取 Span 就完成登记，读写按方法区分**：`AsSpan()` 按**写**登记，`AsReadOnlySpan()` 按**读**登记。只读访问必须用 `AsReadOnlySpan()`——两个只读方都用 `AsSpan()` 会被判定为两个并行 job 交叉写同一容器并抛异常。

### 2.2 六种形态对照

| Job 接口 | `Execute` 签名 | 调度入口（生成） | 是否需要 ECS |
|---|---|---|---|
| `IJob` | `void Execute()` | `.Schedule()` / `.Schedule(dependsOn)` | 否 |
| `IJobFor` | `void Execute(int index)` | `.Schedule(arrayLength, innerBatchCount)` | 否 |
| `IJobParallelFor` | `void Execute(int index)` | `.Schedule(arrayLength, innerBatchCount)` | 否 |
| `IJobParallelForBatch` | `void Execute(int startIndex, int count)` | `.Schedule(arrayLength, innerBatchCount)` | 否（仅 Cpp 后端） |
| `IJobChunk` | `void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)` | `.Schedule(query)` / `RunImmediate(query)` | **是** |
| `IJobEntity` | `void Execute(ref T0, in T1, …)`（逐实体） | `.Schedule(query)` | **是** |

- **前四种**（数组类）跑在裸 JobSystem 上：只依赖 `NativeArray` + length，**不引用 `EntJoy.ECS` 也能用**。
- **后两种**（ECS 类）按定义需要 `ArchetypeChunk` / `Entity` / `World`，因此必须引用 `EntJoy.ECS`。
  调度扩展方法位于命名空间 **`EntJoy.ECS.JobSystem`**，必须 `using`，否则会解析到不匹配的重载。
- ECS 类的调度可显式指定 World（多 World 隔离）：`NativeTranspiler.Bindings.NativeExports.Schedule_<Job>(ref job, query, dependsOn, world)`；
  数组类 job **没有** World 概念（也就不存在 world 参数）。
- **`innerBatchCount` 语义（`IJobFor` / `IJobParallelFor` / `IJobParallelForBatch`）**：`> 0` 为显式内批；`< 0` 强制以 `abs(innerBatchCount)` 作为内批（原生与托管回退一致）；`0` 由调度器自动选择内批（如 `ENTJOY_TILES_PER_WORKER`）。`int.MinValue` 在调度入口被拒绝。
- **`SendEvent<T>` 仅支持 `IJobChunk`**：只有 Chunk Job 会生成事件缓冲写入并绑定所属 World；所有非 `IJobChunk` job（`IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobEntity`）与静态方法在生成期报 **NT050**（请改为主线程 `World.SendEvent` 或把工作移入 `IJobChunk`）。
- **`UnsafeList<T>` 不接受为原生 job 字段/参数/局部**（**NT051**）：可写列表用 `NativeList<T>`，只读数组用 `NativeArray<T>`。`NativeList<T>` 的 `NT048` 仍覆盖仅托管成员（`Dispose`、Span/Array 视图、`GetListData` 等）。

### 2.3 属性选项（全部可选项，均有默认值）

```csharp
[NativeTranspile(
    Target = BackendTarget.Cpp,          // Cpp(默认) | Ispc
    UseISPC_MT = false,                  // ISPC task 多线程；仅 Target=Ispc，且仅 IJobParallelFor/IJobFor
    MathLib = IspcMathLib.fast,          // system | fast(默认) | @default；仅 Target=Ispc
    CppMathLib = CppMathLib.@default,    // @default(默认) | fast
    AutoSIMD = AutoSIMD.Disabled,        // Disabled(默认) | Enabled
    MathPrecision = SimdMathPrecision.IEEE)] // IEEE(默认) | Fastest | High
public struct MyJob : IJobParallelFor { … }
```

**后端与选项的兼容性**（写错会被生成器以 error 拦下，不会静默丢弃）：

| 选项 | 约束 | 诊断 |
|---|---|---|
| `Target = Ispc` + `AutoSIMD` | ISPC 不读 AutoSIMD（靠 foreach/gang 向量化） | NT019 |
| 非 Cpp 后端 + `MathPrecision` | 按 job 精度只写进 C++ TU 的 `#define` | NT020 |
| 非 Cpp 后端 + `CppMathLib = fast` | C++ 专用 | NT021 |
| 非 ISPC 后端 + `UseISPC_MT` | ISPC 专用 | NT022 |
| `IJobChunk`/`IJobEntity` + `UseISPC_MT` | 已弃用：chunk 级并行度由调度器跨 chunk 提供，chunk 内再开 ISPC 任务会与外层线程池嵌套（实测死锁且慢 70–80×）。要更多并行度用 `ScheduleWithWorkerCapAndRangeSize` 切 range | NT038 / NT037 |

| `IJobParallelForBatch` | 仅 Cpp 且不带 AutoSIMD | NT025 |
| `AutoSIMD = Enabled` + C++ `IJobParallelFor` / `IJobFor` | AutoSIMD 先试 straight-line 批 lowering，拒绝后试 control-flow 批 lowering（`while`/`do` 等）；都不行才标量 | 无 |
| `AutoSIMD = Enabled` + `IJob` / 静态数组循环 | AutoSIMD 自动选择 control-flow lowering；`IJob` 递归扫描 Block/`if` 分支及外层 `for`/`while`/`do` 体内的局部循环并保留其余标量语句；静态方法可递归向量化多语句局部循环，并尝试静态整数求和与 straight-line 静态循环（别名/依赖/共享写入安全条件满足时）；其余标量 | 无 |
| `AutoSIMD = Enabled` + `IJobEntity` | 标量实体入口，应改用 `AutoSIMD.Disabled` | **NT031**（error） |
| `AutoSIMD = Enabled` + `IJobChunk` | AutoSIMD 自动向量化普通 Chunk；显式访问 `ChunkEnabledMask` 时用 `AutoSIMD.Disabled` | 显式掩码时 **NT031**（error） |

`MathPrecision` 作用于 AutoSIMD 向量体及标量余量，`Fastest` / `High` / `IEEE` 按 job 精度档选择。已接入 float 三角、双曲、指数/对数（含带底数 `Log`）、`Pow`/`Atan2`、`Sqrt`/`Abs`/`Round`/`Truncate`/`Floor`/`Ceiling`，以及 double 向量 `Sin`/`Cos`/`Tan`/`Exp`/`Log`/`Log10`/`Sqrt`/`Pow`/`Atan2`。`Math.Sign` 的 int 向量已支持；float/double `Sign` 在静态 straight-line、批入口、IJob、Chunk 直接数组源上以 NaN 预扫描向量化；`IEEERemainder`（double/float）已支持；直接 `Math.Abs` 的 sbyte/short/int32 按 MinValue 预扫描支持。剩余回退边界包括部分 double 取整/舍入、部分未后缀 double 字面量混合、部分 pair 混合运算及未证明安全的形态，完整清单以 [AutoSIMD-Design](AutoSIMD-Design.md) 的「标量回退边界」为准。`float2`/`int2`/`uint2` pair 数组 gather、运算与构造写回、独立写入 overlap-tail、同数组读改写标量尾的安全边界见 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md)。

`float2`/`int2`/`uint2` 的 C++ 数学镜像已补齐 C# `Mathematics` 的 `float2` `%`/`%=`/`++`/`--`、`int2` `/`/`%`/一元 `+`/标量与 pair 复合赋值/`++`/`--`、`uint2` `/`/`%`/复合赋值/`++`/`--`，以及 `math.asuint`（转译器已在 `NativeApiSurface` 映射 `EntJoy.Mathematics.math.asuint`）。`math.hash(float2/int2)` 也已由 `NativeApiSurface` 映射并由 `NativeMath.h` 提供 C++ 镜像（含 `hashFloatToUint` 对齐 .NET x64 float→uint 转换）；含 varying 实参调用按标量回退，不进入向量化。

数值精度：`Fastest` / `High` 的向量数学使用平台近似内核，不保证与标量 libm 逐位一致；`IEEE` 使用逐 lane libm，仍可能因 FMA 融合、运算/归约顺序不同产生末位差异。整数、比较、掩码和整数求和按现有原生 fixture 做逐位对照；浮点数学和归约按 fixture 容差验证，不构成全局误差上界。若要求与标量逐位一致，使用 `AutoSIMD.Disabled` 或对关键计算做 bitwise 验证；需要严格数学精度时显式使用 `MathPrecision = SimdMathPrecision.IEEE`。

整数 `/`、`%` 的 C++ 后端在标量与标量回退路径检查除零与 `INT_MIN / -1`，在 `Complete()` 处抛出 `DivideByZeroException` / `OverflowException`；AutoSIMD 仅对可证明安全的编译期常量除数保持向量化，其余形状退回带守卫的标量路径。`ISPC` 后端不提供该异常语义，仍按宿主算术语义执行（详见 [运行时契约](Runtime-Contracts-and-Known-Limitations.md#已知设计限制不是实现性-bug)）。

AutoSIMD 的归约、掩码分支与循环 lowering 见 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md)。所有入口共用一个 AutoSIMD 请求与统一 provenance（`// AutoSIMD: vectorized`），内部 lowering 策略由形态自动选择，不是版本。

### 2.4 混合 ECS 与 native

`[NativeTranspile]` 的作业通过生成绑定调度。对应的生成模块可用时执行原生内核，模块不可用时由已生成的托管适配器调用同一份 `Execute`。缺少托管适配器的入口会明确报错。未标记的 `IJobChunk` 和 `IJobEntity` 使用托管执行体。`JobScheduler.IsNative` 描述调度器，`NativeJobScheduler.CanUseTranspiledJobs` 和 `CanUseIspcJobs` 描述生成内核的可用性。

通过普通调度 API 提交依赖，完成作业后再读取输出。需要跨块随机读取时，使用 [实体定位示例](../../samples/EntJoySample/10_EntityNativeLookup/EntityLookupExample.cs) 中的 `NativeEntityLookup`，并在结构变更后重新获取视图。

---

## 3. 怎么配

### 3.1 MSBuild 属性

| 属性 | 作用 | 谁来设 |
|---|---|---|
| `EntJoyNativeDllDir` | 原生目录：源码模式 = `src\NativeDll`（含头 + `tasksys.cpp`）；包模式 = 包内 `build\native\`（头 + `tasksys.cpp` + `NativeDll.lib`） | 共享 props 自动设；手写接线时自己设 |
| `EntJoyPrebuiltNativeDir` | **非空即进入 prebuilt-native 模式**：不编译 NativeDll，改为链接该目录下的 `NativeDll.lib` | 包模式由 props 设；源码模式留空 |
| `EnableNativeCompile` | `false` 时跳过 CMake 原生编译（只生成 C++，不编 native） | 需要快速构建/CI 分阶段时手动传 |
| `EntJoyConsumeMode` / `EntJoyIsPrebuiltNative` | 由 props 按文件位置自动判定（仓库内=Source，包内=Package） | 一般不用手设 |
| `EntJoyLto` | `-p:EntJoyLto=1` 给 `NativeTranspiled` 开 LTO（默认关） | 需要时手动传 |
| `EntJoyKernelO2` | `-p:EntJoyKernelO2=1` 关闭 ClangCL 的附加 `-O3`（默认追加） | 需要时手动传 |
| `EntJoyMsvcExtraFlags` | `-p:EntJoyMsvcExtraFlags=<flags>` 追加额外编译参数（实验用；clang-cl 对 MSVC 专属开关可能静默忽略） | 需要时手动传 |
| `EntJoyDumpBindings` | `-p:EntJoyDumpBindings=<path>` 把生成的绑定源码落盘（默认不写） | 需要时手动传 |

> ⚠ **必须声明 `CompilerVisibleProperty`**：生成器通过 `build_property.*` 读上述属性，
> 手写接线时要加 `<CompilerVisibleProperty Include="EntJoyNativeDllDir" />`（prebuilt 模式再加
> `<CompilerVisibleProperty Include="EntJoyPrebuiltNativeDir" />`），否则属性对生成器不可见 —— 症状是
> "生成的 CMakeLists 没变 / 走了仓库探测回退路径"。

包内 `buildTransitive/EntJoy.Jobs.props|targets` 已经把这些全部接好（含上面四个原生构建属性）：`UsingTask`、`CompilerVisibleProperty`、
CMake 编译目标、以及把 `NativeDll.dll`/`NativeTranspiled.dll` 复制到输出目录。

### 3.2 C# 侧安全宏（与 native 无关，但常一起配）

`EntJoy.Collections` 在 **Debug** 定义 `ENTJOY_SAFETY`，在 **Release** 定义 `ENTJOY_SAFETY_BOUNDS`。两者启用同一组安全检查，并使用相同的容器布局。Debug 额外记录分配调用栈。基准测试可以用 `-p:DefineConstants=` 关闭宏控制的检查。

### 3.3 生成的 CMake 可配选项

生成目录下的 `CMakeLists.txt` 提供以下选项。

| 选项 | 取值 | 默认 |
|---|---|---|
| `NATIVE_SIMD_LEVEL` | `AUTO` / `AVX2` / `AVX` / `SSE4` / `NEON` / `SCALAR` | `AUTO`（x86_64→AVX2，arm64→NEON） |
| `NATIVE_SIMD_MATH_PRECISION` | `1` Fastest / `2` High / `3` IEEE | `1` |

正常构建由 MSBuild 自动调用 CMake。手动配置可以执行 `cmake -S <生成目录> -B build -DNATIVE_SIMD_LEVEL=AVX2`，或使用生成目录中的 `run_clangcl.bat`。

### 3.4 产物与目录布局

默认生成目录为 `$(IntermediateOutputPath)/n<构建输入哈希>`。项目、配置、目标框架、RID 和条件编译符号等输入参与目录选择。排查生成代码时，可从构建输出中的 `Checking native code directory` 找到本次目录。也可设置 `EntJoyNativeCodeGenDir`，路径末尾须带目录分隔符。

```
<项目>/
├─ obj/<Cfg>/<TFM>/n<hash>/             # 默认 MSBuild 生成目录，随中间产物重建
│  ├─ SharpNative_Job_*.cpp             # 每个 job 一个 TU：唯一 *_Execute 入口，局部上下文镜像
│  ├─ SharpNative_*.h / *.cpp           # 静态方法入口（dllexport）与内联 helper（static inline）
│  ├─ <类型>.h / *.ispc                 # 用户结构体定义（ISPC 侧仅 Target=Ispc）
│  ├─ *.ispc (+ *_ispc.h)               # 仅 Target=Ispc：job 的 ISPC 源与 wrapper
│  ├─ CMakeLists.txt                    # 原生编译工程（源模式编 NativeDll+NativeTranspiled；prebuilt 模式只编后者）
│  ├─ run_clangcl.bat                   # 手动编译脚本（ISPC 由 CMakeLists 的规则统一驱动）
│  ├─ generator.stamp                   # 生成器内容哈希（陈旧门控用）
│  ├─ native_compile.hash               # 原生依赖内容哈希（增量跳过 CMake 用）
│  └─ build/Release/                    # NativeDll.dll + NativeTranspiled.dll
└─ bin/<Cfg>/<TFM>/                     # 运行时 DLL 和布局清单
```

包模式下的对应位置（`EntJoy.Jobs` 包内）：

```
runtimes/win-x64/native/NativeDll.dll     # x64 运行时（纯托管消费者零工具链）
runtimes/win-arm64/native/NativeDll.dll   # ARM64 运行时（发布时由 -PackArm64 打入）
build/native/                             # 链接套件：x64 NativeDll.lib + *.h + tasksys.cpp
build/native/arm64/NativeDll.lib          # ARM64 导入库（随 -PackArm64 打入）
tools/NativeTranspiler.dll                # 分析器（由 props 显式 <Analyzer Include> 挂一次）
tools/NativeTranspiler.Tasks.dll          # MSBuild 任务
buildTransitive/EntJoy.Jobs.props|targets # 接线：UsingTask + 编译目标 + DLL 复制
```

### 3.5 工具链要求

| 场景 | 需要 |
|---|---|
| 纯 C#（不写 `[NativeTranspile]`） | .NET 9 SDK（仓库根 `global.json` 固定；目标框架 `net8.0`） |
| `[NativeTranspile(Target = Cpp)]` | + CMake、MSVC（或 VS 自带 ClangCL；缺 ClangCL 自动回退 MSVC） |
| `[NativeTranspile(Target = Ispc)]` | + Intel ISPC 在 `PATH`；**缺 ISPC 时 ISPC 后端的 job 会链接失败**（不会静默降级） |

平台：原生包与工具链当前支持 **win-x64** 与 **win-arm64**（ARM64 由 CI `nuget-consumer-arm64` 作业实测）；托管路径在 Windows / Linux 由 CI 覆盖。

原生 ABI：`NativeDll` 调度器 ABI **7**、`NativeTranspiled` 内核 ABI **10**（ABI 7 的分配器回调携带 `alignment` 与 owner token，内核 ABI 10 与之配套）。混用旧 DLL/旧内核/旧托管程序集时加载器会拒绝；升级请整体替换。

---

### 3.6 原生直调与"注册时机"（自动 / 手动）——**AOT 友好**

带 `[NativeTranspile]` 的 job 被调度时只有**一条**提交路径：`AllocContextFor` 分配上下文 →
托管 thunk → 原生内核。生成扩展 `job.Schedule(...)` 直接持有该 job 的入口函数指针，
泛型 `JobScheduler.Schedule<T>` 走同一套 thunk，两者没有分叉。

生成代码仍需在**首次调度前**把两类表登记好，由 `NativeExports.EnsureNativeJobRegistrations()` 完成：

| 登记项 | 作用 |
|---|---|
| `RegisterJobFieldWriter` | 每 job 的逐字段 ctx 写入器，chunk 路径 `CreateChunkContextBlock` 按它填上下文 |
| `BindNativeJobBatchName` | 把 `ENTJOY_JOB_BATCH_BY_NAME` 里按 job 名登记的批表槽位绑到该 job 实际的派发指针 |

| 方式 | 怎么做 | 适用 |
|---|---|---|
| **自动（默认，推荐）** | **什么都不用做**。该方法标了 `[ModuleInitializer]`，程序集加载即调用一次 | 绝大多数项目（含 AOT：转译器只在目标框架**存在**该特性时才发射它） |
| **手动（兜底 / 需要确定性顺序）** | 在启动处显式调用一次<br>`NativeTranspiler.Bindings.NativeExports.EnsureNativeJobRegistrations();` | ① 目标框架无 `[ModuleInitializerAttribute]`（如 `netstandard2.x` / `net472`）；② IL2CPP/裁剪下要自己控制时机 |

- **幂等**：按 `DelegateCacheGeneration` 去重，同一代次重复调用是空操作；换句柄后框架通过重载回调重跑本方法。
- **怎么确认真的生效**：`ENTJOY_DIAG_NATIVE_BIND=1` 时 stderr 上会有自证横幅
  ```
  [NATIVEJOB] batch-by-name binding: wired (name = managed Type.Name -> the exact dispatch function pointer)
  [NATIVEJOB] batch-by-name bound: <JobName> -> 0x<ptr> (ENTJOY_JOB_BATCH_BY_NAME entry)
  ```
  没有设 `ENTJOY_JOB_BATCH_BY_NAME` 时只出现第一条，属正常（没有需要绑的槽位）。
- **AOT / IL2CPP 说明（为什么这个设计是 AOT 友好的）**：
  1. **无反射**：注册走 `typeof(T)` 的静态泛型缓存与字典，不用 `MakeGenericType` / `Activator` / `Assembly.GetTypes`；
  2. **无泛型实例化爆炸**：只在已编译的泛型形参上做查表；
  3. **delegate 生根**：交给原生调用的函数指针来自 `static readonly` 字段（`Marshal.GetFunctionPointerForDelegate` 的经典坑是委托被 GC 回收 ⇒ 这里被静态根引用）；
  4. **`[ModuleInitializer]` 是可选增强**：它在目标框架存在时才发射，且**手动入口始终存在** ⇒ AOT/裁剪场景不依赖它。
- **上下文复用**：转译数组 Job 的上下文使用原生线程本地缓存与共享池，超出池范围时使用原生分配。长度头占两个指针宽度，返回地址保留分配器对齐；原生内核和上下文归还均通过原生函数指针执行。
- **任务描述符复用**：单任务描述符随原生完成状态持有；并行令牌描述符随批次存储持有，在全部令牌退役后复用。普通单任务与单区间提交直接保存函数指针、上下文和完成状态。
- **逐索引与显式批次**：`IJobParallelFor` 的入口可合并连续认领区间，保持每个 `Execute(index)` 恰好执行一次；`IJobParallelForBatch` 保留每批的起点与长度。
- **完成状态**：阻塞等待、异常和多重延续数据按需创建并随状态池复用；普通完成只通知实际存在的等待结构。
- **句柄回收**：Native 句柄使用固定地址的所有权槽位和代次。显式 `Complete` 或 `Release` 回收所有权；预热后的原生调度、复用输入数组的合并及完成路径保持零托管堆分配。
- **上下文池**：总请求按 64 字节容量档取满足请求的最小桶，1–4096 字节可池化，较大请求直接分配。Job 上下文的 `2×IntPtr.Size` 前缀计入总请求；原生与 C# 回退使用相同分类。这些数值是池容量参数。
- **复制提交**：普通 Job 的已知字段布局不超过 1 KiB 时，生成方法在栈上暂存载荷，原生调用内复制并持有副本；大上下文使用原租用路径。源载荷只在调用期间借用，依赖/完成契约保持一致；旧 DLL 缺少复制入口时自动回退。原生 Job 的 `Execute` 使用块函数体。
- **并行参与者**：原生并行批在预留固定容量描述符后先发布一个参与令牌，执行者依据全局工作供给与本批剩余工作补充参与者，数量受既有上限约束；预留失败使用池任务兜底。子令牌先记入在飞计数再入队，tile 与显式 Batch 边界保持各自契约。令牌数量、每次认领 tile 数和物理 chunk 容量相互独立。

---

## 4. 排错速查

| 症状 | 先看什么 |
|---|---|
| `error CS0234/CS0246: EntJoy.ECS / World / ChunkJobData 不存在` | 这是"生成物耦合 ECS 但项目没引用 ECS"。看是否有 **NT030** warning 指名了具体泄漏符号；若只是你自己用了 ECS 类 job，则 `PackageReference EntJoy.ECS` / 加 `ProjectReference` |
| 构建失败并报 `silently-degraded` / `__ENTJOY_UNSUPPORTED_*` | job 体内用了未支持的构造（如 `checked { }`）。报错含文件与行号；改成支持写法或换 job 边界 |
| `Native output missing (NativeTranspiled.dll)` 后 CMake 失败 | 看是否有 CMake/MSVC 错误；ISPC job 需要 `ispc` 在 `PATH` |
| 需要强制重新生成原生代码 | 删除对应配置的中间输出目录 `obj/<Cfg>` 后重新构建。使用自定义生成目录时，清除该目录下的生成产物后重新构建。 |
| 生成的 CMakeLists 路径不对/没更新 | 检查 `CompilerVisibleProperty` 是否声明了 `EntJoyNativeDllDir`（§3.1 的坑） |
| 数组 job 的 `Schedule_*` 找不到 `world` 参数 | 数组 job 无 World 概念；多 World 只对 ECS 类 job 有意义（§2.2） |
| job 标了 `[NativeTranspile]` 但性能像托管 | 看 stderr 有没有 `[NATIVEJOB] first native direct-dispatch: <Job>`：**没有**说明注册晚于首次调度（AOT/裁剪下常见）⇒ 在启动处显式调 `NativeExports.EnsureNativeJobRegistrations()`（§3.6） |
| `netstandard2.x` / `net472` 消费者报 `CS0246: ModuleInitializer` | 生成器已做特性探测、不该出现；若出现说明版本不匹配（升级 `NativeTranspiler`），临时可在启动处改用手动注册（§3.6） |

诊断编号全集与严重性见 [NativeTranspiler：边界、诊断与回归防线](NativeTranspiler-Boundaries-and-Diagnostics.md#diagnostics)。

---

## 5. 最小可运行参考

| 目标 | 看这个 |
|---|---|
| 只写 native job，不引用 ECS | `tests/NuGetJobsConsumer`（`PackageReference EntJoy.Jobs`，4 种数组形态 parity） |
| ECS + native（chunk / entity / 数组） | `tests/NuGetConsumer`（`PackageReference EntJoy.ECS`，原生 vs 托管成对断言） |
| 生成器回归夹具（含负向门控） | `tools/NativeTranspilerFixture`（`dotnet run` + `negative-check.ps1`） |
| ISPC / AutoSIMD 对照 | `tools/NativeTranspilerFixture`（`-p:FixtureIspc=true`，见 [ISPC 转译](ISPC-Translation.md)） |
| 全部原生 Job 形态的调度与原生定位 | 参考源码：[调度示例](../../samples/EntJoySample/17_NativeJobScheduling/NativeJobSchedulingSample.cs) · [定位示例](../../samples/EntJoySample/10_EntityNativeLookup/EntityLookupExample.cs)（当前为注释状态，不参与样例构建） |
| 一键验证包消费链路 | `powershell -File tests\NuGetConsumer\run.ps1` |

## 提交与执行的当前约定

- 首次提交自动启动调度器。需要配置工作线程、认领和诊断时，在首次提交前调用 `JobScheduler.Initialize(JobConfig)`。
- `Schedule` 返回可作为依赖的句柄，`Run` 在当前调用中同步完成。依赖方的 `Complete()` 只传播其自身的作业异常，需要观察上游异常时也完成上游句柄。
- 使用 `NativeJobScheduler.Report()` 显式输出原生运行时装载信息与调度统计。

## 原生模块热重载

将宿主和待替换的 `NativeTranspiled` 构建输出放在不同目录。用 `NativeHotReloadWatcher.Start()` 监视构建目录，在上一批作业 `Complete()` 后调用 `TryProcessPending(...)`。通过 `NativeReloadResult.Outcome` 和 `Message` 显示换入结果，成功时 `Generation` 反映绑定缓存的代次。候选库须通过 ABI、组件布局和导出绑定校验。退出时释放 watcher。

导出生命周期：成功换入后旧 `NativeTranspiled` 模块始终被释放。`NativeJobScheduler.GetNativeExportPtr`（或生成绑定内的裸入口指针）只在当前模块代次内有效，**不得跨重载缓存**；需要跨作用域使用时通过 `EnterNativeExports` / `NativeExportSlot.GetScoped` 获取作用域指针，仅探测导出是否存在用无副作用的 `TryGetNativeExportPtr`。

宿主与内核参考源码见 [热重载参考](../../samples/EntJoySample/12_HotReload)（当前为注释状态），自动验收见 [HotReload.Tests](../../tests/HotReload.Tests)。
