# EntJoy 架构地图与项目布局

本文说明仓库当前实际的项目依赖、构建期工具与运行时边界。使用方法看[根 README](../../README.md)，ECS API 边界看[运行时契约](Runtime-Contracts-and-Known-Limitations.md)。

## 先看全图

四个运行时库沿同一条依赖链向上组合：

```text
EntJoy.Mathematics
        ↑
EntJoy.Collections
        ↑
EntJoy.Jobs ──── 构建期挂接 ──▶ NativeTranspiler（Roslyn 生成器）
        ↑                         NativeTranspiler.Tasks（MSBuild 任务）
EntJoy.ECS                          NativeDll（C++ 原生运行时）
        │
        └── 构建期 Analyzer ──▶ EntJoy.ECS.SourceGenerator
```

`↑` 表示“被依赖”：`ECS` 使用 `Jobs`，`Jobs` 使用 `Collections`，`Collections` 使用 `Mathematics`。图中 Roslyn 生成器、MSBuild 任务和 C++ 原生库属于构建/执行工具链，不是 C# 运行库的程序集引用。

## 可发布运行库

版本统一由 [src/Directory.Build.props](../../src/Directory.Build.props) 管理，当前 `1.1.0`（`SharedBlob<T>.Value` 自 1.0.3 起按值返回；1.1.0 的整数异常映射、访问令牌、快照预算与确定性浮点选项见运行时契约与 [Gates-and-Flags](Gates-and-Flags.md)）。只有这四个工程显式可打包：

| 工程 | 运行时职责 | 直接依赖 | 用户如何获得 |
|---|---|---|---|
| [EntJoy.Mathematics](../../src/EntJoy.Mathematics/README.md) | 数学类型与底层数值辅助 | 无 | NuGet `EntJoy.Mathematics` |
| [EntJoy.Collections](../../src/EntJoy.Collections/README.md) | Native 容器（含 NativeReference、NativeHashMap、NativeHashSet、NativeQueue、NativeRingQueue）、分配器、借用与安全检查 | `Mathematics` | NuGet `EntJoy.Collections` |
| [EntJoy.Jobs](../../src/EntJoy.Jobs/README.md) | 调度器、JobHandle、依赖执行与构建接线 | `Collections`；构建期挂接 `NativeTranspiler`、`NativeTranspiler.Tasks` | NuGet `EntJoy.Jobs`；同时携带原生制品和构建工具 |
| [EntJoy.ECS](../../src/EntJoy.ECS/README.md) | 实体、组件、Archetype/Chunk、查询、System、ECS Job、关系、观察者、快照 | `Collections`、`Jobs`；构建期 Analyzer `EntJoy.ECS.SourceGenerator` | NuGet `EntJoy.ECS`；安装它即可获得 ECS 生成能力 |

`EntJoy.ECS.SourceGenerator` 的工程引用带 `OutputItemType="Analyzer"`、`ReferenceOutputAssembly="false"`、`PrivateAssets="all"`：它只在编译及打包时工作，不会成为游戏进程的运行时依赖。ECS NuGet 的 `analyzers/dotnet/cs/` 只有这一个 DLL。

`EntJoy.Jobs` 源码按职责分组：`Contracts/` 放 Job 接口、句柄、调度策略与配置，`Scheduling/` 放调度入口、扩展与批量作用域，`Diagnostics/` 放 Profiler 与 C# 阶段诊断，`Managed/`、`Native/` 分别放托管与原生调度实现；命名空间保持 `EntJoy.JobSystem`。

## 构建期与原生工具

