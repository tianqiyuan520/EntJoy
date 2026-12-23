# EntJoy.ECS

**中文** · [English](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.ECS/README.en.md)

基于 Archetype / Chunk 的 ECS，提供实体、组件、查询、System、关系、事件和 ECS Job。

## 安装

```powershell
dotnet add package EntJoy.ECS
```

目标框架 `net8.0`，启用 `AllowUnsafeBlocks`。本包包含 ECS 源生成器，并依赖 Jobs → Collections → Mathematics；使用 ECS 时只需安装本包。

源生成器基于 Roslyn 4.14。构建时使用包含 Roslyn 4.14 或更高版本的 .NET SDK，项目目标框架可为 `net8.0`。

## 使用边界

- `World` 管理数据生命周期；结构变化前完成访问相关数据的 Job。
- `IJobEntity` 按实体处理组件，`IJobChunk` 按 Chunk 访问组件列；调度扩展位于 `EntJoy.ECS.JobSystem`。
- 用 `WithChanged<T>()` 查询本帧有该列写入的 Chunk，用 `ChangedSince(int)` 查询达到指定变更世代的 Chunk。遍历中通过 `World.BeginDeferred()` 记录结构变更，在作用域退出时回放。
- 托管查询支持 `WithAdded<T>()` / `WithRemoved<T>()`、`WithDisabled<T>()`、`QuerySelection.Single()` / `TrySingle(out Entity)`；`ChunkResult.ReadOnlyOptional<T>()` 返回 `OptionalSpan<T>`，随机访问可用 `EntityManager.Has<T>` / `TryGet<T>` / `TryGetReadOnly<T>` / `GetOptional<T>`。Added/Removed 统计自上次 `ClearAllChangedBitMasks()` 以来的结构事件；三类结构过滤支持托管查询、`EntityQuery` 计数/数组、托管 `IJobChunk.Schedule`/`Run`、原生 raw chunk 与 entity-batch 入口。提交时宿主预计算每块完整实体位图，worker/C++ 只读快照；结构过滤原生 payload 一次一用，`[NativeTranspile]` 属性作业保留原生导出并仍可显式选 `ScheduleManaged`。
- 多组件与异质 Query 批次由内生成器 `InternalMultiComponentTupleSourceGenerator` 和外生成器 `ExternalMultiComponentTupleSourceGenerator` 分担。ECS 库本体由内生成器直接生成 2–16 元：`EntityManager.Get` 返回元组，`Set` 支持分离参数和值元组输入，`TryGet` 支持分离 `out` 和元组 `out`；消费方由外生成器在超过 16 元时按 `Get/Set/TryGet/SetComponents/ToComponentTupleArray` 的显式调用点生成 internal 扩展方法，没有固定宽度常量（受编译器泛型元数限制）。库内 2–16 元 Set 预校验重复/共享/缺失，普通无观察者写共享一个结构作用域；消费方 >16 元 Set 由逐组件公开 `Set` 顺序组合，异常可能留下前缀。TryGet 失效或缺失任一组件时全部 out 为默认并返回 false，共享组件抛 `NotSupportedException`。`EntityQuery.ToComponentTupleArray<T0..Tn>(Allocator)` 返回匹配且所在原型拥有全部请求列的实体元组独立副本，类型须互异、非共享、unmanaged；`EntityQuery.SetComponents<T0..Tn>(ReadOnlySpan<(T0..Tn)>)` 按匹配实体快照写多列并返回数量，库内重载对长度、重复、共享、缺列写前校验，普通无观察者路径共享一个结构作用域，关系/观察者路径逐实体写可能保留前缀；>16 元消费方扩展以公开 API 顺序组合。`EntityQuery.ToEntityArray(Allocator)` 返回应用完整过滤的实体快照；单组件 `AddComponents<T>(in T)`、`RemoveComponents<T>`、`SetComponents<T>(ReadOnlySpan<T>)` 保持同类型批量语义。`World.SpawnBatch<T>(values, additionalTypes)` / `EntityManager.SpawnBatch<T>` 创建并写入普通组件 T 的对应值，其余组件取默认值；该组合路径包含创建批与 Set 批，不承诺单次结构提交或回滚。`AddComponents<T>(ReadOnlySpan<Entity>, in T)`、`RemoveComponents<T>`、`SetComponents<T>` 仍公开。
- `IJobEntity` 支持可重复的 `[QueryAll]`、`[QueryAny]`、`[QueryNone]`、`[QueryChanged]`、`[QueryAdded]`、`[QueryRemoved]`、`[QueryEnabled]`、`[QueryDisabled]` 类型属性，参数为 `params Type[]`。至少声明一个查询属性时，生成器以 Execute 组件参数自动作为 All，并生成无需 `QueryBuilder` 的 `Schedule(World, dependsOn)`、`ScheduleWithWorkerCap(workerCap, World, dependsOn)`、`Run(World)`；显式 `QueryBuilder` 重载仍保留。`[NativeTranspile]` 作业的属性重载保持原生导出（含 Added/Removed/Disabled），显式 `ScheduleManaged` 仍可选择托管适配器；非法类型、空必需组或同时要求/排除同类型报 EJ2025。
- 原生作业可读取 `CreateNativeEntityLookup().Locate[id]`。托管调用用 `TryGet()` 并核对 `Entity.Version`，组件随机访问用 `CreateNativeLookup<T>(archetype)`。结构变更后重新获取借用视图。
- `World.TakeSnapshot()` / `Restore()` 保存实体、共享值、启用位、关系和 World 字符串表。需要序列化逻辑值的组件用 `IComponentSnapshot<T>`；实现由 SourceGen 自动注册，手写实现可用 `RegisterSnapshot<T>()`。
- 文本：`World.Strings.GetOrAdd("铁卫")` 返回 4 字节 `StringId`，`Get()` 取回文本；`StringId` 可在 Job 中按整数比较。`FixedString64` / `FixedString128` 是 UTF-8 内联短文本，`TrySet()` 超长返回 false、不截断，`From()` 超长抛出异常。见[原生文本样例](../../samples/EntJoySample/18_NativeText/README.md)。
- 可选 `[ECSComponentLifecycle]` 为 partial 组件生成 Dispose / Copy / Snapshot 并自动注册。资源字段须同时具备 `IDisposable` 与公开实例钩子 `OnCopy(in T)`、`ReadSnapshot(BinaryReader)`、`WriteSnapshot(BinaryWriter)`；自定义类型也可实现 `ICopyable<T>`、`IComponentSnapshot<T>`。错误的标记、字段形状或钩子不完整由 `EJ2031`–`EJ2035` 报告。
- 原生容器 `NativeReference<T>`、`NativeHashMap<K,V>`、`NativeHashSet<T>`、`NativeQueue<T>`、`NativeRingQueue<T>` 由 `EntJoy.Collections` 提供，以公开复制/快照钩子作为 ECS 资源字段使用，不反向依赖 ECS。API、快照语义与直接运行的样例见 [Collections README](../EntJoy.Collections/README.md)。
- Required Components：`[RequireComponent(typeof(...))]` 声明组件依赖。`NewEntity`、`CreateEntities`、`EntityBuilder.Spawn().With(...)`、运行时 `AddComponent` / `AddComponentRaw` 与 ECB 回放都会递归补齐缺失的依赖默认零值；显式提供的依赖值不被覆盖，已存在的依赖不重复添加。移除使用者不自动移除依赖；循环依赖、自依赖、要求共享组件或关系组件显式报错；补齐非事务性。见[Required Components 样例](../../samples/EntJoySample/25_RequiredComponents/README.md)。
- 只读 Web Inspector：`WorldDebugServer` 在 `GET /` 与 `GET /inspector` 返回内嵌只读查看器；`GET /world` 返回实体快照，`GET /schedule` 返回 `Publish(world, systemRunner)` 捕获的调度分层/读写组件/手动顺序，`GET /jobs` 返回最近一次发布时采样到的 Job 时间线（名称、相对开始、耗时、线程、类型）。页面提供按实体/组件/字段值的只读查询台与组合计数、系统依赖图、Job 时间线、组件字段查看、基线快照对比、手动刷新和可选 2 秒自动刷新；不依赖外部资源、不提供写路由。启用 `JobProfiler` 后托管 fallback 的 IJob 与 IJobParallelFor 执行描述符也会被采样。
- 普通 C# 使用无需本地原生编译工具；转译 Job 需要 CMake + MSVC 或 ClangCL，ISPC 后端还需 Intel ISPC。
- 当前原生包提供 win-x64。四个包版本同步，发布与安装说明见[项目首页](https://github.com/tianqiyuan520/EntJoy#发布与安装)。

## 多组件元组与异质 Query 批次

多组件公共重载由源生成器在 ECS 库内直接生成到 16 元，超过 16 元在消费方按显式泛型调用点生成扩展。完整规则、失败边界与生成位置见[多组件元组与异质 Query 批次指南](../../docs/public/MultiComponentTuples-and-QueryBatches.md)，可运行示例见[示例 26](../../samples/EntJoySample/26_MultiComponentBatch/README.md)。

```csharp
// 单实体：元组返回值、分离参数或值元组输入、分离 out 或元组 out。
var (pos, vel, hp) = em.Get<Position, Velocity, Health>(entity);
em.Set<Position, Velocity>(entity, (new Position { X = 1 }, new Velocity { X = 2 }));
if (em.TryGet<Position, Velocity, Health>(entity, out var values)) { /* ... */ }

// 跨匹配实体：异质元组读取与多列写入。
EntityQuery query = world.CreateEntityQuery(new QueryBuilder().WithAll<Position, Velocity, Health>());
using var rows = query.ToComponentTupleArray<Position, Velocity, Health>(Allocator.Temp);
int processed = query.SetComponents<Position, Velocity, Health>(new[]
{
    (new Position { X = 10 }, new Velocity { X = 3 }, new Health { Value = 80 }),
});
```

## 关系

关系通过 IRelationComponent 和统一的 RelationshipComponent 特性声明。默认单目标；Hierarchy 开启单父级与防环，Multiple 开启多目标列表，MaxTargets 指定 Job 可读的固定容量，ExclusiveTarget 保证目标持有者唯一，DeleteWithTarget 开启随目标删除。支持正反查询、ECB、组复制、Prefab 和快照。Job 可使用只读关系列、精确目标筛选或调用方拥有的目标副本；独立边数据用普通边实体承载。

建模、完整使用代码和可运行场景见 [Relationship 样例](../../samples/EntJoySample/16_Relationship/README.md)。

[最小示例](https://github.com/tianqiyuan520/EntJoy#ecs-示例) · [样例](https://github.com/tianqiyuan520/EntJoy/tree/main/samples/EntJoySample/08_ECS) · [运行时契约](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md)
