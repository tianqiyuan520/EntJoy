# EntJoy.ECS.SourceGenerator

Roslyn 增量生成器，目标框架 `netstandard2.0`。所有类型命名空间保持 `EntJoy.ECS.SourceGenerator`；目录只表达职责，不改变消费者引用方式。

仓库运行库、构建工具、原生链与目录的完整关系见[EntJoy 架构地图](../../docs/public/Architecture-and-Project-Layout.md)。

## 目录

| 目录 | 职责 | 文件 |
|---|---|---|
| `Core/` | 复合入口、配置、扫描与共享发射工具 | `ECSSourceGenerator`、`Config`、`ArityScan`、`TupleQuerySyntax`、`GeneratedCode`、`GeneratorTypeFacts` |
| `TupleBatches/` | `EntityManager` 多组件随机访问与 `EntityQuery` 异质批次 | 内/外生成器各一份，共享 `MultiComponentTupleTemplates` |
| `QueryTuples/` | `World.Query`、`World.QueryChunks`、`QueryBuilder.WithAll` 多泛型族 | 三个族各有内生成器、外生成器、共享模板 |
| `Jobs/` | `IJobEntity` 声明式查询属性与适配器 | `IJobEntitySourceGenerator` 的核心管线、验证、候选发现、代码生成、声明重载与内联重写器六个 partial 文件；`JobQueryFilters` |
| `Components/` | 组件元数据、生命周期、Dispose、关系槽与 `[ECSComponent]` | `ComponentMetaSourceGenerator` 的入口、布局清单、字段分析、候选发现、发射五个 partial 文件；其余四个生成器 |
| `Systems/` | System 注册与 `[Reactive]` 分析 | `SystemRegistrationSourceGenerator`、`ReactiveSystemSourceGenerator` |

新增 `.cs` 文件必须放到对应职责目录；根目录只保留工程与发布元数据。架构守卫测试固定当前清单元数据，新增或移动文件时同步测试和本表。

## 内外分工

`Core/ECSSourceGenerator.cs` 是唯一复合注册点。`TupleBatches/` 和 `QueryTuples/` 的生成器按编译角色成对存在：

- `Internal*SourceGenerator`：仅在当前程序集自己定义 ECS 库类型时发射普通成员或 public 类型；直接访问库内部实现。
- `External*SourceGenerator`：仅在消费方引用已编译 ECS 库时，扫描显式泛型调用点并生成 `internal` 或 `ref` 扩展；不得冒充已编译类型的 partial 成员。
- `*Templates`：纯 C# 文本模板类，不实现 `IIncrementalGenerator`、不注册管线、不判断编译角色。

| 族 | 库内直接生成 | 消费方按需生成 |
|---|---:|---:|
| 多组件随机访问 / 异质 Query 批次 | 2–16 元 | >16 元 |
| `World.Query` / `World.QueryChunks` | Query 1–16 元；Chunk 3–16 元 | >16 元 |
| `QueryBuilder.WithAll` | 3–16 元实例重载 | >16 元 `ref` 扩展 |

库内阈值是编译期预生成边界，不是调用者宽度上限。更高元数的消费方显式泛型调用由外生成器按实际元数生成；方法组、反射或动态调用不会触发生成。

## 职责约束

- 内生成器不得扫描消费方调用；外生成器不得输出 partial 库成员。
- 模板类不得加入 `Initialize`、`CompilationProvider`、`SyntaxProvider` 或任何状态。
- 多组件读取、写入与异质 Query 的控制流分别位于手写的 `EntityManager.MultiComponent.cs` 与 `EntityQuery.MultiComponent.cs`；模板只发薄入口和按元数展开的 `MultiComponentAccessor{n}`（类型表 + Writer + 实体 Reader）及 Query 列指针 Reader，不复制运行时控制流。
- 新增生成器必须在 `ECSSourceGenerator` 注册并添加行为/形态测试；移动文件后运行 `SourceGeneratorArchitectureTests`。
- 不改变生成物名称、可见性或语言版本，除非在契约与迁移交接中明确记录。
- 生成的公共接口与失败语义在 `docs/public/Runtime-Contracts-and-Known-Limitations.md` 登记；详细使用说明见 [多组件元组与异质 Query 批次](../../docs/public/MultiComponentTuples-and-QueryBatches.md)。

### Jobs 的 partial 分工

`Jobs/IJobEntitySourceGenerator*.cs` 共六个 partial：根文件保留诊断、增量入口与候选状态；`Validation` 检查只读参数写入，`Discovery` 做候选与语义分析，`Emission` 生成主适配器，`Overloads` 生成声明式调用入口，`InlineBodyRewriter` 只负责 Execute 方法体的语法重写。它们是同一个生成器，不能拆成多个 `IIncrementalGenerator` 注册。

### Components 中元数据生成器的 partial 分工

`Components/ComponentMetaSourceGenerator*.cs` 共五个 partial：根文件保留增量入口与结果类型；`LayoutManifest` 只在内容变化时写布局清单，`FieldAnalysis` 展开字段并计算布局哈希，`Discovery` 把候选语法绑定为组件元数据，`Emission` 只发射组件元数据。五个 partial 共同构成一个 `IIncrementalGenerator`。

## 验证

```powershell
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj -c Debug --no-restore --filter "FullyQualifiedName~Generator|FullyQualifiedName~SplitQueryTupleGeneratorTests"
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj -c Debug --no-restore
```

生成器工程被 ECS 包作为 Analyzer 分发。修改模板后至少验证 ECS 完整 Debug/Release、NativeTranspiler Debug/Release 与 Analyzer 套件。
