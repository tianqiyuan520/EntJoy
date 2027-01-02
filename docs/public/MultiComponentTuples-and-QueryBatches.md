# 多组件元组与异质 Query 批次

内生成器 `InternalMultiComponentTupleSourceGenerator` 在 ECS 库编译期生成 `EntityManager` 多组件随机访问与 `EntityQuery` 异质多组件批次；外生成器 `ExternalMultiComponentTupleSourceGenerator` 在消费方编译期生成高于 16 元的扩展方法。调用方使用普通泛型方法，不需要反射、表达式树或运行时动态生成。

可运行示例见 [EntJoySample 26](../../samples/EntJoySample/26_MultiComponentBatch/README.md)；强制校验与失败边界见[运行时契约](Runtime-Contracts-and-Known-Limitations.md)。

## 多组件随机访问

下面的组件类型均实现 `IComponentData`：

```csharp
using var world = new World("tuple-example");
var em = world.EntityManager;
Entity entity = em.NewEntity(typeof(Position), typeof(Velocity), typeof(Health));

// 分离参数写入。
em.Set<Position, Velocity, Health>(entity,
    new Position { X = 10 }, new Velocity { X = 2 }, new Health { Value = 100 });

// 值元组输入与元组返回。
em.Set<Position, Velocity>(entity, (new Position { X = 12 }, new Velocity { X = 3 }));
var (position, velocity, health) = em.Get<Position, Velocity, Health>(entity);

// 分离 out 与元组 out 两种 TryGet。
if (em.TryGet<Position, Velocity, Health>(entity, out Position p, out Velocity v, out Health h))
    Console.WriteLine($"{p.X}, {v.X}, {h.Value}");
if (em.TryGet<Position, Velocity, Health>(entity, out var values))
    Console.WriteLine($"{values.Item1.X}, {values.Item2.X}, {values.Item3.Value}");
```

- `Get`/`TryGet` 返回组件值副本；修改 `position` 或 `values` 不写回存储。
- `Get` 对死亡实体、缺失组件抛 `InvalidOperationException`；共享组件不可按实体取值，抛 `NotSupportedException`。
- `TryGet` 对死亡实体或缺少任一组件返回 `false`，所有 `out`/元组 out 回 `default`；存在请求的共享组件抛 `NotSupportedException`。
- `Set` 只写已有普通组件。重复类型、共享组件、缺失列在库内路径写入前拒绝。普通无观察者写共享一个结构作用域；关系、观察者、Disposable/Shared 列存在时逐项写，后续失败可能留下已写前缀。

## 异质 Query 读取

```csharp
using EntJoy.Collections;
using EntJoy.ECS;

using var world = new World("query-tuple-example");
// 创建实体并写入 Position / Velocity / Health / Flag……

EntityQuery query = world.CreateEntityQuery(
    new QueryBuilder().WithAll<Position, Velocity, Health>().WithDisabled<Flag>());
using NativeArray<(Position, Velocity, Health)> rows =
    query.ToComponentTupleArray<Position, Velocity, Health>(Allocator.Temp);
foreach (var (pos, vel, hp) in rows)
    Console.WriteLine($"{pos.X}, {vel.X}, {hp.Value}");
```

- 返回独立 `NativeArray<(T0…Tn)>`，调用方负责 `Dispose`；不是原列别名。
- 应用查询完整规则：普通类型、Shared、关系目标、Enabled/Disabled、Added/Removed、Change 等统一进入实体掩码。直接设置 `QueryBuilder.Disabled` 时只有原型确实包含对应启用组件的 Chunk 才匹配，缺列原型被排除且不抛错（与 `WithDisabled<T>()` 同义）。
- 托管列表关系（`Multiple = true` 且 `MaxTargets = 0`）不能作为 `IJobEntity.Execute` 的关系列参数，编译期由 **EJ2026** 拒绝；`MaxTargets ≥ 2` 的定长槽关系参数仍可用。
- 只返回所在原型拥有全部请求列的实体。任一请求列缺失的整套 Chunk 被跳过，不产生含默认半截字段的行；因此行数可能小于 `query.CalculateEntityCount()` 或 `ToEntityArray()` 长度。
- 请求类型必须互不相同、非共享且 `unmanaged`；重复抛 `ArgumentException`，共享类型抛 `NotSupportedException`。
- 多个查询批次之间没有额外事务；取得快照后修改 World 不会回写该独立数组。

## 异质 Query 写入

```csharp
int processed = query.SetComponents<Position, Velocity, Health>(new[]
{
    (new Position { X = 30 }, new Velocity { X = 6 }, new Health { Value = 70 }),
});
```