| 目录 | 类型 | 何时运行 | 产物/作用 |
|---|---|---|---|
| [EntJoy.ECS.SourceGenerator](../../src/EntJoy.ECS.SourceGenerator/README.md) | Roslyn 增量生成器，`netstandard2.0` | ECS 库或消费方程序集编译时 | 生成组件元数据、生命周期、查询/元组重载、EntityManager/Query 成员、注册代码；职责见该工程 README |
| [NativeTranspiler](../../src/NativeTranspiler/NativeTranspiler.csproj) | Roslyn 生成器/分析器，`netstandard2.0` | 编译含原生 Job 的消费方时 | 将受支持 C# Job 翻译为 C++/ISPC，并生成绑定、诊断 |
| [NativeTranspiler.Tasks](../../src/NativeTranspiler.Tasks/NativeTranspiler.Tasks.csproj) | MSBuild 任务库，`netstandard2.0` | 构建触发原生编译时 | 运行转译结果的原生编译与产物接线 |
| [NativeDll](../../src/NativeDll) | C++ 原生动态库；由 [NativeDllCore](../../tools/NativeDllCore) / 原生套件的 CMake 构建 | CMake/原生编译 | 原生任务调度运行时；原生 Job 通过转译绑定链接它 |
| [Shared/Analyzer](../../src/Shared/Analyzer) | 两个链接源码文件，不是独立工程 | 编入上述 Roslyn 工具时 | 共享 Execute 重载选择与 Job 标识辅助 |

`EntJoy.Jobs` 的 [MSBuild props](../../src/EntJoy.Jobs/msbuild/EntJoy.Jobs.props) 与 [targets](../../src/EntJoy.Jobs/msbuild/EntJoy.Jobs.targets) 同时服务仓库源码消费与 NuGet 包消费：

- Source 模式：Roslyn 工具和任务来自仓库工程，原生库由 `src/NativeDll` 与本地工具链构建。
- Package 模式：分析器、任务、头文件、库和预编译 `NativeDll` 从 package 自带资产取得。
- 构建期选项（`EntJoyLto`、`EntJoyKernelO2`、`EntJoyMsvcExtraFlags`、`EntJoyDumpBindings`、`EntJoyDeterministicFloatingPoint`）由 props 的 `CompilerVisibleProperty` 暴露给生成器，用 `-p:` 传入；详见 [Gates-and-Flags](Gates-and-Flags.md) 的 E 节。
- 普通托管 Job 不需要原生编译；原生运行时不可用时，受支持路径可回退托管调度。需要原生内核的转译 Job 才依赖原生编译和 `NativeDll`。

NativeTranspiler 的详细目录与职责见 [NativeTranspiler README](../../src/NativeTranspiler/README.md)：`Generation/` 放生成器入口/上下文/编排/CMake，`Ast/` 放语句/表达式基础翻译，`Cpp/`（`Jobs/` 放 Job 生成器）与 `Ispc/`（`Generator/` 放生成器、`Statements/` 放语句翻译）放两套后端，`Simd/`（`ControlFlow/`、`StraightLine/`，后者分 `Rules/` 与 `Generation/`）放 AutoSIMD，`Common/` 根级放跨后端共享内核；功能强相关的绑定、校验、SIMD 共享模型、编解码与数值规则分别归在 `Common/Bindings/`、`Common/Validation/`、`Common/SimdSupport/`、`Common/Codegen/`、`Common/Numeric/`。生成管线依赖各能力模块，能力模块不反向引用生成入口；目录表达维护归属，现有内部/公开命名空间保持不变。

## ECS 代码是怎样生成的

ECS 的 C# 工程同时包含手写源码、库内预生成结果与消费方按需生成结果：

1. 编译 ECS 库时，`ECSSourceGenerator` 注册内部生成器。它们只针对该库输出公共成员和类型，最终编译进 `EntJoy.ECS.dll`。例如多组件/异质 Query 批次直接生成 2–16 元。
2. 消费方引用 ECS 编译时，外部生成器只扫描消费方自己的显式泛型调用，生成消费方程序集内的 `internal` 或 `ref` 扩展。超过 16 元的批量元组与 Query 元组走这条路径，不修改已编译的 ECS 类型。
3. 四族元组生成器各自有 `Internal*`、`External*` 与 `*Templates`；模板不是 `IIncrementalGenerator`。完整职责表与阈值见[多组件元组与异质 Query 批次](MultiComponentTuples-and-QueryBatches.md)。
4. `Jobs/IJobEntitySourceGenerator` 与 `Components/ComponentMetaSourceGenerator` 是单一生成器拆出的多个 `partial` 职责文件，不是多个管线注册。详见 [SourceGenerator README](../../src/EntJoy.ECS.SourceGenerator/README.md)。

