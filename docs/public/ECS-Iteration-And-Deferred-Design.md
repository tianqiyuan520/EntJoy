# 遍历与延迟结构变更设计

> 三层入口的当前实测见 [性能基线（2026-12-01）](Performance-Baseline-20261201.md) 的 B3/B4/E 节（`--ab` 全臂、矩阵、入口开销拆分）。

## 遍历 API 分层

三层入口。三者看到的是同一批原型与 Chunk，差别只在推进粒度与循环体由谁写：

| 层 | 入口 | 逐实体开销 | 可用形态 |
| --- | --- | --- | --- |
| 按 Chunk | `world.QueryChunks<A,B>()`，或选择器侧 `world.Query<A,B>()` 直接 foreach | 区间推进，循环体自己写 | 两组件手写，更多组件由生成器发射 |
| Query 区间枚举 | `foreach (ref readonly var range in world.Query<A,B>())` | 每个连续匹配区间一次推进 | 一至四组件；三、四组件由源生成器发射 |
| 回调 | `world.Query<A,B>().ForEach(ref body)`，或 `world.QueryChunks<A,B>().ForEach(ref body)` | 每实体一次结构体回调 | 实体查询覆盖一至四组件，Chunk 查询覆盖两组件及生成器支持的更多组件 |

`ForEach` 接结构体回调：一元、二元实体查询用 `IEntityQueryForEach<T...>`，三元及以上用 `IEntityForEach<T...>`（与 Chunk 查询同一套），块循环只有 `ChunkEnumerable` 一份。回调通过 `Execute` 接收可写组件引用，不构造逐区间枚举结果。关系组件和 shared 组件不能作为可写回调列。遍历期间结构变更会被拒绝，可通过延迟命令在遍历后应用。

块遍历逐块给出 `ChunkResult<T...>`，`Span<T>()` 返回该块的可写组件列。`T` 可以是当前块中不在查询条件里的普通组件。关系数据可通过泛型 Chunk 查询的 `GetReadOnlySpanN()` 读取，关系写入走 `EntityManager` 或 `DeferredCommandBuffer`。

`QuerySelection<T...>` 对所有元数由生成器统一发射，直接 foreach 即为块视图；`QueryChunks<T...>()` 提供同一块视图的另一种入口。

三种形态共用按连续匹配区间推进的游标。`Query<T...>` 的 `MoveNext` 返回一个 `ChunkResult` 区间，不是逐实体结果。无实体级过滤时直接返回整个 Chunk 区间。启用状态或关系目标过滤按匹配条件将一个 Chunk 切成连续区间；Shared 与 Changed 条件先在 Chunk 级筛选。回调在这些区间内逐实体执行结构体 `Execute`。当前同形态性能数据见[跨框架 ECS 性能对比](../gridsearch/28-跨框架ECS性能对比.md)。

## 变更过滤

变更过滤挂在选择器上，两种形式：`WithChanged()` 是**块级、任意组件**——整块里任意实体被改过就进来；`WithChanged<T>()` 是**块级、指定列**——只有 T 这一列在本帧被写过才进来（块内每列一位掩码）。两者都精确到块，要精确到实体得再判 `EntityManager.HasChanged<T>(entity)`。

变更过滤在匹配 Archetype 的 Chunk 上应用掩码：`WithChanged()` 看实体位，`WithChanged<T>()` 看 T 所在列的那一位。Chunk 命中后整块进入遍历，精确到实体时再调用 `EntityManager.HasChanged<T>(entity)`。

## 过滤行为

Shared 与 Changed 条件在 Chunk 级筛选。Enabled 条件按位图定位启用槽位，并输出连续区间。关系目标条件读取快照中的关系列地址，为每 64 个槽生成目标匹配位图，再与 Enabled 位图合并为连续匹配区间。游标只校验一次目标有效性，并缓存当前关系字；单目标单槽关系在 AVX2 可用时批量比较，其他 CPU 使用标量路径，定长多槽和列表关系保留各自读取方式。`CalculateEntityCount`、`ToComponentDataArray` 与 JobSystem 的 Chunk mask 共用关系筛选位图。过滤性能数据与未覆盖场景见[跨框架 ECS 性能对比](../gridsearch/28-跨框架ECS性能对比.md)。

## Query 区间与借用租约