- 以调用时查询匹配的实体顺序逐实体写全部请求列，返回匹配实体数量。
- `values.Length` 必须等于匹配数量，否则在所有写入前抛 `ArgumentException`。
- 库内普通无观察者路径先校验类型重复/共享和目标缺列，再以一个结构作用域写入；校验失败不修改任何目标。
- 查询含关系组件或存在观察者时走逐实体多组件写；元数据先校验，但后续失败可能留下已写前缀。没有回滚。
- 这是 `Set` 已有列；不会为新类型自动加列。异质 `AddComponents`、带值 SpawnBatch 或缺失列补齐不在该 API 中。

## 宽度与生成位置

| 调用 | 生成位置 | 实现 |
|---|---|---|
| `EntityManager` 2–16 元；`EntityQuery` 异质批次 2–16 元 | ECS 库编译时 | 生成 partial 实例方法，直接访问列/结构域；公共 API 内嵌到 `EntJoy.ECS.dll` |
| 显式泛型调用超过 16 元 | 消费方程序集编译时 | 扫描调用点，按元数生成 internal 扩展；用公开单组件与快照 API 顺序组合 |

消费方 >16 元扩展只为显式 `receiver.Method<T0,…Tn>(...)` 调用生成；不处理方法组、反射或动态调用。消费方没有固定宽度配置，仍受编译器泛型元数限制。

> “16 元以内直接实现”是编译期代码位置与实现方式差异，不是经过基准证明的固定性能倍数。库内路径直接访问私有列/结构锁；>16 元路径通过公开 API 组合，`Set` 不保证跨组件单结构作用域。

元组超过 7 项后按 C# 规则嵌套 `Rest`。生成代码递归定位末项，例如 16 元组末项为 `Rest.Rest.Item2`、17 元组末项为 `Rest.Rest.Item3`。优先使用解构或具名元组，避免在业务代码散落 `Rest` 访问。

## 相关组件泛型接口

| 入口族 | 主要接口 | 生成方式 |
|---|---|---|
| 单组件随机访问 | `GetComponent<T>` / `GetComponentReadOnly<T>` / `Has<T>` / `TryGet<T>` / `Set<T>` / `AddComponent<T>` / `RemoveComponent<T>` / 启用位 / Shared / 关系 | 库内手写 |
| 多组件随机访问 | `Get<T…>` / `Set<T…>`（分离参数与值元组）/ `TryGet<T…>`（分离 out 与元组 out） | 库内 2–16 元由 `InternalMultiComponentTupleSourceGenerator` 生成，>16 元由 `ExternalMultiComponentTupleSourceGenerator` 按需扩展 |
| 同类型 Query 批量 | `AddComponents<T>(in T)` / `RemoveComponents<T>()` / `SetComponents<T>(ReadOnlySpan<T>)` / `ToComponentDataArray<T>` | 库内手写 |
| 异质 Query 批量 | `ToComponentTupleArray<T…>` / `SetComponents<T…>(ReadOnlySpan<(T…)>)` | 同样由内生成器负责 2–16 元，外生成器负责 >16 元按需扩展 |
| Query 多泛型 | `World.Query<T…>` / `QueryChunks<T…>` / `QueryBuilder.WithAll<T…>` / `QuerySelection<T…>` / `QueryEnumerable<T…>` / `ChunkEnumerable<T…>` / `IEntityForEach<T…>` | 既有 `QueryTuple` / `ChunkQueryTuple` / `QueryBuilderTuple` 生成器；库内预生成到 16，消费方超出按点生成 |
| 低层单组件泛型 | `Archetype` / `ArchetypeChunk` / `Chunk` 列与启用位；`ComponentLookup<T>` / `ReadOnlyComponentLookup<T>` / `NativeComponentLookup<T>`；`EntityBuilder.With<T>`；ECB 单组件方法 | 手写 |
| Job 组件访问 | `IJobChunk` 的列泛型访问；`IJobEntity` 的组件参数与 `[QueryAll/Any/None/Changed/Added/Removed/Enabled/Disabled]` | 由 Job 接口与 `IJobEntitySourceGenerator` 驱动；不是元组元数生成族 |

## 生成机制

`ECSSourceGenerator` 组合注册多个 `IIncrementalGenerator`。多组件与异质 Query 批次拆成两个职责独立的内外生成器：

1. **`InternalMultiComponentTupleSourceGenerator`** 只处理 ECS 库本体。它用 `CompilationProvider` 判断当前程序集自己声明 `EntityManager`，然后按 `Config.MaxInlineBatchTupleArity = 16` 循环生成 `EntityManager.MultiComponent.Generated.g.cs`。产物是 `partial EntityManager` 与 `partial EntityQuery` 的实例方法；同一元数的五种随机访问形态与 Query 读写都由模板发射。非库程序集不生成。
2. **`ExternalMultiComponentTupleSourceGenerator`** 只处理引用 ECS 的消费方。它确认 `EntityManager` 属于其他程序集，用 `CreateSyntaxProvider` 找 `Get/Set/TryGet/ToComponentTupleArray/SetComponents` 的显式泛型调用，语义模型确认接收者类型，只保留大于 16 元的调用，按元数去重后生成 `MultiComponentAndQueryBatch_{n}.g.cs`。产物是 `internal static` 扩展类，编译进消费方程序集；ECS 库自身运行外生成器时不生成。
3. `MultiComponentTupleTemplates` 只保存共享的 C# 发射模板，不是 `IIncrementalGenerator`，不注册编译管线也不判断当前程序集；库内和消费方的不同代码形态仍由各自身份选择。