跨程序集 `partial` 不成立，因此库内直接成员和消费方扩展是两种明确角色，而非同一生成器的随意分支。

ECS 内部的状态所有权、Job/查询借用/结构修改的同步边界与子系统修改定位见[ECS 状态与职责地图](ECS-State-and-Ownership-Map.md)。

## 仓库目录

| 路径 | 内容 | 维护边界 |
|---|---|---|
| `src/` | 生产运行库、生成器、原生任务与原生库 | 公共 API/包行为修改必须带测试与契约更新 |
| `tests/` | 单元、集成、生成器形态、NativeTranspiler、包消费、文档链接检查 | 核心项目在解决方案；其余按专题用具体 csproj 或工作流脚本运行 |
| `samples/EntJoySample/` | 26 个编号目录与统一导航 | 可运行入口（04、18、19、25、26）由 CI 构建并运行；其余目录当前为注释状态的参考源码，不参与构建 |
| `samples/Godot/` | Godot 接入壳 | 渲染引擎适配不属于 ECS 运行时；CI 使用 Godot 4.4.1 .NET 构建并做 headless 导入/冒烟 |
| [`tools/`](../../tools/README.md) | 基准、原生夹具、压力测试、探针、E2E 与性能守卫 | 有单独的目录导览，标明长期 CI 工具、手动对照与本地专属脚手架；不全是产品代码 |
| `docs/public/` | 当前使用指南与契约，随根仓库跟踪 | 链接检查覆盖当前入口；说明“现在怎样使用/保证什么” |
| `docs/` 其他文件 | 阶段交接、设计记录、审计与归档，位于独立 docs 仓库 | 保留历史证据；当前实现以 `public/` 为准，历史命令不保证仍可运行 |
| `.github/workflows/` | CI、发布与门禁 | 构建命令和验收矩阵的权威入口 |
| `artifacts/`、`bin/`、`obj/` | 本地产物、构建结果与验证日志，默认忽略 | 不作为源码或契约；不要手工修改生成 DLL |

`EntJoy.sln` 是常用开发入口，但不等同于“全部工程”：它聚合生产工程、`EntJoySample` 与 `HotReload.Tests`；`samples/Godot` 使用自己的 `Godot.sln`（需还原 `Godot.NET.Sdk`），不在根 `EntJoy.sln` 中，由 `godot-sample` CI 作业构建并做 headless 导入/冒烟。原生库与其余测试/夹具用 CMake 或各自 csproj/脚本独立构建，避免把每个实验都塞进默认解决方案。

## 修改时从哪里入手

| 想改什么 | 首选位置 | 必须一起核对 |
|---|---|---|
| ECS 行为或公共 API | `src/EntJoy.ECS/` | 对应运行时契约、ECS 测试、相关示例输出 |
| C# 生成何种代码 | `src/EntJoy.ECS.SourceGenerator/` 对应职责目录 | 生成器形态/编译测试、生成文本是否应保持等价 |
| C# → C++/ISPC 翻译 | `src/NativeTranspiler/` | NativeTranspiler 测试、真实原生夹具 |
| 原生调度/原生符号 | `src/NativeDll/`、`src/EntJoy.Jobs/` | 原生测试、ABI/门禁、NativeTranspiler 回归 |
| 原生构建与包接线 | `src/EntJoy.Jobs/msbuild/`、`.csproj`、`NativeTranspiler.Tasks` | Source/Package 两模式、NuGet 消费测试 |
| 新用法或边界解释 | `docs/public/`；示例放 `samples/EntJoySample/` | 文档链接检查与可运行输出 |

架构约束：

- 运行库不引用 Roslyn 或 MSBuild 实现；这些只在编译/构建期工具中。
- 生成器的内部/外部职责与模板层必须分离；新增或移动生成器文件要同步架构守卫。
- 新增生成物种类的行为验证优先用真实编译与生成文本比较，不只检查字符串片段。
- 结构性重构先按[重构行为基线](Refactor-Behavior-Baseline.md)在父提交采集测试、原生夹具与生成快照；纯拆分要求公共 API、生成物名称与行为不变。
- 历史文档、基准原始记录和 ignored 日志是证据，清理它们需要单独确认，不与当前契约改写混在一起。
