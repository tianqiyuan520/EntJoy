# EntJoy.NativeTranspiler

Roslyn 增量生成器/分析器（`netstandard2.0`），将受支持的 C# Native Job 与 `[NativeTranspile]` 静态函数翻译为 C++ 或 ISPC，并生成托管绑定、导出声明与诊断。

## 目录与职责

| 路径 | 职责 |
|---|---|
| `Analyzer/Generation/` | 生成器入口、上下文、符号发现、发射编排、原生编译接线与 CMake 输出 |
| `Analyzer/Ast/` | 语言无关的语句/表达式翻译基础与求值顺序、副作用判定、数学调用规则 |
| `Analyzer/Cpp/` | C++ 静态函数/语句翻译、指针语义、赋值/成员/调用翻译；`Cpp/Jobs/` 放 Job 生成、上下文 ABI、字段布局与适配器 |
| `Analyzer/Ispc/` | ISPC 公共源、类型映射；`Ispc/Generator/` 放 Job/静态函数、wrapper、helper、容器 ABI 与参数生成，`Ispc/Statements/` 放语句、控制流、事件、uniformity 与表达式 lowering |
| `Analyzer/Simd/` | AutoSIMD 入口、模型、归约与向量类型；`Simd/ControlFlow/` 放控制流/存储/运算符 lowering，`StraightLine/` 放直线 IR、依赖/校验/管线，`StraightLine/Rules/` 放类型/绑定/数学规则，`StraightLine/Generation/` 放打印与循环/外层生成 |
| `Analyzer/Common/` | 跨后端共享的配置、符号/Job 事实、API 映射、属性与循环模型等基础内核 |
| `Analyzer/Common/Codegen/` | 代码写入/缩进、源语法、文本扫描、未支持标记与生成 IO |
| `Analyzer/Common/Numeric/` | 数值设置、C++ 整数语义、字面量格式与 System.Math 调用规则 |
| `Analyzer/Common/Bindings/` | `NativeExports` 托管绑定、P/Invoke/委托、字段写入、调度与 interop 参数生成 |
| `Analyzer/Common/Validation/` | Native Job/方法校验器与诊断描述、JobIntent 检查 |
| `Analyzer/Common/SimdSupport/` | AutoSIMD 共享循环/表达式模型、依赖分析、数学能力、guard/来源与 staged 写入辅助 |
| `NativeTranspiler.csproj`、`AnalyzerReleases.*.md` | 项目引用、共享 Roslyn 源码链接与诊断发布跟踪 |

目录只表示维护归属；现有类型的命名空间保持在 `NativeTranspiler.Analyzer` 与 `NativeTranspiler.Analyzer.Common`。生成器通过 `NativeTranspiler.Tasks` 调用原生 CMake/MSVC，生成物由 `CodeGenIo` 落盘，不把 Roslyn 或 MSBuild 依赖带入运行库。

模块边界按相关性分为两层：`Generation/`、`Cpp/`、`Ispc/`、`Simd/` 与 `Common/Bindings/`、`Common/Validation/`、`Common/SimdSupport/`、`Common/Codegen/`、`Common/Numeric/` 是功能强相关的维护单元；`Common/` 根级是跨后端的弱相关共享内核（配置、符号/Job 事实、API 映射、属性与循环模型），`Ast/` 是共享语言基础。`Generation/` 负责装配各能力模块，能力模块不反向引用生成入口；`Common/` 根级不承载某一后端、绑定、校验或编解码专用流程。

## 修改入口

- 改 C#→C++ / ISPC 语义：先看 `Analyzer/Ast/` 的共享规则，再分别看 `Analyzer/Cpp/` 与 `Analyzer/Ispc/Generator/`、`Analyzer/Ispc/Statements/`；两套后端共用指针翻译层，行为改动必须同时验证两边。
- `CppPointerStatementTranslator` 按核心语句分发、switch/模式匹配（`.Patterns.cs`）与表达式/成员/调用翻译（`.Expressions.cs`）分为三个 partial 文件，三者共同覆盖 C++ 与 ISPC 后端的指针语义。
- `CppChunkStatementTranslator` 将 Chunk 数组翻译与元素别名安全分析（`.Aliases.cs`）分开，别名分析覆盖预扫描、存储身份解析与写回判定。
- `CppJobGenerator.ChunkSimd` 将 Chunk 局部名、组件字段与实体循环重写器放在 `.Rewriters.cs`，主文件保留预处理、staged 写入与生成流程。
- `SimdStraightLine` 按核心状态与入口（`.cs`）、语句与局部状态（`.Statements.cs`）、循环 lowering（`.Loops.cs`）与表达式 lowering（`.Expressions.cs`）分为四个 partial 文件；纯规则仍留在 `Rules/`。
- `SimdControlFlowGenerator` 的 switch 语句与模式翻译位于 `.VaryingSwitch.cs`，switch 表达式与区间覆盖分析位于 `.SwitchExpression.cs`。
- `SimdControlFlowGenerator.Switch.cs` 承载普通 switch 语句翻译；`SimdChunkModel.cs` 放模型与 `TryAnalyze` 入口，`.Analysis.cs` 放实体范围、索引偏移、拷贝与写目标等扫描辅助。
- 改合法性与诊断：从 `Analyzer/Common/Validation/NativeTranspileValidator*.cs` 进入，并更新 `AnalyzerReleases.Unshipped.md` 与文档诊断表。
- 改绑定/ABI：核对 `Analyzer/Common/Bindings/`、各后端参数生成、`NativeDll/include/NativeContainers.h` 与真实原生夹具。
- 改 AutoSIMD：看 `Analyzer/Simd/`、`Analyzer/Simd/ControlFlow/`、`Analyzer/Simd/StraightLine/`（`Rules/`、`Generation/`）及 `Analyzer/Common/SimdSupport/`，以原生夹具对照与生成测试共同验证。

回归入口：`dotnet test tests/NativeTranspiler.Tests/NativeTranspiler.Tests.csproj` 与 `tools/NativeTranspilerFixture` 的 Release 原生夹具；结构拆分前后先按[重构行为基线](../../docs/public/Refactor-Behavior-Baseline.md)采集测试与生成快照，具体命令见[仓库架构地图](../../docs/public/Architecture-and-Project-Layout.md)。