`EntityManager` 的 2–16 元生成体只保留薄入口：`Get`/`TryGet` 转发到 `GetMultiComponentTuple`/`TryGetMultiComponentTuple`，`Set` 转发到 `SetMultiComponentValues`。元数据校验、结构作用域、Job 收尾、Observer/关系/Disposable/Shared 分支、读取列解析与写入分派集中在手写的 `EntityManager.MultiComponent.cs`。

`EntityQuery` 的生成入口只转发到 `ToComponentTupleArrayCore`/`SetComponentsCore`；重复/共享校验、列索引解析、Chunk 过滤、掩码计数与写入遍历集中在手写的 `EntityQuery.MultiComponent.cs`。每个元数生成一个 `MultiComponentAccessor{n}<…>`，内含共享 `Types`、写入 `Writer` 与实体读取 `Reader`；Query 批次使用按元数展开的 `MultiComponentTupleReader{n}` 缓存列指针。生成文件不内联逐字段读取逻辑。

这样“生成位置”与“生成器”一一对应：内生成器不会扫描消费方，外生成器不会向库内注入 partial 成员。Query 族的三个生成器也按同样职责各拆成内外两个类，阈值仍为 16：

| 族 | 内生成器（库内 3–16 元） | 外生成器（消费方按显式调用 >16 元） | 产物 |
|---|---|---|---|
| Query | `InternalQueryTupleSourceGenerator` | `ExternalQueryTupleSourceGenerator` | 库内 public 或消费方 internal `QueryEnumerable<T…>`、`QuerySelection<T…>`、`QueryTupleWorldExtensions{n}` |
| Chunk Query | `InternalChunkQueryTupleSourceGenerator` | `ExternalChunkQueryTupleSourceGenerator` | `ChunkEnumerable<T…>`、`ChunkEnumerator<T…>`、`IEntityForEach<T…>`、`ChunkQueryTupleWorldExtensions{n}` |
| QueryBuilder | `InternalQueryBuilderTupleSourceGenerator` | `ExternalQueryBuilderTupleSourceGenerator` | 库内 `partial QueryBuilder.WithAll<T…>` 实例重载；消费方 `QueryBuilderWithAllExtensions{n}` 的 `this ref QueryBuilder` 扩展 |

三个族的共享模板分别是 `QueryTupleTemplates`、`ChunkQueryTupleTemplates`、`QueryBuilderTupleTemplates`，都不是生成器。`QueryBuilder` 是可变 struct，高元 `WithAll` 扩展必须使用 `this ref QueryBuilder`；外部多组件生成器的高元 `EntityManager` 扩展使用 `this EntityManager`。外生成器生成的高元 Chunk 代码通过 `OptionalSpan<T>.Some(ReadOnlySpan<T>)` / `None` 公共工厂构造，避免依赖库内构造函数。

生成器源码：

- [SourceGenerator 目录与职责说明](../../src/EntJoy.ECS.SourceGenerator/README.md)
- [ECSSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/Core/ECSSourceGenerator.cs)
- [InternalMultiComponentTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/TupleBatches/InternalMultiComponentTupleSourceGenerator.cs)
- [ExternalMultiComponentTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/TupleBatches/ExternalMultiComponentTupleSourceGenerator.cs)
- [MultiComponentTupleTemplates.cs](../../src/EntJoy.ECS.SourceGenerator/TupleBatches/MultiComponentTupleTemplates.cs)
- [InternalQueryTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/InternalQueryTupleSourceGenerator.cs) / [ExternalQueryTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/ExternalQueryTupleSourceGenerator.cs) / [QueryTupleTemplates.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/QueryTupleTemplates.cs)
- [InternalChunkQueryTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/InternalChunkQueryTupleSourceGenerator.cs) / [ExternalChunkQueryTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/ExternalChunkQueryTupleSourceGenerator.cs) / [ChunkQueryTupleTemplates.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/ChunkQueryTupleTemplates.cs)
- [InternalQueryBuilderTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/InternalQueryBuilderTupleSourceGenerator.cs) / [ExternalQueryBuilderTupleSourceGenerator.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/ExternalQueryBuilderTupleSourceGenerator.cs) / [QueryBuilderTupleTemplates.cs](../../src/EntJoy.ECS.SourceGenerator/QueryTuples/QueryBuilderTupleTemplates.cs)