`ChunkEnumerator<T...>.MoveNext()` 推进到下一个非空连续匹配区间前校验迭代租约；`Current` 校验租约。`ChunkResult` 的 Count 和 Span 访问校验查询借用状态。结构与关系变更在枚举期间由迭代租约阻止，结果视图保留到枚举结束后时由查询借用状态检查版本。可写 Span 另外拒绝关系列写入与组件复制钩子中的 ECS 写入。

查询租约在枚举期间阻止结构变更。`EntityManager.Dispose()` 和结构性 API 会拒绝仍有活动枚举的情况；结构变更请通过 `world.BeginDeferred()` 延后到遍历结束。`foreach` 的正常结束、`break` 和异常退出都会释放租约；手动调用 `GetEnumerator()` 时应在 `finally` 中调用 `Dispose()`。

枚举器是可复制的值类型视图，租约状态由副本共享。对任一副本调用 `Dispose()` 会结束该次枚举，其他副本后续调用 `MoveNext()` 或读取 `Current` 会抛出 `InvalidOperationException`。管理器已释放时访问会抛出 `ObjectDisposedException`。回归测试覆盖手写单组件和生成的三组件枚举器。

已取得的 `Span<T>`、`ref` 或原始指针不能由租约撤销。调用方须让它们不超出有效查询借用，并避免与结构变更并发访问。

## 稀疏随机访问

按实体句柄读写组件。10 万实体逐次一个操作（`--ab-pair`，取轮内最小值）。

读：

| 入口 | 耗时 | 相对 Arch `World.Get` |
| --- | --- | --- |
| `GetComponentLookup<T>()[entity]` | 394–402 µs | 1.12–1.15 |
| `EntityManager.GetComponent<T>(entity)` | 425–439 µs | 1.14–1.18 |
| Arch `World.Get<T>(entity)` | 350–378 µs | 1.00 |

读路径按句柄校验一次：`GetAliveInfoRef` 通过之后，取组件直接按下标算地址，不再复查块的处置状态与两处越界。这与 Arch、DOTS 的做法一致——它们在句柄层面校验一次，之后给裸引用。

写：

| 入口 | 耗时 | 相对 Arch `World.Set` |
| --- | --- | --- |
| `EntityManager.Set<T>(entity, value)` | 1588–1656 µs | 1.36–1.45 |
| Arch `World.Set<T>(entity, value)` | 1092–1128 µs | 1.00 |

`Set<T>` 剩下的差额主要在变更位标记与观察者判定，Arch 没有这两项。`SetComponent<T>` 的非关系分支转调 `Set<T>`，只保留一条实际写入路径；关系分支保留自己的写入，它要维护反向索引。

启用位翻转：`SetComponentEnabled<T>` 逐实体 930–938 µs（10 万次，每次 9.3 ns）。先看记账标记再决定是否完成作业，没有在飞 Job 时整条路径不进临界区；列下标走按组件 id 索引的数组，不再按 `typeof(T)` 查类型表再查原型字典。Add / Remove / Destroy 与写入用的都是同一个空闲判定。

句柄缓存上次原型与块基址，稳态只剩一次实体表加载加一次块比较；直取每次都从实体表重新解析定位，并多付处置、版本与关系列校验。热循环用句柄，一次性读取用直取。

写走类型化直写。关系列、世界里有观察者、原型含可析构列或 shared 列这三种情况退回对象路径——那条路每写一次要装箱并分配一个 GCHandle 钉住值。

关系列标记放在 `ChunkMetadata.RelationColumns` 里：这条标记按列定死，逐次访问只读一次数组，不再回查 `Archetype.Types`（省掉五次依赖加载，实测直取 −7%）。

## 测量陷阱

`--traversal-matrix` 在同一个进程里轮着调十几种写法，JIT 对不同委托目标的内联策略不一致：同一份 `ChunkSpan` 代码在框架内报 26.65 μs、在独立进程报 53–56 μs。**判断遍历性能时一次进程只测一种写法**；跨写法对比不能在同一进程内完成。`--body-bisect`、`--job-overhead` 同样一次进程测多个入口，只能同入口纵向比较。

## 延迟结构变更

```csharp
using (world.BeginDeferred())
{
    foreach (var r in world.Query<Position, Velocity>())
        world.EntityManager.DestroyEntity(...);
}
```

作用域内的结构变更进命令队列，离开作用域时统一回放；嵌套时只有最外层回放（`EntityManager.ExitDeferred` 按深度递减）。

| 操作 | 作用域内行为 |
| --- | --- |
| `DestroyEntity` | 进队列 |
| `AddComponent<T>` | 进队列 |
| `RemoveComponent<T>` | 进队列 |
| `NewEntity` | 抛 `InvalidOperationException`，指向 `DeferredCommandBuffer.CreateEntity` |

批量销毁用 `DestroyEntities(ReadOnlySpan<Entity>)` 记录：一次取锁、写一条范围命令，回放仍是一次 `EntityManager.DestroyEntities`。逐条 `DestroyEntity` 每条取一次锁，10 万条时记录阶段约 1 ms；两者的回放结果相同。Unity 的 `EntityCommandBuffer.DestroyEntity(NativeArray<Entity>)`、Flecs 的 `ecs_delete_with`、EnTT 的 `destroy(first, last)` 都是同一形态。

延迟创建需要占位实体 ID 与回放期的 ID 重映射（Flecs 的 deferred entity ID）。`DeferredCommandBuffer` 的命令格式直接写入真实 `Entity` 值，没有重映射层，因此创建走独立入口：用 `CreateEntity` 记录，回放后从 `CreatedEntities` 取实际句柄。

## 为什么延迟必须显式

C# 的 `ref struct` 没有确定性析构。任何依赖枚举器生命周期的隐式机制都不可靠：只有 `foreach` 会调用 `Dispose`，`world.Query<A,B>().GetEnumerator().MoveNext()` 这类写法不会，遍历深度会永久停在 1，之后所有结构变更被无限延迟。

## 与其他框架对照

| 框架 | 遍历期改结构 | 机制 |
| --- | --- | --- |
| Flecs | 排队，遍历后应用 | `ecs_defer_begin/end`、stage |
| Unity DOTS | 结构变更重排 Chunk 并形成 sync point；推荐 ECB | `EntityCommandBufferSystem` 延迟回放结构命令 |
| Bevy ECS | 系统通过借用访问约束结构操作；`Commands` 延迟修改 | `ApplyDeferred` 在调度边界应用命令 |
| EnTT | 添加通常允许；删除和修改是否安全取决于当前迭代类型、位置及存储策略 | 默认 swap-and-pop 保持紧凑；可选 in-place deletion 用 tombstone 保持指针稳定 |
| Arch | 不建议在查询时改结构，迭代结果可能重复 | 文档要求避免查询期间结构变更 |
| EntJoy | 活跃查询期间拒绝即时修改；ECB 在遍历后回放 | `BeginDeferred` |

## 即时改结构与借用失效

所有结构变更入口在活跃查询期间统一拒绝写入，因此遍历中的回调和其他线程都不能直接改动原型、Chunk 或实体位置。异常发生在结构写入前，调用方可捕获后继续遍历。`BeginDeferred()` 必须包住整个遍历，让最外层作用域在枚举器释放后回放命令。手动推进时应使用 `try/finally` 释放枚举器；释放后的枚举器副本也会被共享租约识别为已结束。
借用版本仍用于检查遍历结束后保留的结果视图。已取出的 `ref`、`Span`、裸指针不能在取出后撤销，调用方只能在所属查询借用有效时使用它们。`threadSafe: false` 的 World 仍要求调用方禁止跨线程访问。

`Chunk.ChunkSpan` 是同一线程内的顺序模型：快照期间主线程不得做结构变更（由上面的活跃查询闸门保证），跨线程访问 Chunk 只能在 Job 内通过生成的区间回调进行，主线程在 Job 未 `Complete()` 前访问会被安全句柄拦截。

## ECB 与 Job

`DeferredCommandBuffer.Playback` 与 `PlaybackParallel` 先调用 `entityManager.CompleteActiveJobs()`，等所有活跃 Job 结束再应用命令。这是保守策略（等全部而非只等生产者），对单线程主循环没有实际差别。

`EnsureNoJobExecuting` 在 `NativeJobScheduler.IsExecutingJob` 时抛错；`EnsureStructuralChangeAllowed` 拦截组件拷贝钩子、组件 `Dispose` 与 Observer 回调内的结构变更，异常消息指向 `DeferredCommandBuffer`。

## 结构变更路径

`Chunk` 是 24 字节的值类型（`ChunkMetadata` 是 class，结构体里只有引用）。热路径取块一律经 `CollectionsMarshal.AsSpan(_chunkList)[i]` 拿 `ref`，避免每次 24 字节复制；即使拿到副本，读写也作用在同一块非托管内存上，只有 `_entityCount`、`_highWater` 不跨副本递增。

迁移路径的列序、搬运方式与不变量见 [结构变更性能与不变量](Structural-Change-Performance-Handoff.md)。
