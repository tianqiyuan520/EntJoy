# EntJoy 运行时契约与已知限制

本文定义 EntJoy v1.0 的线程、生命周期、依赖和所有权边界。未满足契约的行为不属于框架保证的支持范围；调用方应在自己的封装层保证这些前置条件。

> NativeTranspiler（源生成器 / 原生编译任务）侧的边界、诊断与回归防线另见
> [`NativeTranspiler-Boundaries-and-Diagnostics.md`](./NativeTranspiler-Boundaries-and-Diagnostics.md)。

## 调度器生命周期

- 用 `JobScheduler.Initialize(JobConfig)` 在第一次提交前设置线程数和原生调度选项。未显式初始化时，首次执行异步提交自动启动统一调度器。统一入口优先原生调度器，装载失败时回退托管调度器。直接调用 `NativeJobScheduler.Initialize` 时，默认策略 `RequireNativeIfPresent` 会拒绝已存在但无法装载的原生库。完成所有作业并释放 World 和资源后，由初始化线程调用 `JobScheduler.Shutdown()`。
- `ManagedJobScheduler` 具有相同的初始化/关闭顺序要求。
- 托管工作线程在队列为空时等待通知。任务发布和关闭操作通过同一把锁唤醒工作线程。
- `Initialize`、`Shutdown`、调度、`Complete` 和资源销毁不得并发交错。关闭期间不得提交新 Job，也不得在另一个线程继续调用调度器 API。
- 与 `Shutdown` 竞态（gate 读到开、提交时后端已停）的任务按「取消」收尾：cleanup 照常执行，句柄按完成结束，`Complete()` 不抛异常。调用时后端本就停着属可观测拒绝，异常仍在 `Complete()` 抛出。这是容错行为，不是支持的调用方式。
- `DrainAll()` 等批任务与 work/direct 任务全部结束；热重载换模块前用它确认「旧 adapter 已无人执行」。`Complete()` / `DrainAll()` 不得在 worker 线程调用（会在 worker 上等自己相关任务）。
- 热重载换入成功后旧 `NativeTranspiled` 模块始终被释放（不再因曾探测导出而保留）。`GetNativeExportPtr` 返回的裸指针只在当前模块代次内有效，不得跨 `ReloadNativeLibrary`/换入缓存；需要跨作用域使用时经 `EnterNativeExports`/`NativeExportSlot.GetScoped` 获取作用域指针；只做存在性探测用无副作用的 `TryGetNativeExportPtr`。
- 原生导出层同样拒绝执行 Job 内的 `Complete()`、`DrainAll()`、`GetStats()` 和 `ResetStats()` 重入。`GetStats()` 在该场景返回全零快照，`ResetStats()` 与 `DrainAll()` 安全返回，避免原生调用方自等待死锁。
- 统计结构体在 `Initialize` 时按字段指纹校验（名字/偏移/大小）；不匹配会告警并回退 managed 后端，不会带着错位布局继续读。
- `Shutdown` 必须由初始化线程（通常是主线程）调用。worker 线程或其他线程调用关闭会被拒绝。
- 调度器关闭后不得继续使用旧句柄、旧 World 或旧的原生视图；重新初始化后，旧句柄仍然视为失效句柄。
- `JobScheduler.GetStatus()` 返回结构化运行状态：实际后端与线程数、`NativeDll` 装载/路径、`NativeTranspiled` 模块/路径/哈希、期望 ABI、可用的转译入口、最近一次原生加载/初始化失败文本与存活原生句柄数。查询不触发重新装载。

## Job 依赖和 Complete

- 依赖图必须是无环 DAG。循环依赖会使依赖回调永远无法满足。
- C# 作业执行体内调用有效句柄的 `Complete()` 会抛出 `InvalidOperationException`。作业之间用调度依赖排序。
- Job 抛出的异常只在**抛出它的那个句柄**上 `Complete` 时传播；依赖方不继承该异常（native 与 managed 后端一致）。调用方必须完成需要观察异常的句柄。`JobSystem_Complete` 不向 C ABI 外层抛异常，托管侧经 `ThrowRecordedJobExceptions` 呈现。
- Managed 完成信号、回调派发与槽位回收使用同一同步边界；仍在派发的完成槽不会交给下一个 Job。
- Native 句柄是共享所有权的槽位与代次。`Complete` 或 `Release` 使同一所有权的副本失效；完成组合句柄会回收已完成的输入所有权，未完成时释放组合句柄保留输入所有权。
- 原生调度器持有执行所需的依赖引用。完成后继后，调用方仍负责完成或释放自己的前驱句柄，并可通过完成该句柄观察前驱异常。
- World 登记原生 Job 时保留独立的句柄槽位。调用方释放源句柄后，World 仍会等待该 Job，并在屏障处报告尚未观察的异常。已完成且没有未观察异常的追踪条目可直接回收。
- `JobHandle` / `NativeJobHandle` 的相等性及哈希描述稳定身份，完成或释放改变有效性，不把历史副本变成默认身份；槽位复用使用代次区分。
- Native 句柄须显式完成或释放。槽位页作为进程高水位缓存保留地址，关闭时释放剩余任务所有权；代次校验隔离槽位复用和调度器重启。
- `CombineDependencies` 只跳过 `default` 句柄。带槽位但代次已失效的句柄会显式失败，绝不会静默变成无依赖组合。
- 原生句柄是对外不透明的编码值（槽位 + 代次），不能解引用或参与指针运算。代次在回收时推进，因此释放后继续使用、二次释放、以及槽位被新作业复用后的旧句柄都会被识别为失效句柄，并计入 `JobSystem_GetHandleGenCounters`（解析失败、释放陈旧句柄、代次耗尽的退役槽位）。这些调用按空操作处理，不会破坏其它作业的状态。
- 原生 C ABI 调度入口遇到陈旧依赖句柄、空回调、负长度或非空数量配空数组时显式拒绝；拒绝时上下文仍由调用方负责清理，成功提交后由调度器清理。同步回调和批回调都处于“执行中”保护域，不能在回调内等待包含自己的批次。
- 数组 Job（`IJobFor` / `IJobParallelFor` / `IJobParallelForBatch`）的 `innerBatchCount`：`> 0` 为显式内批；`< 0` 强制以 `abs(innerBatchCount)` 作为内批（原生与托管回退一致，每个索引仍恰好执行一次）；`0` 由调度器自动选择内批。`int.MinValue` 在调度入口被拒绝。
- 加载器分别检查 `NativeDll` 的调度器 ABI（7）和 `NativeTranspiled` 的内核 ABI（10）。ABI 7 把原生分配器回调扩展为 `(size, alignment, outOwnerToken)` / `(ptr, ownerToken)`（`UnsafeList` 扩容按 `alignof(T)` 对齐并校验所有权），内核 ABI 10 与之配套；混用旧 DLL/旧内核或旧托管程序集会在加载期被拒绝。部署时用同次构建的托管程序集、原生运行时和生成内核。
- 每次 `NativeDll` 装载调用尝试加载选定文件一次，装载失败时输出原始错误，并由初始化策略决定回退或拒绝启动。
- 预热后的转译数组 Job 调度、依赖合并和完成路径使用非托管所有权与上下文池。作业执行和上下文回收在原生层进行，异常与调试需要的批次标识按需读取原生线程局部值；含托管字段的回调 Job、Managed 回退、初始化及诊断路径具有各自的托管分配。
- Job 执行期间不得直接进行 ECS 结构变更。请使用 `DeferredCommandBuffer`，并在主线程 Playback。`World.BeginDeferred()` 只排队有对应命令的操作（创建/销毁实体、增删组件、关系目标）；其余结构变更在作用域内直接拒绝，不做部分立即执行。作用域回放失败会作废整批，命令不会留到下一个作用域。

## 系统依赖传播（SystemState.Dependency）

- 系统内 `job.Schedule(query)` 未显式传 `dependsOn` 时，继承系统已累积的依赖。显式依赖控制本次作业的启动顺序，各调度分支统一发布给后续系统。空查询保留当前系统依赖。
- `SystemRunner` 按系统的 `[Read]`/`[Write]` 声明合并冲突依赖：读等写、写等写；**读读不互相等待**。依赖按组件类型传播，两张表：`lastWrite[X]`（写系统写回，读写系统都入站合并）与 `lastRead[X]`（读系统写回，多读系统 **merge**；**只有写系统**入站合并；写系统完成后清空）⇒ `[Read(X)]` 的 Job 仍在飞时后续 `[Write(X)]` 必须等它，而读读仍并行。无冲突系统不串行；开关 `ENTJOY_SYSTEM_READ_WRITE_ORDER=0` 可回到"只传播写依赖"的旧行为。
- `ISystemWithState.OnUpdate(ref SystemState)` 可显式读写 `state.Dependency`、调用 `state.CompleteDependency()` 同步等待本系统所有 Job。
- `World.DefaultWorld` 为 `[ThreadStatic]`（每线程独立）。原生转译的 `SendEvent<T>` 只支持 `IJobChunk`（事件缓冲由 Chunk Job 绑定所属 World；所有非 `IJobChunk` job——`IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobEntity`——以及静态方法在生成期报 **NT050**）；主线程用 `World.SendEvent`，托管 `SystemAPI.SendEvent` 写当前线程的 `DefaultWorld`。

## ECS 线程模型

- `World`、`EntityManager`、`Archetype` 的结构性 API（创建/销毁实体、增删组件、Playback、换帧、Dispose）是主线程 API。
- 主线程调用结构性 API 前，框架会等待该 World 的活动 Job；调用方不得绕过该同步路径直接修改 Chunk 或组件存储。
- 帧末屏障等待期间新增的作业仍参与本次等待。Temp 回收前检查全部已登记 World，包括等待期间跨 World 提交的作业。
- 同步 `IJobChunk.Run` 在托管和转译入口都等待系统依赖和所属 World 的已登记作业，再访问 Chunk。
- `World.Dispose()`、`EntityManager.Dispose()`、`Archetype.Dispose()` 不得与查询、调度、事件 drain 或其他销毁操作并发执行。
- `EntityManager.GetAllArchetypes()` 返回当前 Archetype 的快照数组；后续结构变更不会更新该快照。

## 实体关系

- 普通 `IRelationComponent` 为 N:1：每个 source 在同一种关系下至多一个 target，target 可以被多个 source 指向。`RelationshipComponent(ExclusiveTarget = true)` 再要求目标持有者唯一，形成 1:1；新 source 接管时解除旧 source。`Hierarchy = true` 声明单父级并拒绝同类型的自环与间接环，删除联动由 `DeleteWithTarget` 独立声明。
- `RelationshipComponent(Multiple = true)` 为 M:N；MaxTargets=0 使用按完整 source ID/Version 存储的托管目标列表，MaxTargets≥2（自动启用多目标） 使用定长槽列。重复边保持原状态，定长容量不足在提交前拒绝；`ExclusiveTarget = true` 约束每个 target 至多一个 source，转移时先准备再统一提交。无环约束用于单目标类型。
- 目标列表保持插入顺序，超过 32 个目标时在准备阶段建立成员索引；批量删除同一大列表的多个目标使用一次保序压缩。目标列表是正向数据，成员索引随提交、复制与恢复同步维护。
- 关系类型是 sequential unmanaged struct，首字段为偏移 0 的 `RelationSlot Target`，可以附带业务数据。Shared、Enableable、资源所有权 hook 及矛盾的关系属性组合在注册时拒绝；多槽字段数量、类型、偏移与总宽度必须匹配声明。
- 空列使用 `RelationSlot.Default`，不能用全零槽表示无边。`HasComponent<TRel>` 只检查列存在；`TryGetRelationship<TRel>` 与 `HasRelationship` 检查两端完整 ID/Version。`GetRelationship` 无边时返回 default Entity，调用方需要区分实体 0 时使用 TryGet。
- `AddRelationship` 建立或重绑目标并保留已有业务数据，相同目标重复 Add 是 no-op。普通 Add/Set/RemoveComponent、SetRaw、ECB 和 ParallelWriter 的组件写入走同一单目标关系维护逻辑；目标重绑不改变 Archetype，但更新变更标记。单值关系的 `SetComponent<T>` 与延迟回放路径在重绑前补齐缺失的 Required Components；定长/列表多目标关系仍走 `AddRelationship` 路径。
- 目标删除默认解除存活 source 的关系并移除对应关系列；`RelationshipComponent(DeleteWithTarget = true)` 将 source 纳入销毁闭包。单删、批删、Archetype 清空与 ECB 使用相同规则；批量返回数包含级联销毁。显式 `DestroyEntityCascade` 沿全部关系类型级联，迭代防环。
- 关系图删除先准备目的存储、共享头、通知和回收容量，再提交解除与销毁；同一存活 source 的多列解除合并为一次迁移，多目标仅解除命中的边。迁移保留其他组件的共享分组、Enabled 位和资源所有权。准备阶段失败保持原图；空准备 Chunk 可复用。普通无关系批删与任意进程级内存耗尽不提供整批回滚保证。
- 多目标 Observer 以边为单位提供 Added、Removed、Destroyed，TRel.Target 标识该边，其他定长槽为规范空值；Clear 对每条有效边发送 Removed。普通 RemoveComponent 清除多目标正反状态并移除存在的列。source 销毁不重复发送 Removed，回调看到完整提交后的图。
- 关系 Observer 在完整提交后、结构锁外通知：空边变有效边为 Added，重绑/整体替换为 Set，解除为 Removed，source 销毁只发 Destroyed。预建空列与重复 Add 不发关系事件；值快照使用完整 TRel。Observer 与组件 Dispose 中的同步 ECS 变更会拒绝，请记录 ECB。销毁中的 Dispose 异常会记录并继续清理已提交状态。
- 组件 Observer 对 Disposable 组件也会触发 Removed/Destroyed 通知，但为避免订阅者读取已释放的资源句柄，回调收到的组件值为清零值；`Removed` 仅由显式 Remove 触发，`DestroyEntity` 走 `Destroyed`。需要观察业务数据时请在非资源字段或业务层记录。
- 托管安全入口拒绝关系列的可写 ref、Span 和 NativeArray 视图，包括 ComponentLookup、QueryResult 与 Chunk/Archetype；普通组件继续可写。关系值使用 `GetComponentReadOnly`、`GetReadOnlyComponentLookup`、`ReadOnlyCompN`、`GetComponentReadOnlyDataSpan/NativeArray` 或 Chunk 查询的 `GetReadOnlySpanN` 读取，更新使用 EntityManager 或 ECB。
- 关系写入递增 RelationshipVersion；重复 Add 相同目标不改变它。带关系的查询与 lookup 在重绑、结构变化、恢复或释放后检查过期，调用方重新获取后继续使用；即使关系索引为空或关系列为空，任何结构变更也一律使关系借用令牌失效（持有的旧 `ChunkResult` / `ReadOnlyComponentLookup` 随即失败）。已取出的 ref readonly、Span、NativeArray.ReadOnly 和原始指针仍是借用，不能跨这些边界保留；原始 Chunk/独立 Archetype 的寿命由调用方保证。
- 已登记 Job 的 Chunk 借用由调度依赖保护；无关 Archetype 的结构变更不会仅因全局版本变化中断这个 Job。主线程检查型视图与只读 lookup 按其捕获版本校验，lookup 不作为跨线程的通用读句柄。
- `NativeArray<T>.AsSpan()` 返回可写 Span 并登记**写**声明（与索引器写入同等对待）；只读用途用 `AsReadOnlySpan()`，它登记读声明、可与其它读者并行。用 `AsSpan()` 做只读会让两个并行读者互报冲突，用 `AsReadOnlySpan()` 做写入则该写不受检测。
- `EntityQuery.CalculateEntityCount` 和 `ToComponentDataArray` 逐实体应用关系与 Enabled 条件；MatchingArchetypes/Chunks 是候选集合。复制的组件数组与反向 NativeList 归调用方所有；`GetRelationsOf(target, Span)` 返回所需总数并写入可容纳前缀，`GetRelationsOfAll` 跨类型去重。
- 托管 IJobEntity/IJobChunk 的 Run/Schedule 精确匹配关系类型、target ID/Version，并与 Enabled 位图取交集。零匹配 Chunk 不执行，部分匹配携带实际长度掩码，尾部无效 bit 清零；IJobEntity 自动应用掩码，IJobChunk 使用传入掩码遍历。重绑后重新计算匹配结果；关系筛选 Job 保守登记为全局读者，保护 source、target 及定位表寿命。原生调度器的托管回调遵循同一规则。
- 掩码只有两种状态，用 `ChunkEnabledMask.HasFilter` 区分：无过滤时 `Length` 为 0、`Bits` 为空，`TryGetNextRange` 给出覆盖整块的一个区间、`IsEnabled` 恒为真；有过滤时按位图逐实体判定。不要把"长度为 0"当作有无过滤的唯一判据（空块同样没有位图），新代码用 `HasFilter`；原生 `EntityMatchMask` 遵循同一语义。
- C++/ISPC 内核支持只读关系列；IJobEntity 关系参数接受值或 in，值参数使用局部副本，ref/out 在编译期拒绝（EJ2021/NT036）。IJobChunk 使用只读 Span/NativeArray getter，原生转译拒绝可写关系 getter。
- 原生关系筛选在 Chunk、Range 和紧凑 EntityBatch 入口按实体匹配，并与 Enabled 条件取交集。关系位图在调度时复制，Enabled 位图在依赖完成后读取；本次过滤缓冲保留到 Job 完成。零匹配 Chunk 不执行，IJobChunk 每个非空物理 Chunk 调用一次并读取传入掩码，IJobEntity 自动过滤。含关系的原生查询保守登记生命周期依赖；重绑后重新构建过滤数据。
- 托管列表也支持 WithRelationship 的精确筛选，位图在调度时按旁表生成；原生内核不访问托管列表。托管列表（`Multiple = true` 且 `MaxTargets = 0`）不能作为 `IJobEntity.Execute` 的关系列参数，编译期由 **EJ2026** 拒绝；`MaxTargets ≥ 2` 的定长槽关系参数仍会生成。单组件关系查询的 ReadOnlyComp1 对列表明确拒绝，业务组件仍可枚举。定长列提供只读参数及 Chunk 访问。
- `GetRelationships(source, Span)`、`CopyRelationships(source, NativeList)` 提供正向目标副本，与反向复制使用相同拥有关系。NativeArray.ReadOnly 字段支持 C++/ISPC 数组 Job，只读借用保留到 Job 完成；GetUnsafeReadOnlyPtr 的调用方负责寿命、同步与只读约定。
- 手写原生 IJobChunk 支持 Length/IsEnabled/位图读取，C++ 支持范围遍历，ISPC 使用受支持的实体循环。显式掩码访问与 AutoSIMD.Enabled 的组合报 NT031；C++ 标量路径使用 `AutoSIMD.Disabled`。
- ECB 提供 SetRelationshipTarget/RemoveRelationship，主线程及托管 Job 可记录；ParallelWriter 版本要求 sortKey。目标设置保留已有业务数据，解除移除列；回放重新校验端点及约束，已失效的 source 跳过。普通并行命令的 key 为 0；同 writer、同 key 保持记录顺序，相同 key 的跨 writer 冲突不承诺胜者。C++/ISPC 内核的 ParallelWriter 方法不做自动转译。
- ECB 的 AddRelationship 对单目标建立/重绑，对多目标追加；带 target 的 RemoveRelationship 删除一条多目标边，ClearRelationships 清空全部多目标边。无 target 的 RemoveRelationship 对多目标清空边、保留定长列。ParallelWriter 提供对应的 sortKey 重载，沿用每命令提交和失败批次消费规则。
- Playback/PlaybackParallel 先在记录锁外等待 EntityManager 已跟踪的 Job，再捕获并消费一批记录；外部 Task 或独立记录 Job 由调用方先完成。命令失败抛 CommandPlaybackException，报告失败下标、writer 下标及后续未执行数；已提交前缀不隐式重放。Observer 新记录的命令留到下一次回放；禁止嵌套回放、在回放中释放 ECB 或移动 writer 表。
- `SpawnFrom(prefab, count)` 与 `CloneEntities(sources)` 共用复制核心，结果去除 Prefab 标记并保留共享值、启用状态及业务数据。源集合须有效且无重复；单目标、定长槽和托管列表中的内部目标映射到副本，外部普通目标保持不变，外部已占用的 ExclusiveTarget 在复制前拒绝。其他业务字段中的 Entity 值按值复制；含所有权 hook 的共享组件不支持复制。复制 Shared 列时同样标记该列变更位（克隆实体可被 `WithChanged<Shared>()` 检出）。
- 复制的资源组件须注册 ICopyable 与 IDisposable hook；OnCopy 接收空目标值，抛异常时目标须可安全析构。钩子中拒绝同步 ECS 变更和可写组件借用，准备失败回收本次资源。整组实体与索引发布后才通知 Added；存储准备导致地址或布局变化时，失败也会保守使旧视图失效。
- 每条关联独立的等级、冷却等可由边实体承载：两个单目标关系指向端点，普通组件保存边数据。两个端点关系声明 DeleteWithTarget 时删除任一端点销毁边、保留另一端点。组复制显式包含边和需要重映射的端点；多条业务调用不是整批事务，同端点边的业务唯一性由应用决定。
- 当前成本基线覆盖 1万/10万/100万 source。百万规模整组复制与宽目标删除存在较高的临时托管分配；随机图与长稳通过不表示这些操作适合每帧执行。基线只描述本机构建，不构成跨框架性能对比。

## ECS 查询和组件布局

- 查询缓存以完整条件区分身份，哈希相同仍比较条件及所需组件的有序列表。缓存项保存条件数组快照；缓存命中的查找借用调用参数，不复制数组。
- 直接给 `QueryBuilder.Disabled` 赋值时，只有原型确实包含对应组件类型的 Chunk 才匹配（`WithDisabled<T>()` 同义）；缺列原型被排除且不抛错，`CalculateEntityCount` 与遍历结果一致。
- `ArchetypeChunk` 的组件 Span、指针、实体 Span 与 `Chunk` 的逐实体访问入口在返回前校验 Chunk 视图租约、查询借用与 Archetype 可读状态；Chunk 被释放、压缩或 Archetype 销毁后，保留的 `ArchetypeChunk`/`Chunk` 视图访问抛 `ObjectDisposedException`（默认/未初始化抛 `InvalidOperationException`）。`Chunk.GetEntity`、`IsEntityChanged`、`MarkEntityChanged` 对越界索引（含 `-1` 与 `EntityCount`）抛 `IndexOutOfRangeException`。
- 原生作业写入的列在进入块体时置列级变更位：`IJobChunk` 由块访问是否只读决定，`IJobEntity` 由参数是 `ref`/`out`（写）还是 `in`（只读）决定。链路是 `ChunkJobData.requiredColumnIndices` + `changedColumnMask`，每块一次 OR，不逐实体记账。只读访问不置位。

- 带变更过滤的查询按当前帧变更位重新筛选，数据变更或清除变更位后，调度缓存会重新收集匹配 chunk。`WithChanged()` 的粒度是 chunk 内任意实体的帧级标记，`WithChanged<T>()` 收敛到 T 那一列的块级标记（每列一位，8 字节/64 列）。

- `ChangedSince(int)` 匹配最后变更世代不小于参数的 Chunk，世代 `0` 表示从未变更。用 `EntityManager.ChangeVersion` 取当前世代。`ClearAllChangedBitMasks()` 清除帧级标记并推进世代。生成的原生内核登记帧级列变更位，查询这些写入使用 `WithChanged<T>()`。
- 组件列、共享值、泛型指针访问和原生转译使用 C# 无托管引用值类型的实际内存布局；`bool` / `char` 保持其 C# 大小。普通组件包含托管引用时注册失败；managed shared 仍存独立旁表索引。未实现 `IDisposable` 的普通组件若（递归）含资源字段（实现 `IDisposable` 的字段或嵌套 struct），SourceGen 报 `EJ2036` 编译错误，组件类型注册/首次使用时也抛 `InvalidOperationException`；`[ECSComponentLifecycle]` 生成 `IDisposable` 或手写 `IDisposable` + 快照/复制钩子的组件仍可注册。
- `SetComponent<T>` 等待相关已登记作业，覆盖前销毁旧值，并更新变更位及版本。`Archetype.Set<T>` 同样先校验槽位/关系并析构旧值后写入，拒绝 shared 与 copy-hook 写；`Archetype.SetRaw`/`SetStorageRaw` 也析构旧值并校验槽位。`Archetype.Set<T>`/`Archetype.SetRaw`/`Archetype.SetStorageRaw` 在写入后派发 Set Observer（使用已写入槽位值）；`Chunk.GetComponent<T>` 与 `Archetype.GetComponent<T>` 返回 `ref readonly T`；可写访问只能经 `Archetype.Set<T>`/`SetRaw`/`SetStorageRaw` 或 `EntityManager` 受控入口。内部批量写入按实体代次检查，跳过已回收 ID 的旧引用。
- `ComponentLookup<T>.SetEnabled` 在实体有活动 Job 时先等待相关 Job，再写启用位；`threadSafe` World 下与结构变更共用 `_structuralOperationLock` 并在写入时持 `_structuralLock`，因此等待+写入期间不会被并发结构变更穿插。它不调用 `BeginStructuralMutation`、不占用查询迭代租约，因此仍可在遍历回调内切换启用位；`ComponentLookup<T>` 仅限主线程，调用方不得与跨线程新作业调度并发。`ComponentLookup<T>` 的可写索引器仍返回 `ref T`，不等待 Job、不持结构锁，调用方须保证无活动 Job 时使用。
- 原生事件缓冲使用相同的 C# 元素大小，当前元素大小须为 4 的整数倍。

### 实体定位和视图生命周期

- `EntityManager.CreateNativeEntityLookup()` 返回 `NativeEntityLookup`。`Locate[id]` 读取 `EntityLocateB`，其中 `ChunkMemory` 是块基址，`ChunkOffsets` 是该原型各列的字节偏移，`SlotInChunk` 是块内行号，`Version` 是实体代次。页缺失时返回空条目。
- 托管调用优先用 `TryGet(id, out chunk, out slot, out version)` 检查范围和占用状态，再与 `Entity.Version` 比较以识别回收复用。`CreateNativeLookup<T>(archetype)` 绑定组件列，`TryResolveValidated(id, version, out pointer)` 同时检查实体代次和原型布局。
- 视图借用当前 World 的存储。先完成访问视图的作业，再做结构变更、恢复或销毁 World。结构变化后重新取得视图与组件指针。`LocateCapacity` 是该定位视图的 ID 上界，页随占用的 ID 分配。

## World 快照

- `TakeSnapshot` 等待已登记作业，保存普通值组件、blittable 共享组件值、可启用状态、单目标、定长多目标、托管目标列表及 World 字符串表。托管共享组件（引用类型值存于 EntityManager 值表）仍报 `NotSupportedException`。
- 拥有原生资源的组件（`IDisposable` / `ICopyable<T>`）必须实现 `IComponentSnapshot<T>`；实现被 SourceGen 自动注册，手写实现可调用 `ComponentTypeManager.RegisterSnapshot<T>()`。快照只写逻辑状态，恢复时由 `ReadSnapshot` 重建资源；裸字节含宿主指针，不落盘。未注册钩子时报 `NotSupportedException`。
- `ReadComponentSnapshot` 的 `value` 必须指向 `default`（新槽位已清零）或已完成销毁的值：框架不再在调用手写 `ReadSnapshot` 前预清零，以便钩子观察并释放旧资源；in-tree 的新槽位与共享 scratch 已满足该前置条件，直接调用该内部入口的新增调用方必须自行保证。
- 实体快照字节为 `EJSNAP06`。组件签名记录类型 ID、大小、程序集类型名、模块标识和载荷编码（原始值或钩子负载）。组件行、启用位图和托管关系端点随快照保存。恢复时校验布局、编码和端点，按共享值组合选块。读取 `EJSNAP05` 时由已注册钩子选择非共享列的载荷编码，仍要求模块和组件布局匹配。World 字符串表随 `WorldSnapshot` 对象保存，不写入 `EJSNAP06` 字节流；恢复实体字节快照时字符串表为空。
- 创建和恢复都验证关系端点完整身份、规范空值、1:1 唯一性及声明的无环约束；普通关系环保留。恢复先装载独立临时存储并构建索引，校验成功后切换；拒绝非法输入时保留当前实体、资源、索引和视图版本。
- Restore 不逐边重放 Observer；成功后推进结构、关系和 Archetype 集合版本。旧存储在切换后释放，析构错误记录后继续清理。World 释放在改变自身状态前等待读者，并拒绝复制/析构钩子内的同步释放。
- 恢复时保留快照中已存在的完整实体身份。普通创建和批量克隆共用 ID 分配规则，先复用已回收 ID，再用后续连续 ID，抵达上界后使用稀疏快照留下的空闲区间。新发放 ID 时参考本 World 已发放的最高代次，防止陈旧句柄命中新实体。
- `WorldSnapshot.SizeBytes` / `DataBytes` 给出快照总占用估算与负载字节数；生成与恢复都校验总占用不超过 `WorldSnapshotLimits.MaxBytes`（默认 256 MiB，进程级可调）。生成超限抛 `InvalidOperationException`，恢复超限抛 `InvalidDataException`；恢复外部来源快照前可按需调低预算。

## 原生文本数据

- `StringId` 是 4 字节 unmanaged 值，`Value` 是公开只读整数；零值 `None` 未解析。数值 ID 只在发出它的 World 内有效，不能跨 World 通用。相等、哈希和比较只比较 `Value`。
- `World.Strings` / `EntityManager.Strings` 是当前 World 的表。`GetOrAdd(string)` 对相同文本返回相同 ID；`Get(StringId)` 对 `None`、越界或其他表 ID 抛出 `ArgumentOutOfRangeException`；`TryGet`、`TryGetId`、`Count` 可用于无异常查询。空字符串合法；`null` 和含孤立 UTF-16 代理项的文本被拒绝。表只在宿主线程使用，不是线程安全容器。
- `TakeSnapshot` 保存全部字符串表条目（包括没有组件引用的条目）；`Restore` 在同一提交中恢复实体和表，数值 ID 保持不变，快照之后新增的条目回滚。两个 World 恢复同一快照后各自持有独立表。
- `FixedString64` / `FixedString128` 是 UTF-8 内联短文本，容量 64/128 字节。`TrySet(string)` 超长返回 false 且保留当前值，`From(string)` 超长抛出 `ArgumentException`。`AsReadOnlySpan()` 对越界长度抛出 `InvalidOperationException`；`ToString()` 还对非法 UTF-8 抛出该异常。
- `FixedString64` 大小为 72、`FixedString128` 为 136，`Length` 位于偏移 64/128，前面是 `ulong Word0...`。它们不使用指针、固定缓冲区或 `[InlineArray]`；位置和布局可由 NativeTranspiler 的 C++/ISPC 结构定义与 `static_assert` 检查。
- 组件中的 `StringId` 在 Debug JSON 和 `DumpEntity` 中解析为文本；引用未解析 ID 时导出抛出 `InvalidDataException`。
- `[ECSComponentLifecycle]` 用于 partial unmanaged `IComponentData` 或 `[ECSComponent]`，由 SourceGen 生成并注册 Dispose / Copy / Snapshot。字段须可写且非指针；资源字段须同时具备 `IDisposable` 与公开实例钩子 `OnCopy(in TField, ref TField)`、`WriteSnapshot(BinaryWriter)`、`ReadSnapshot(BinaryReader)`，自定义类型也可实现 `ICopyable<TField>`、`IComponentSnapshot<TField>`。`EntJoy.Collections` 的 `NativeList<T>` 与五个资源容器已提供公开钩子，不实现 ECS 接口也可组合。不支持泛型、嵌套组件、record struct、readonly struct、fixed buffer 或组件自身已有生命周期钩子，错误由 `EJ2031`–`EJ2035` 报告。

## EventStream

- `SendEvent`、`NextFrame`、`ReadBuffer` 和 `Dispose` 内部已串行化，可安全地并发调用；但应用层仍应在换帧后再消费上一帧数据。
- 调用 `NextFrame` 前必须确保本帧事件生产已结束。`ReadBuffer()` 返回上一帧的只读借用，须在下一次 `NextFrame()` 或 `Dispose()` 前消费完毕。
- `EventStream.Dispose()` 后不得再发送、读取或 drain 事件。
- `World.SendEvent` 返回 bool，满容量（默认 1024）返回 false；累计丢弃数通过 `EventStream<T>.OverflowCount` 观测（丢弃是显式、可观测的，不是静默行为）。
- `[RunWhen(typeof(T))]` 系统在「上一帧有 T 事件」时运行（一帧事件延迟）；事件计数由 `World.SendEvent` 在帧末自动统计，无需手动 `EventCounter.Increment`。
- 原生转译的 job 里，`SendEvent<T>`（`SystemAPI.SendEvent`）只在 `IJobChunk` 中生成事件缓冲写入；所有非 `IJobChunk` job（`IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobEntity`）与静态方法调用报 **NT050**。这些形态请把事件写入移到主线程 `World.SendEvent`，或把工作放进 `IJobChunk`。

## 原生内存和容器

Chunk 列对齐和间隔依据硬件缓存参数确定，信息不可用时默认采用 64 字节缓存行、4096 字节检测周期。参数来源、容量计算与适用边界见 [ECS Chunk 缓存布局](ECS-Chunk-Cache-Layout.md)。

- `NativeArray`、`NativeList`、`UnsafeList` 和 `DeferredCommandBuffer` 的长度、索引、容量和字节数必须是非负且不发生整数溢出；复制区间必须完全落在源/目标范围内。
- 容器由其所有者在作业完成后调用 `Dispose()`。`NativeList.AsArray()` 借用当前缓冲区，列表移动缓冲区或释放后视图失效。扩容后重新取得视图与 Span。
- `NativeList<T>` / `UnsafeList<T>` 托管操作与原生 `UnsafeList<T>` 使用同一扩容公式 `min(maxCapacity, max(4, max(min, 2 * Capacity)))`、`maxCapacity = Int32.MaxValue / sizeof(T)` 和 BufferVersion 规则：新缓冲区分配、SetCapacity、TrimExcess 实际收缩或 Dispose 递增版本；原地 Add/Insert/RemoveAt/RemoveAtSwapBack、Resize 缩小、Clear 和容量足够时的 EnsureCapacity 不改变版本。原生写入直接更新共享控制块，因此托管持有的旧 `AsArray` 视图在原生扩容或收缩后同样失效；Clear 仅将 Length 置 0，不释放容量、不清零旧缓冲区且不失效视图。
- `NativeList<T>` 的 C++ 原生操作白名单为 `Add`、`Insert`、`RemoveAt`、`RemoveAtSwapBack`、`Clear`、`Resize`、`EnsureCapacity`、`TrimExcess`、`GetUnsafePtr`、`Length`、`Capacity` 与索引器；任务中调用 `Dispose`、`AsArray`、`AsSpan`、`AsReadOnlySpan`、`GetListData` 或 `IsCreated` 报 NT048。C++ 与托管 C# 异常不能跨 ABI 传播：原生方法遇到非法索引、负长度、容量溢出、分配器回调缺失或分配返回空指针时立即 fail-fast 终止进程，不静默返回或提交部分变更；托管方法抛对应异常并保持列表原状。原生写绕过 C# 安全句柄，只允许单一写者且宿主在任务期间不并发访问同一列表；跨 Job 写必须显式依赖排序。
- `NativeList<T>` 只使用 `Persistent` 分配器。`Clone()` 与 `OnCopy(in src, ref dst)` 分配独立缓冲区并保留源容量；未创建或已释放的源得到 `default`。`WriteSnapshot` 写入 magic、版本、逻辑长度与逐元素原始字节；`ReadSnapshot` 在临时独立列表中完整校验并解码，分配容量等于恢复长度，全部成功后才释放旧状态并替换目标，旧别名和旧视图随旧句柄失效；头错误、长度越界或截断保持目标不变。快照不包含容量、指针、安全句柄或 BufferVersion；普通结构体赋值仍共享底层列表。这些生命周期 API 不依赖 ECS 组件接口，ECS 生成器按公开钩子识别资源字段。
- `NativeList<T>.Length` / `Capacity` 的托管 getter 参与作业冲突检查：有活动写者时主线程读取会抛冲突。`GetListData()` / `GetUnsafePtr()` 是调度绑定入口，明确豁免运行时冲突检查（生成绑定在依赖作业仍可能写入时调用它们）；应用代码调用时须自行保证同步，不要用它们绕过冲突检测。
- 容器快照解码先校验分配预算再分配：`NativeSnapshotLimits.MaxAllocationBytes`（默认 `256 MiB`，进程级可调）限制单次分配；可定位流还校验 `count * elementBytes <= remaining`。超预算抛 `InvalidDataException`、截断抛 `EndOfStreamException`，目标保持不变；不可定位流只应用预算上限。调度器/ECS 的 World 级快照不经过这些上限（只涉及组件钩子内嵌的容器快照）。
- 原生转译的 job 字段、参数与局部不接受 `UnsafeList<T>`：生成期报 **NT051**，可写列表请用 `NativeList<T>`（只读数组用 `NativeArray<T>`）。**NT048** 仅针对 `NativeList<T>` 使用了仅托管成员的情况（`Dispose`、Span/Array 视图、`GetListData` 等）。
- 托管容器的安全槽按系统页大小与槽位尺寸推导的页宽按需增长，已分配页保留供复用。释放、Temp 重置和作业声明清理均核对索引和代次。槽位代次耗尽后退役。
- `PersistentAllocator.Free` 只应接收 `PersistentAllocator.Alloc` 返回的 payload 指针。其他 allocator、CRT 或第三方 DLL 的指针必须使用其对应的释放函数。裸 `Free(void*)` 无法区分「陈旧指针」与「当前拥有者」：未知/已释放指针计入 `Stats.Foreign` 后返回，不释放内存。
- 需要二次释放/同址复用防护时使用带代次的凭据：`var handle = PersistentAllocator.AllocTracked(size)`，释放时调用 `PersistentAllocator.FreeTracked(in handle)`。payload 存活但代次不匹配（陈旧凭据或同址复用）计入 `Stats.Stale` 并返回 false，不释放当前拥有者；payload 不在表中计入 `Stats.Foreign` 并返回 false。池化同时受每类 64 块与 `PoolBudgetBytes`（默认 64 MiB）限制，超预算或超大块直接归还 OS；`TrimPooledMemory()` 清空全部池缓存并返回释放字节数，`PooledBytes` 为当前池内常驻字节。
- Persistent 分配记录保存在独立表中，未登记的指针不会被释放。原生容器按标签调用 `NativeDll` 注册的分配和释放回调，同一标签的回调只能以相同函数重复注册；缺少回调或注册不同回调会终止进程。原生分配回调签名为 `(size, alignment, outOwnerToken)`，释放回调签名为 `(ptr, ownerToken)`；`alignment` 为 2 的幂（≤4096），不满足对齐时 fail-fast；`UnsafeList` 扩容按 `alignof(T)` 申请、保存返回的 owner token 并在释放/扩容旧缓冲区时回传；token 不匹配不会释放当前拥有者。
- `Temp` 和 `TempJob` 共用 `TempAllocator`。最后一个活动 World 帧退出时先等候 World 已登记作业，再回收临时内存。直接由 `JobScheduler` 提交、使用 Temp 内存的作业不归 World 记账，调用方须在手动 `Reset()` 前完成这些作业；手动重置只在帧间由非作业线程调用。C# `NativeList` 使用 `Allocator.Persistent`。
- 原生回调调用托管分配器，分配时抛出的异常不能跨原生调用边界传播，内存不足可能终止进程。部署时须使用同版本的托管程序集、`NativeDll`、原生头文件和 `NativeTranspiled`。
- `NativeArray.FromExternalPtr` 创建的视图不拥有外部内存；调用方必须保证该指针在所有读写和 Job 完成前保持有效。
- 以下五个资源容器由 `EntJoy.Collections` 命名空间与程序集提供，只实现 `IDisposable`，公开 `OnCopy`、`WriteSnapshot`、`ReadSnapshot` 作为 Collections 生命周期钩子；它们不实现 ECS 组件接口。
- `NativeReference<T>` 拥有单个 unmanaged 值，复用单元素 `NativeArray<T>` 的安全句柄；宿主单线程读写 `Value`，只读 Job 只调用 getter。`OnCopy` 分配独立存储，`Dispose` 释放底层所有权；`WriteSnapshot` 只写逻辑值的原始字节，`ReadSnapshot` 用 `Allocator.Persistent` 重建。NativeTranspiler 的 C++ Job 把字段映射为单元素 `NativeArrayView` 并读取 `.Value`；ISPC Job 通过元素指针首项只读同样值。`Length` 与 `GetUnsafePtr()` 仅供绑定与 ABI 写入使用。`AutoSIMD = Enabled` 保留 C++ 后端，不能向量化的容器访问标量回退；ISPC 只支持读取 `.Value`，C++/ISPC 的 `Value` 赋值、自增自减写操作均报 NT041。
- `NativeHashMap<K,V>` 的键值必须 unmanaged；键按原始字节哈希和比较，不调用 `GetHashCode` / `Equals`。键和值的填充字节须稳定，优先使用 `default` 初始化或用无填充类型。表采用开放寻址线性探测与墓碑删除，容量为不小于 4 的 2 次幂；`TryAdd` 不覆盖已有键，`TrySetValue` 只更新已有键；`Remove` 后旧键不可查询，插入可复用墓碑；`Count` / `Capacity` 反映逻辑数量和分配容量。宿主单线程写，只读 Job 可并发读；结构体副本共享同一张表，Clone 通过 `OnCopy` 独立重建。快照按 key 原始字节序写逻辑键值，不写指针、容量或哈希布局，`ReadSnapshot` 用 `Persistent` 重建；截断或重复键的快照失败时保留原表。`Temp` / `TempJob` / `Persistent` 均可作为宿主分配器。NativeTranspiler 的 C++/ISPC Job 与 C++/ISPC 静态方法支持读取 `Count`、`Capacity`、`TryGetValue(key, out existingLocal)` 与 `ContainsKey(key)`；调度时把条目指针、容量和计数复制为只读视图，`out` 变量必须预先声明。C++ 直接调用视图方法/字段；ISPC 函数接收不透明视图句柄并调用 wrapper 生成的只读 helper，uniform key 直接查询，varying key 通过 ISPC 内联逐 lane 标量化后查询标量 helper；C++/ISPC 静态方法从托管参数控制块构造局部只读视图。`TryAdd` / `TrySetValue` / `Remove` / `Clear` 等写操作在生成期报 NT043；`AutoSIMD.Enabled` 保留 C++ 后端并可用。原生读取不登记受管理的逐 Job 安全读声明，调用方必须在任务完成前保证表存活且无写入或释放。
- `NativeHashSet<T>` 复用 `NativeHashMap<T,byte>`，因此键的原始字节哈希、填充字节要求、容量规则、线性探测、墓碑删除、扩容和结构体副本共享语义与哈希表一致。`Add` 对已存在元素返回 false 且不增加 `Count`；`Contains`、`Remove`、`Clear`、`Dispose` 的行为与哈希表同名语义一致。Clone 独立分配；快照复用哈希表的排序逻辑格式，只保存元素集合；`ReadSnapshot` 用 `Persistent` 重建，截断或非法内容失败时保留原集合。NativeTranspiler 的 C++/ISPC Job 与 C++/ISPC 静态方法支持读取 `Count`、`Capacity`、`Contains(item)`；C++ 直接调用只读视图，ISPC 通过不透明视图句柄与 wrapper 生成的只读 helper 查询，varying item 通过 ISPC 内联逐 lane 标量化；C++/ISPC 静态方法从托管参数控制块构造局部只读视图。`Add` / `Remove` / `Clear` 等写操作报 NT045；`AutoSIMD.Enabled` 保留 C++ 后端并可用。调度时复制只读视图，不登记逐 Job 的托管安全读声明；任务完成前不得写入、释放或让集合失效。
- `NativeQueue<T>` 是单线程可增长 FIFO，`Enqueue` 在容量不足时按 2 次幂扩容并保持 FIFO，空时 `TryDequeue` / `TryPeek` 返回 false、`Dequeue` / `Peek` 抛 `InvalidOperationException`。初始容量为负抛 `ArgumentOutOfRangeException`，容量规范为不小于 4 的 2 次幂。`NativeRingQueue<T>` 是固定容量有界 FIFO，容量必须大于 0；满时 `TryEnqueue` 返回 false、`Enqueue` 抛 `InvalidOperationException`，空时出队/查看返回 false 或抛异常。环形队列支持一个生产者线程与一个消费者线程并发，`TryEnqueue` 仅由生产者调用、`TryDequeue` 仅由消费者调用；多生产者、多消费者、并发读写同一端、并发写 `Clear` / `Dispose` / 快照均不支持。队列结构体副本共享同一状态，独立复制用 `OnCopy`；`Clear`、`Dispose`、独立复制与快照要求所有生产者/消费者已停止。两者只实现 IDisposable，并通过公开 OnCopy、WriteSnapshot、ReadSnapshot 提供 Collections 生命周期钩子，支持 `Temp` / `TempJob` / `Persistent`；快照按逻辑 FIFO 写原始元素（填充字节须稳定），截断或非法快照失败时保留原队列。托管侧通过 NativeArray 缓冲区和安全句柄管理生命周期；并发操作在队列约定下不加锁，调用方负责排队结束后再触发释放。
- NativeTranspiler 队列互操作支持 Cpp 后端与 ISPC 后端的只读访问；`AutoSIMD.Enabled` 保留 C++ 后端并可用。`NativeQueueReadOnlyView<T>` / `NativeRingQueueReadOnlyView<T>` 均为 32 字节，首字段是 C# `_header` 对应的 NativeArray 头；控制块为 48 字节（Queue: Buffer@0、Head@32、Tail@36、Count@40；Ring: Buffer@0、另存 64 位 Head@32 / Tail@40）。视图直接读取托管队列当前控制块，不拷贝元素、不拥有存储、不执行扩容或释放。
- C++ 与 ISPC Job 及 C++/ISPC 静态方法可读的成员仅为 `Count`、`Capacity`、`IsCreated`、`IsEmpty`、`NativeRingQueue.IsFull` 与 `TryPeek(out existingLocal)`（已有局部变量或参数，不支持内联 out 声明）；C++ 翻译为 `Count()` / `Capacity()` / `IsCreated()` / `IsEmpty()` / `IsFull()` / `TryPeek(T&)`。ISPC 函数接收 `uniform int32* uniform <字段>_handle`，wrapper 传入上下文只读视图地址或静态参数对应的只读视图地址，并定义按 Job/方法与字段唯一的 `extern "C" uniform` 只读 helper；ISPC 成员与 `TryPeek` 调用对应 `count` / `capacity` / 状态 / `peek` helper。C++/ISPC 静态方法通过 `MakeNativeQueueViewFromManaged` / `MakeNativeRingQueueViewFromManaged` 从值或 `in` 的托管队列参数构造局部只读视图。入队、出队、Peek 抛异常版本、Clear、Dispose、Clone、快照、复制或任何其他实例调用均报 NT047，不生成静默不兼容代码。视图不允许作为原生队列 ABI 写入端点。
- 原生读取要求宿主在对应 Job 执行期间不并发修改队列；RingQueue 的 SPSC 写入语义仍只在托管线程按生产者/消费者分工使用。原生夹具在真实 C++/ISPC 作业与 ISPC 静态方法中验证了非空/空状态、容量、Peek 首元素与 Ring 满状态；第 4 项“原生队列写入 / SPSC 互操作”本轮不实施，仅保留此文档边界，不能据此推断原生并发 Enqueue/TryDequeue 已受支持。
- `NativeRingQueue<T>` 在默认 Debug/Release 构建（定义 `ENTJOY_SAFETY` 或 `ENTJOY_SAFETY_BOUNDS`）下把 SPSC 约定变成运行时断言：`TryEnqueue` 绑定/校验生产者线程，`TryDequeue`/`TryPeek` 绑定消费者线程；同一角色被另一线程并发占用或同线程重入抛 `InvalidOperationException`。`Clear`、`Dispose`、`OnCopy`、`WriteSnapshot`、`ReadSnapshot` 要求队列静止（没有进行中的生产者/消费者调用），否则抛错。`Capacity`、`Count`、`IsEmpty`、`IsFull` 是只读状态查询：生产者/消费者角色进行中也可调用，返回原子读的近似快照；仅在上述管理操作进行中抛错。角色在调用结束时清除；无安全宏的基准构建保持空实现。
- `NativeQueue<T>.WriteSnapshot(null)`、`NativeQueue<T>.ReadSnapshot(null)`、`NativeRingQueue<T>.WriteSnapshot(null)`、`NativeRingQueue<T>.ReadSnapshot(null)` 均抛 `ArgumentNullException`。
- `NativeHashMap<K,V>` / `NativeHashSet<T>` 的键按**位模式**比较与哈希：`-0.0` 与 `+0.0` 是不同键，不同 payload 的 NaN 不等，结构体 padding 字节参与比较（含 `bool`/枚举字段、嵌套 struct 时尤其注意）。键类型优先选择无填充布局并用 `default` 初始化；Debug 构建对含 `float`/`double` 字段的键类型输出一次 `Debug.WriteLine` 提示（Release 不产生调用）。
- 五个资源容器（`NativeReference`、`NativeHashMap`、`NativeHashSet`、`NativeQueue`、`NativeRingQueue`）的 `OnCopy` 与 `ReadSnapshot` 一律使用 `Allocator.Persistent` 重建副本，与源容器的分配器无关；从 Temp/TempJob 宿主复制的副本在 Temp 回收后仍然有效。`NativeList<T>` 同样只使用 Persistent。
- `NativeArray<T>.Borrow(..., NativeArrayAccess.Read)` 得到的只读借用（`BorrowedRead`）经 `GetSubArray()` / `Reinterpret()` 派生的子视图保持只读（写入抛 `InvalidOperationException`）；`NativeArrayAccess.ReadWrite` 借用（`BorrowedWrite`）的子视图可写。只读限制不受安全宏影响。

## 并行读写冲突检测

- 受检查的托管容器访问会校验存活代次和视图版本。对同一容器的多个只读作业可并行，有写入时用作业依赖安排访问顺序。
- 作业首次通过索引器或 Span 接口读写容器时登记访问。活动写声明阻止其他作业登记写入。主线程访问或释放容器也会被活动的读写声明拦截。
- 声明在完整作业结束时释放，后继作业随后可登记。提交后到首次访问前，调用方仍须靠依赖或 `Complete()` 保持数据和容器有效。
- 同一作业的并行分块共用上下文，由调用方保证各分块的写入范围互斥。原生指针和框架内部豁免的 Chunk 视图也由调用方保证访问顺序和边界。
- Debug 默认启用 `ENTJOY_SAFETY`，Release 默认启用 `ENTJOY_SAFETY_BOUNDS`。两种构建都执行句柄、边界和作业访问检查。登记与回收机制见 [NativeArray 索引安全检查](NativeArray-Index-Safety-Overhead-and-Fixes.md)。

## ECS 原生内核（`NativeTranspile`）访问契约

### 逐组件 enable 位图（P1-6 / P1-7）

- 原生侧取位图：`ArchetypeChunk.GetEnableBitMapPtr<T>()`。托管实现直接返回 chunk 内的真实位图指针；
  原生内核被转译为 `reinterpret_cast<unsigned long long*>(__chunkData->requiredEnableBitMaps[requiredIdx])`
  （entity-batch 适配器为 `__batchData->enableBitMaps[requiredIdx]`）。
- **布局**：每实体 1 bit、64 实体/字；位 i 对应 chunk 内第 i 个实体。组件不是 enableable 时返回 `nullptr`（不抛异常）。
- **required 序号对齐**：位图数组与 `requiredComponentArrays` **同序**（`CollectChunkNativeArrayTypes` 会同时收集
  `GetComponentDataNativeArray<T>()` 与 `GetEnableBitMapPtr<T>()` 的类型）⇒ 同一 job 里两者对同一组件取到的序号一致。
  若某类型不在 required 列表却调用了位图 API，**生成期直接抛错**，不会静默取错列。
- **写位图的并发纪律**：位图是 chunk 内存的一部分。按实体逐位 `w = bits[word]; bits[word] = w | bit;` 时，
  多个 lane 命中同一字会互相覆盖（丢更新）。正确做法二选一：**按 64 位字整体写 + 字值是该字索引的纯函数**
  （两个 lane 命中同一字也写入同一个值 ⇒ 幂等），或保证**同一字只被一个 lane 写**。
- 托管侧 `IsComponentEnabled<T>` / `WithEnabled<T>()` 读的是同一份位图 ⇒ 原生写后托管侧立即可见。

### ECB 并行记录（`ParallelWriter`）

- **writer 表**：`ParallelWriter` 的值里存的是 writer 表内的地址，因此发放过任何一个 writer 之后
  `EnsureParallelWriters` 不能再扩容（会拒绝并说明原因）；容量必须在创建 writer 之前一次性给足，或换一个新的 buffer。
- **单线程形态**（`CreateParallelWriter(index)`）：一个 writer 同一时刻只能被一个线程使用，违反抛异常；
  staging 可扩容；支持销毁、组件写入及单/多目标关系命令。
- **跨 tile 共享形态**（`CreateSharedParallelWriter(index, stagingCapacityBytes, destroyCapacity)`）：
  预留在短自旋临界区内完成（无需线程独占）；**不扩容**（并发下无法安全搬移整块 staging）
  ⇒ 两个容量必须一次给足。统一预留保证两个不变式：`Offset ≤ Capacity`、`DestroyCount ≤ DestroyCapacity`；
  占位失败发生在写字节之前 ⇒ 失败只抛异常，既不越界写、回放也不会越界读。
- **命令顺序**：关系命令按 sortKey 回放，普通命令的 key 为 0；同一 writer、同 key 保持记录顺序。
  共享 writer 同 key 的跨 lane 记录顺序由预留先后决定，相同 key 的跨 writer 冲突不承诺胜者。
  仅含普通命令的批次按 writer 索引及记录顺序回放，并合并连续销毁槽。
- 记录期不得做结构变更；回放由主线程调用 `PlaybackParallel`。

### `DeferredCommandBuffer` 的值回放路径

- `SetComponentRange` 与 `AddComponentRaw(Entity entity, int typeId, byte* value, int elemSize)` 都按**原始字节**落列
  （无反射、无装箱、无 `Type` 解析）。字节数必须与组件实际大小一致（记录侧取 `Unsafe.SizeOf<T>()`），
  否则会按错误的 stride 写列。
- 未知 `typeId` 会在 `ComponentTypeManager.GetTypeByComponentType` 处抛 `KeyNotFoundException`（响亮失败）。

### `Interlocked.CompareExchange` 的参数序

- C++ 和 ISPC 后端生成的 `Interlocked.CompareExchange(ref location, value, comparand)` 与 C# 语义一致。比较值 `comparand` 匹配时写入 `value`，返回交换前的值。
- C++ 生成调用按 `(location, comparand, value)` 传参，以匹配原生宏签名。

## World 调试快照

`EntityManager.ExportDebugJson()` 在宿主线程调用，等待已登记作业后导出当前实体、版本和组件。字段来自组件元数据，仅包含生成器支持的公开字段；私有字段、指针和其他不受支持的字段不会导出。`fieldsAvailable` 表示存在可用的字段元数据，并不表示组件所有字段均已导出。共享托管组件和关系组件只导出类型。非有限浮点数以字符串表示。

`WorldDebugServer` 显式创建后监听本机并生成随机访问令牌（`AccessToken`；构造时也可传入不少于 16 个非空白字符的自定义令牌）。请求必须匹配 `Host: localhost:<port>`（否则 403），并通过 `X-EntJoy-Token` 头或 `?token=` 查询参数携带令牌（否则 401）；页面 `/inspector?token=<令牌>` 会把令牌带入同源数据请求。宿主线程在安全点调用 `Publish(world, systemRunner = null)` 发布快照、调度图与 Job 采样；`GET /world`、`GET /schedule`、`GET /jobs` 返回最近发布的数据，首次发布前均返回 503；`GET /` 与 `GET /inspector` 返回内嵌只读查看器页面。HTTP 线程不访问 World，调用方负责更新快照和释放服务。此接口只用于可信的本机调试。

## ECS 遍历基准

`tools/EcsComparison/Run-TraversalMatrix.ps1` 构建并串行运行 EntJoy、Arch、Unity 的单线程同步遍历。每条路径独立初始化；实体数为 1,024 和 100,000，组件数为 2 和 3。双组件执行 `A += B`，三组件执行 `A += B + C`，初始 `B=1`、`C=2`。循环只修改 A；EntJoy Query 的 B/C 使用 ReadOnlyComp，Entity Job 使用 in 参数，直接 Chunk 使用 ReadOnlySpan；EntJoy Chunk Job 的 B/C 使用 Span，循环只读。查询无过滤，只有一个匹配 Archetype；初始化和验证不计时。

各框架使用默认 Chunk 容量。100,000 个实体时，EntJoy 和 Unity 均为 782 个 Chunk，Arch 双组件为 100 个、三组件为 125 个。计算算法、计时协议和验证一致；查询、安全检查、存储布局和运行时各自保留。EntJoy 与 Arch 使用 .NET 8 CoreCLR，Unity 使用 Editor Mono；Unity 数据包含系统 Update 入口，不能将两种托管运行时的差距全部归因于框架。

每条路径先运行一次并逐实体验证，再预热 512 次，测量 12 组，每组执行 1,024 次。分配另测 1,024 次，之后验证全部实体的 A 结果及 B/C 输入。共运行两轮，第二轮在各运行批次内反转入口顺序。汇总保留每轮中位数、两轮中位数的均值及轮间比值。`DOTNET_TieredCompilation=0` 固定优化 JIT。本次 Unity 部分早期测量与构建、测试重叠；最终 .NET 测量在本任务的构建、测试结束后单独运行。机器同时存在其他 Unity 进程，结果受后台负载影响，用于定位差距，排名需结合轮间波动判断。

环境为 Windows 11 26100、AMD Ryzen 7 8845H、.NET 8.0.30、Arch 1.2.8.1-alpha、Unity 2022.3.62f3、Entities 1.4.6、Burst 1.8.28。Unity Burst 安全检查保持开启；EntJoy C++ 使用 Release ClangCL。C++ 入口要求实际原生导出存在，缺失即失败。

```powershell
& tools/EcsComparison/Run-TraversalMatrix.ps1
```

使用 `-QueryFocus` 可单独运行 Unity Burst Query 与 .NET 遍历矩阵，结果在 [traversal-focused-summary.csv](../../tools/EcsComparison/results/traversal-focused-summary.csv)。该结果按入口、后端和内核分别记录；普通 Query 与 SIMD Job 分开验收。

完整矩阵的 128 条结果（含各组样本）保存在 [traversal-matrix.csv](../../tools/EcsComparison/results/traversal-matrix.csv)，64 条双轮汇总在 [traversal-summary.csv](../../tools/EcsComparison/results/traversal-summary.csv)，环境与原生模块标识在 [traversal-environment.txt](../../tools/EcsComparison/results/traversal-environment.txt)。全部结果逐实体验证通过，预热后当前线程托管分配均为 0 B/次。以下为同一矩阵的结果，单位为 μs/次，取两轮中位数的均值；数值越小越快。

Query 入口分别记录 EntJoy `Query foreach`、Arch `InlineQuery`、Unity `SystemAPI.Query`，另列 Entity Job。Arch InlineQuery 是批量回调入口；EntJoy foreach 当前只有 C# 入口，C++ 数据对应 Job。

数值不写进本文档：读 [traversal-matrix.csv](../../tools/EcsComparison/results/traversal-matrix.csv)，按 `framework`、`api`、`backend`、`kernel`、`entities`、`components` 六个键筛选后再比较。同一入口在不同 `kernel` 下相差可达数倍（`foreach` 有 Scalar 与 AutoSIMD 两个内核），`backend` 不同的行不能互相替代（C#、C++ 转译、Mono、Burst）。更新本节时用 `Run-TraversalMatrix.ps1` 重跑并重新取数，不沿用旧值。

Chunk 分别记录 EntJoy `QueryChunks`、Arch 直接 foreach、Unity Chunk 数组遍历，以及 Chunk Job。数值同样以 CSV 为准，按上述六个键筛选。

Unity 直接遍历在每次调用内执行 `ToArchetypeChunkArray(Allocator.TempJob)`、遍历并释放数组，计时包含数组创建和释放。Unity 也提供复用 NativeList 的 `ToArchetypeChunkList`，该入口未测；当前数组结果不能代表 Unity 所有直接遍历方式的性能上限。

EntJoy 直接遍历用法：

```csharp
foreach (var chunk in world.QueryChunks<A, B>())
{
    var a = chunk.GetSpan0();
    var b = chunk.GetReadOnlySpan1();
    int count = chunk.Length;
    for (int i = 0; i < count; i++) a[i].Value += b[i].Value;
}
```

`QueryChunks` 支持直接 C# 遍历；关系过滤会抛出 `NotSupportedException`，需使用实体查询。分配列只统计当前线程的托管分配，不包含原生数组或原生调度内存。预热后，同步无过滤 C++ `IJobEntity.Run` 和 `IJobChunk.Run` 在两个实体规模、双三组件、两轮测量中均为 0 B/次。无依赖的即时同步 Chunk 调用通过缓存引用计数保活，由调用方在 `finally` 中释放；异步调用通过租约对象和完成回调保活。

验收目标：C# Query foreach 耗时不超过 Unity Burst SystemAPI.Query；EntJoy 最快的 C# 遍历耗时不超过 Arch 最快的 C# 遍历。分别比较大小规模和双三组件，并标明 Query、Job 与直接 Chunk 入口及实际内核。预热后托管分配为 0 B/次。

EntJoy / Arch 的同形式配对结果保留在本机记录中，当前未随仓库分发。该轮比较 Query 区间枚举器与结构体回调，组件数为 2 和 3，实体数为 100,000；全量矩阵中的 Unity、Flecs、EnTT 和 Job 结果仍按各自记录批次解释。

## 结构变更基准

`tools/EcsComparison` 的 `--struct <实体数> <轮数>` 量四项逐实体结构变更：创建实体、销毁实体、添加组件、移除组件。两侧使用相同的逐实体调用语义，且都传**预解析的组件类型**（EntJoy `NewEntity(ComponentType[])`/`DestroyEntity`/`AddComponent`/`RemoveComponent`，Arch `Create`/`Destroy`/`Add`/`Remove`）；EntJoy 的 `NewEntity(params Type[])` 重载会在每次调用解析类型，与 Arch 的入口不同形，不用于对照。复位（预建或销毁）一律在计时之外，单次计时按轮取最小，输出每实体纳秒，并逐操作交错两侧、输出同批比值。首轮是预热轮、不计入：首轮既带 JIT 增量，又落在全新建的 Chunk 上（复用槽位无需清槽），与后续轮不是同一份工作。默认 5 轮，同一构建重复三次的比值波动在 ±0.07 内。两侧都用非线程安全 World，EntJoy 的结构锁因此不计入读数。Unity 未纳入，需要 Editor batchmode。

```powershell
dotnet run -c Release --project tools/EcsComparison/EcsComparison.csproj -- --struct 100000 5
dotnet run -c Release --project tools/EcsComparison/EcsComparison.csproj -- --query-snapshot 100000 300
```

结构变更路径的每次调用包含 Archetype 迁移、实体搬运与借用失效；遍历性能不反映这部分成本，两者需分开验收。`--query-snapshot` 单独量「结构变更后的首次查询」与「紧随其后的查询」：前者重建 Chunk 快照、后者复用，差值即逐帧结构变更世界每查询每帧的重建成本，`--struct` 的批量结构变更看不到它。

当前实现与 Arch 的相对位置：创建约 1.00 倍、添加组件约 1.10 倍、移除组件约 0.83 倍、销毁实体约 0.89 倍（10 万实体、5 轮成对取最小，`tools/EcsComparison/results/struct-entjoy-vs-arch-20261116-b.log`）。四项差额全部落在入口层：结构锁、Job 记账、原生镜像位置表写入，三者都是线程安全与原生定位所必需的；搬移本身（迁移、swap-pop、写新组件值）与 Arch 同序同量。具体数值随实现变化，用上面的命令重新测量，不引用文档里的旧值，也不与 `obj/` 下的历史记录混用。

内存回收时机：销毁实体与移除组件保留空 Chunk 与 slab，避免为了合并 Chunk 而给其中每个实体重写位置索引。普通原型新增实体复用已有未满 Chunk；扫描游标在删除时回退，压缩和整批清空时重置。指定共享值的实体通过共享值匹配器选择未满 Chunk；未指定共享值的入口沿用末块分组。内存通过 `EntityManager.CompactChunks(float thresholdPercent = 30f)` 显式归还：它把利用率低于阈值的 Chunk 合并到前面共享值组合一致的未满 Chunk，并移除、归还空 Chunk。关卡切换、批量卸载后可按内存预算在安全点调用压缩。Archetype chunk slab 由 `ChunkMemoryPool` 池化，`ChunkMemoryPool.ReservedBytes` / `PooledBytes` 暴露当前占用，`ChunkMemoryPool.Trim()` 将空闲块归还 OS。

## 成对 A/B 与统计口径

`--ab-pair <臂A> <臂B> <轮数> [容量]` 在同一进程内只运行两臂，并逐轮反转执行顺序。2026-11-21 的同形式遍历复测使用 7 轮，每臂先预热 512 次，再执行 12 组、每组 1,024 次；每轮耗时取 12 组中位数，最终耗时取 7 轮中位数，配对比取 7 个逐轮比值的中位数。计时前后验证组件数据。具体结果和运行环境保留在本机记录中，当前未随仓库分发。

两侧使用相同实体数、组件类型和标量更新；Chunk 容量沿用各自默认值。100,000 个实体时，两组件 Chunk 数为 EntJoy 105、Arch 100，三组件为 EntJoy 131、Arch 125。Chunk 数不做归一，结果同时反映各框架默认布局。

`Query<T...>` 的枚举器按连续匹配区间推进。无实体级过滤时，每个匹配 Chunk 返回一个区间；实体级过滤可能使一个 Chunk 返回多个区间。每次 `MoveNext` 验证迭代租约，`Current` 在返回区间前验证租约，结果的 Count 与 Span 访问验证查询借用状态。迭代租约在遍历期间阻止结构与关系变更；遍历结束后保留的结果视图通过查询借用状态检查版本。结构变更和 `EntityManager.Dispose()` 会拒绝仍有活动查询的情况；管理器已释放时查询借用检查抛出 `ObjectDisposedException`。查询枚举器副本共享租约，对一个副本调用 `Dispose()` 会使同次枚举的其他副本在 `MoveNext()` 或 `Current` 时抛出 `InvalidOperationException`。

Enabled 与关系过滤由游标寻找连续匹配区间，不以每个实体调用一次 `MoveNext`。写入关系列仍被拒绝，以维护关系索引；组件复制钩子内的 ECS 可写访问也会被拒绝。已经取得的 `ref`、`Span` 和原始指针无法由版本检查撤销，调用方须保持其存储有效，并避免与结构变更并发访问。

`World.GetOrCreateEntityQuery` 和双组件及生成的多组件 foreach 共用 EntityManager 的查询注册表。规则数组顺序不影响查询身份；首次注册保存键的数组快照，缓存命中不复制数组。显式 EntityQuery 的键包含完整过滤规则；foreach 的 Archetype 匹配键保留组件条件及 Shared/关系类型，动态 Shared 值、关系目标、Changed 条件和数量限制由当前枚举器保存。foreach 复用匹配 Archetype 集合，仅在 Archetype 集合版本改变时刷新；Shared 和 Changed 条件进入 Chunk 时检查，获取匹配 Archetype 不重建动态 Chunk 过滤缓存。

Query 枚举器保存当前 Chunk、连续区间边界和查询借用状态；游标负责过滤与 Chunk 切换。无实体过滤时区间覆盖整个 Chunk；Enabled 过滤按位图寻找连续启用区间，枚举器各自保存扫描状态，不分配组合位图。启用位在读取对应位图字时采样，枚举期间修改启用状态不保证实时反映到当前枚举。关系过滤由游标按目标匹配并产出连续区间。管理器持有结构与关系两个借用版本源；结构变化使两者失效，关系变化使关系版本源失效，释放管理器使两者失效。`QueryReadState` 保存共享借用标记，结果访问时验证其有效性。组件类型元数据按泛型类型缓存，Archetype 使用稠密索引查找常用类型，稀疏类型 ID 回退到字典。Chunk 视图构建 Span 时校验借用版本；关系只读限制、copy hook 写保护及 Job 依赖仍然生效。`Chunk` 副本带视图代次：块内存被回收或重排后，旧副本的访问抛 `ObjectDisposedException`；`EntityQuery.Chunks` 与 `MatchingArchetypes` 返回只读包装，不能强转回内部 `List`。

Chunk 快照按两代缓冲复用：结构变更后的首次查询改写上一代，稳态不分配数组；结构变更使已有查询借用失效；实体枚举器在下一次推进、读取 Current 或访问结果属性时拒绝访问，Chunk 视图在获取列视图时拒绝访问。底层游标不提供独立的生命周期保护，使用方须在读取快照前校验借用。实体位置把槽位放在低 16 位、块号放在高 16 位的正数区：单块实体数不得超过 65536，单原型块数不得超过 32768，超限在建立边界时抛出。`EntityIndexInWorld.ClearLocation` 之后块号读 -1、槽位读 65535，存活判定只看 `Archetype`。

C++ Chunk 转译器在每次 Execute 入口保存实体数量，Count 和组件数组长度使用同一局部值。该调用内禁止结构修改，数量保持固定；编译器可据此优化循环，并自行生成别名检查、向量循环和标量回退。C# IJobEntity 的生成代码逐 Chunk 解析组件列，按参数的读写声明选择 Span 或 ReadOnlySpan，从组件 Span 长度取得循环上界；包含 Entity 参数时缓存实体列并保留真实 Id 和 Version。无启用过滤时整块交给一个非内联方法，该方法内递减迭代，形参以列基址加索引偏移代入；有启用过滤时按位图字推进，连续启用区间达到 8 个实体即整段交给同一方法，更短的区间逐实体内联执行。按值组件参数使用局部副本。C# IJobChunk 同样逐 Chunk 构建视图并检查 Span 边界。矩阵中的 EntJoy 和 Unity Chunk 循环均在循环前缓存 Count。

`Query<T...>()` 每次枚举产出一个连续匹配区间的 `ChunkResult<T...>`，调用方可访问该区间的列视图。`QueryChunks<T...>()` 提供 Chunk 视图入口，调用方在 Span 上自行编写实体循环。两者都受查询借用和结构变更租约约束，具体性能需按相同循环体与 API 形式比较。

Enabled、关系过滤、多 Archetype、复杂计算和调度依赖不在此矩阵内。现有 `--matched-filtered`、`--matched-dependency`、`--verify-native-filters` 为独立入口；其结果需单独注明协议。

## SharedBlob 和调试 pin

- `SharedBlob<T>` 是带显式引用计数的不可变共享数据值类型，所有访问都在锁内完成：`Value` 在锁内拷贝后**按值返回**（不再返回内部 `ref`）；`TryGetValue(out T)` 无异常读取（已释放/未创建返回 false）；`GetUnsafePtr()` 借用地址，仅在至少一个持有者存活且未 `Dispose` 期间有效；`Retain()` 给当前副本增加一次释放额度并返回自身（`var alias = blob.Retain()`）；`Clone()` 创建独立持有者（各自 `Dispose`）；`AddRef()` 等价于 `Retain()` 的 void 版本。
- 普通结构体赋值（`var alias = blob;`）只复制 owner 标识、不增加释放额度：别名与原持有者共享一次释放，任一别名 `Dispose` 后其余别名失效（`IsCreated=false`，读取抛 `ObjectDisposedException`，再次 `Dispose` 抛 `InvalidOperationException`）；需要独立释放时使用 `Retain()`/`Clone()`。旧代码中的 `ref blob.Value` 需迁移到 `GetUnsafePtr()`（借用）或 `Value`（拷贝）。
- 固定对象只经 `NativeArray.FromExternalPtr` 显式声明；该 API 不拥有外部内存，调用方自行保证生命周期，无需额外释放调用。

## 已知设计限制（不是实现性 bug）

以下行为需要调用方遵守契约，框架不会把它们转换为可恢复错误：

- 依赖图须保持无环。直接使用 C++ 调度器时，调用方负责保持同步等待关系无环。
- ECS 结构性 API 仍是主线程模型；并发调用属于未定义的应用层行为，即使底层容器本身具备部分线程安全能力。
- Debug 构建可设置 `EntityManager.RequireMainThreadStructuralAccess = true` 让结构变更与组件启用位写入强制要求创建管理器的线程，跨线程调用立即抛 `InvalidOperationException`；该开关默认关闭，Release 构建不执行检查，以保留 `threadSafe` 锁模式的既有跨线程用法。
- `SharedBlob<T>` 的值复制不增加引用计数；需要共享副本时使用 `Retain()`（共享释放额度）或 `Clone()`（独立持有者）。直接拷贝后的别名在任一 `Dispose` 后全部失效。
- `JobSystem_ReleaseHandle` 对已释放/陈旧句柄按空操作处理：C ABI 句柄是编码的槽位 + 代次，释放陈旧句柄/槽位复用后的旧句柄会被识别并计入 `JobSystem_GetHandleGenCounters`，不会破坏其它作业状态；托管层同样按槽位 + 代次拦截。
- 隐式批收集层已移除；成批提交请用 `BatchScope`（显式 Add/Submit/CompleteAll），语义在两个后端一致。一个批归创建它的线程独占（跨线程调用 Add/Submit/CompleteAll/Dispose 抛异常，已密封批上的幂等 `Submit` 也先校验 owner），后端在构造期冻结，批内不切换；原生 `Submit` 部分拒绝时等待已受理句柄、回收未受理 context 并抛异常（不把默认句柄当作成功），已提交前缀不受影响。
- `BatchScope.Add` 的分工随后端不同：原生后端只登记描述符，提交前没有任何作业运行；托管后端没有延迟提交，`Add` 即调度。因此未 `Submit` 就 `Dispose` 时，托管后端会等这批已调度的作业结束再返回（异常在 `Dispose` 处重抛），原生后端则逐块归还 context。依赖「Dispose 后立刻释放被作业引用的容器」的代码在两个后端都成立。
- 丢弃未完成、未释放的 `JobHandle` 会泄漏槽位与原生所有权（结构体无终结器，框架无法判定「确定不要了」）；`Shutdown` 的 `ReleaseAll` 只兜底清理仍登记的句柄。
- 调试 pin 地址只在对象保持存活且未释放 pin 时有效；不得缓存到业务生命周期。
- Job 之间的冲突检测只覆盖「写-写」：不同 Job 对同一容器的并发读（读读共享）或读-写组合不作为 Job 间冲突检测目标，并行读写同一容器时的确定性需由上层保证。主线程与 Job 的任意读/写组合则由上述「主线程访问拦截」覆盖。
- 托管 `IJobEntity.Execute` 支持块体和表达式体，原生转译要求块体。DOTS 式 `Entity` 参数的 `e.Id` 是全局实体序号（对齐镜像 SoA 槽位），三后端（C# / C++ / ISPC）均支持，且仅当 Execute 声明了 `Entity` 参数时才传递实体数组。
- **并行创建未提供**：`ParallelWriter` 支持销毁、组件写入及关系目标设置/解除。
  `CreateEntitiesRange` 由主线程记录；所有结构变更在主线程回放。
- **ISPC 后端未接逐组件 enable 位图 API**：`ArchetypeChunk.GetEnableBitMapPtr<T>()` 目前只有 C++ 后端转译
  （ISPC job 使用它会得到 ISPC/C++ 编译错误，不会静默错值）。
- **AutoSIMD 与 `IJobChunk` / `IJobEntity`**：普通 C++ `IJobChunk` 在 `AutoSIMD.Enabled` 时可由完整 AutoSIMD 引擎向量化；显式读取 `ChunkEnabledMask` 时使用 `AutoSIMD.Disabled`，两者组合报 NT031。`IJobEntity` 启用 AutoSIMD 报 NT031；ISPC 后端不读取 AutoSIMD。

<a id="nuget-contract"></a>

## 通过 NuGet 包消费时的运行时契约

平台验证范围与支持声明见 [生产支持矩阵](Production-Support-Matrix.md)。

包的组成（`EntJoy.ECS` / `EntJoy.Jobs` / `EntJoy.Collections` / `EntJoy.Mathematics`，lockstep 版本，原生资产覆盖 **win-x64 与 win-arm64**）：

- `EntJoy.Jobs` 携带运行时 `runtimes/win-x64/native/NativeDll.dll` 与 `runtimes/win-arm64/native/NativeDll.dll`、原生链接套件（`build/native/` 的 x64 与 `build/native/arm64/` 的 ARM64 `NativeDll.lib` + 头 + `tasksys.cpp`）、
  `NativeTranspiler` 分析器与 MSBuild 任务（`tools/`）、以及 `buildTransitive/` 接线。`EntJoy.ECS` 依赖它，因此**只写一条 `PackageReference EntJoy.ECS` 即可**。
- 包模式下 `NativeDll.dll` 由 props 复制到 `$(OutDir)` / `$(PublishDir)`；消费者**不重编 NativeDll**（也不编 imgui）。
  用 `[NativeTranspile]` 时，本地只编出 `NativeTranspiled.dll` 并链接包内 `NativeDll.lib`。
- **发布渠道与还原凭据**：包发布到 **nuget.org**（可匿名还原）与 **GitHub Packages**（`nuget.pkg.github.com/tianqiyuan520`）。
  后者对**公开包也不支持匿名还原**（实测 `401 (Unauthorized)` / `NU1301`），消费方必须配 classic PAT（`read:packages`，
  fine-grained 不支持），并建议加 `packageSourceMapping`——否则该源的鉴权偶发失败会连累整个 restore（连它上面根本没有的
  公共包也失败）。发布由 `v*` tag 触发，流程见 [publish-nuget.yml](../../.github/workflows/publish-nuget.yml) 与 [Native-Jobs-Guide](Native-Jobs-Guide.md)。

必须遵守的契约：

- 原生部署把 `NativeTranspiled.dll` 和 `NativeDll.dll` 放在同一输出目录。缺少生成内核时，有托管适配器的入口仍可执行。缺少核心库时，统一 `JobScheduler` 选择托管调度器。
- **头文件/布局必须与预编译 DLL 同版本**：包内头与 `NativeDll.lib`、`NativeDll.dll` 来自同一次打包 ⇒ 消费者**不得**
  混用不同版本的包（例如把 `EntJoy.Jobs` 1.0.0 的头与该包 1.0.1 的 DLL 拼在一起）；升级请整体升级四个包（lockstep）。
- 通过 `JobSystem_GetAbiVersion` 和 `NativeTranspiled_GetAbiVersion` 分别校验运行时及内核版本（当前分别为 **ABI 7** 与 **ABI 10**）。运行时还校验统计结构布局，生成器为传给原生内核的上下文生成布局断言。改动跨 ABI 的类型或调用契约（例如分配器回调签名）时同步更新对应版本。
- **写 native job 需要本机 C++ 工具链**：CMake + MSVC（或 VS 自带 ClangCL；缺 ClangCL 自动回退 MSVC）；
  `Target = Ispc` 还要求 `ispc` 在 `PATH`。**纯 C#（不写 `[NativeTranspile]`）不需要任何工具链**。
- **独立消费 `EntJoy.Jobs` 时**：只有数组类 job（`IJob`/`IJobFor`/`IJobParallelFor`/`IJobParallelForBatch`）可转译；
  `IJobChunk`/`IJobEntity`/`SendEvent` 的类型定义在 `EntJoy.ECS` 内，无该引用时无法表达；原生转译中 `SendEvent` 仅 `IJobChunk` 支持（其它形态 NT050）。
  生成器会在"生成物与是否引用 ECS"不一致时报 **NT029/NT030**（见[边界文档诊断表](NativeTranspiler-Boundaries-and-Diagnostics.md#diagnostics)）。

CI 全绿证明已覆盖路径通过；发布前仍应在目标平台运行 sanitizer、压力和长稳测试。

## 原生数学内核的验证强度

每个平台的内核都过同一套门禁（`tools/MathUlpCheck`：区间 ULP + 223 项定义域定点），但**执行环境**不同，能证明的范围也不同：

| 平台 | 数值门禁在哪跑 | 覆盖强度 |
|---|---|---|
| AVX2 | CI 原生 + 本地 | 三档（Fastest / High / IEEE）都实跑，最强 |
| SSE4.1 | CI 原生 + 本地 | 三档都实跑 |
| AVX512 | CI 只做编译门禁；数值在本地 Windows Intel SDE 10.13.1 上跑通 | 托管 runner 上 SDE 会让被测进程 SIGSEGV，CI 里那一步是 best effort，不算门禁 |
| NEON (aarch64) | CI 用 `qemu-aarch64` | 逻辑与类型正确，但没有真机；不反映真实微架构行为（`vdivq_f32` 延迟、实际吞吐） |
| AArch32 | CI 用 `qemu-arm`，数学走标量回退 | 只验证回退路径 |

因此：AVX512 与 NEON 的**正确性**有证据，**性能**没有。发布前若要依赖它们的吞吐，需要真机复测。

`tan`/`sin`/`cos` 在 `|x| > 1e7` 时按 lane 走 libm：Cody-Waite 归约在该量级不可靠，内联路径会给出错误的周期性结果。这是有意的精度换性能取舍，不是缺陷。

- `MathF.Round(float, int[, mode])` 与 `Math.Round(double, int[, mode])` 的缩放与舍入模式按 .NET 8 口径实现：float 路径使用 float 表与 `1e8` 上限（digits 0..6），double 路径使用 double 表与 `1e16` 上限（digits 0..15），覆盖 ToEven / AwayFromZero / ToZero / Floor / Ceiling；跨语言精确边界夹具仍待补齐。
- 原生 C++ 整数 `/`、`%`（标量、AutoSIMD 标量回退与 C++ 静态翻译）在执行前检查除数为 0 与有符号最小值除 -1，分别以托管 `DivideByZeroException` / `OverflowException` 在 `Complete()` 处呈现。AutoSIMD 仅对可证明安全的编译期常量除数保持向量化（非零，有符号且不为 -1）；其余整数除法形状退回带守卫的标量路径。`ISPC` 后端不提供该异常语义，整数 `/`、`%` 仍按宿主 C++/ISPC 算术语义执行；需要托管异常语义时使用 Cpp 或托管后端。
- 构建期设置 `EntJoyDeterministicFloatingPoint=true` 可把全部生成 job 强制到精确浮点编译单元并移除 fast-math；它约束同平台同构建的浮点编译语义，不承诺跨平台逐位一致。

## 调度与命令缓冲的错误边界

- 类型化 Native 调度在分配上下文前准备回调与清理指针；Raw 调度从调用开始接管上下文，负责提交失败时的清理。成功提交后的依赖登记使用既有句柄所有权回滚路径，类型化入口不会重复清理已接管的上下文。
- 带非空 `ThreadCounter` 的调度重载报 `NotSupportedException`；空计数器转发普通调度入口并保留原依赖。
- ECB 在分配和写命令前检查字节数、元素数与容量溢出。共享销毁的字节区和销毁表槽位一起预留；失败不推进任一计数，成功预留后的有效载荷由生产者独立写入。Playback 仍要求全部生产者先完成。

## 同步执行与未初始化提交

- `Run` 路径不发布句柄、不注册作业名与诊断 id；诊断仪表里看不到这些作业。
- 原生同步执行通过错误载荷返回失败。带类型标记的数值错误映射为对应的托管参数或溢出异常，普通失败映射为 `InvalidOperationException`。
- 原生同步回调的非法函数指针、负批次数量和非空数量配空数组会返回失败，不会伪装成成功执行。
- 未调 `JobScheduler.Initialize()` 就提交时，四类入口都会自行启动调度器；不再抛「尚未初始化」。
- 若要保留显式报错的行为，需在提交前自行检查调度器状态。

## M3 开发体验边界

- `RequireComponentAttribute` 位于 `EntJoy.ECS`，每个需要的组件类型写一个特性或使用 `params Type[]`；类型限定为闭合 unmanaged 值类型。依赖元数据按类型缓存，第一次创建/添加时通过反射读取并校验；要求共享组件、关系组件、自依赖或任意环依赖抛 `InvalidOperationException`。
- 依赖在创建时与使用者一起进入目标 Archetype，按依赖先于使用者的顺序排列；在运行时添加时，缺失依赖以全零字节先加入，再添加使用者。`EntityBuilder` 显式设置的依赖值后写并保留；运行时已存在的依赖不被覆盖。移除使用者不会级联移除依赖，快照/Clone 只复制实际存在的组件列。
- 依赖补齐不是事务：若中途某个依赖添加失败，前面已加入的依赖可能留在实体上。延迟命令缓冲在回放 `AddComponent` 时遵循相同规则。
- `WorldDebugServer` 除 `GET /world` 外，在 `GET /` 与 `GET /inspector` 返回内嵌只读 HTML/CSS/JS 页面；不加载外部资源，只访问同源 `/world`、`/schedule`、`/jobs`，并把 URL 中的 `token` 带入这些请求。页面提供实体列表、组件字段查看、文本查询台与组件组合计数、内存基线对比、手动刷新、可选 2 秒自动刷新、调度依赖分层图和 Job 时间线；基线只保存在浏览器内存中，不写回 World。`Publish(world, systemRunner)` 的第二个参数可选；传入后 `/schedule` 输出图层顺序、同层串行（`serialWithinLayer=true`）、每系统 Order、读写组件与 OrderBefore/OrderAfter 目标；未传时仍发布空图。调度图反映 `SystemRunner` 当前串行执行的分层，不表示同层作业并行。
- `/jobs` 在宿主发布安全点调用 `JobProfiler.PullFrameData()` 后返回最近稳定采样：`enabled`、`sampleCount` 与每项 `name`、`startMs`（相对该批最早开始）、`durationMs`、`thread`、`kind`。不自动启用 profiler；未启用或本帧无样本时为空数组。托管 fallback 在启用后为 IJob 与 IJobParallelFor 执行描述符记录名称哈希、Stopwatch 时间和托管线程 id；并行批次的非空并行执行按调度描述符采样，不表示每个内部 tile 单独成项。
- NativeDll 不存在或未导出 profiler 符号时，`JobProfiler.Enabled`、读取与清理不会解引用空原生函数指针；设置只影响托管记录器，原生符号存在时才转发。原生 DLL 未加载时 IJob 等托管 fallback Job 照常执行并可被记录。
- 远程写操作、各 Job 内部 tile 的独立时间线、原生硬件计数器/线程时间对齐和请求鉴权不在本版范围；HTTP 服务只允许本机 GET，其他方法 405、未知路径 404，首次 `Publish` 前三个数据端点均返回 503。
- `[RequireComponent]` 的非法目标、自依赖与循环依赖由运行时补齐和失败路径校验；独立 Roslyn 编译期诊断、IDE 快速修复和项目模板不随仓库或 ECS NuGet 包分发，ECS 包的 `analyzers/dotnet/cs` 只包含 `EntJoy.ECS.SourceGenerator.dll`。
- `WithAdded<T>()` / `WithRemoved<T>()` 仅支持普通非共享、非关系组件，要求谓词为“当前拥有且自上次 `ClearAllChangedBitMasks()` 以来添加过”与“当前不含且自上次清帧以来移除过”，多个条件按 AND 组合。事件由 `NewEntity` / `CreateEntities` / `CloneEntities`、`AddComponent*` / `RemoveComponent*` 及经同一入口的 ECB 回放记录；`ClearAllChangedBitMasks()` 与快照恢复清空事件，快照恢复的实体不算新增。`Set`、写入已存在组件、无变化的移除、销毁实体与组件迁移到其他实体的过程不产生 T 的移除事件；销毁实体的 T 不进入 `WithRemoved<T>` 结果。清除后再添加会抹去该实体的 Removed 事件，移除会抹去 Added 事件。
- `WithDisabled<T>()` 要求实体拥有该 `IEnableableComponent` 且启用位为 false，可与 `WithEnabled<T>()` / 事件过滤组合。`WithAdded`、`WithRemoved`、`WithDisabled` 支持托管查询迭代、`EntityQuery.ToEntityArray/CalculateEntityCount`、托管 `IJobChunk.Schedule/Run`、原生 raw/函数指针 chunk Job 与 entity-batch 入口。托管与原生提交都在宿主线程按提交时的事件、启用位预计算每块完整实体掩码；工作线程/C++ `EntityMatchMask` 只读快照，结构过滤原生 payload 每次提交临时构建，不进入可复用缓存。原生路径把完整结构交集放入 `EntityFilterData.relationshipBits` 并关闭额外实时启用位读取，保持提交时快照；无结构过滤的原有关系/Enabled 路径保持原语义。结构过滤不再抛原生 raw 不支持异常，缺失 required 列、非法关系或无效函数指针仍显式失败。查询仍受结构变更校验与迭代租约约束。
- `QuerySelection<T...>.Single()` 仅在完整规则（包括启用、事件、关系和共享过滤）恰好匹配一个实体时返回 `Entity`；0 个或多个抛 `InvalidOperationException`。`TrySingle(out Entity)` 仅在恰好一个时返回 true。`Has<T>` / `TryGet<T>` / `TryGetReadOnly<T>` / `GetOptional<T>` 对已销毁或悬垂实体返回 false / `Optional<T>.None`，对缺少组件返回 false / None；`TryGet` 返回组件值副本，共享组件存在时抛 `NotSupportedException`。`Optional<T>` 区分 Some(default(T)) 与 None，`ChunkResult.ReadOnlyOptional<T>()` 在缺少该列的块返回 `OptionalSpan.HasValue=false`，存在时给出与当前匹配范围对齐的只读 Span；共享组件没有逐实体列，存在时抛 `NotSupportedException`。`OptionalSpan<T>.Some(ReadOnlySpan<T>)` 与 `OptionalSpan<T>.None` 提供公共构造入口，供外部高元 Chunk 查询生成代码与一般调用方使用。`IJobEntity` 查询特性已交付（见下文），IAspect、具名阶段/System 分组与依赖推断仍属于后续扩展候选。
- 内生成器 `InternalMultiComponentTupleSourceGenerator` 只在 ECS 库编译期直接生成 2–16 元组公共重载：`Get<T0…Tn>(Entity)` 返回值元组；`Set` 接收分离参数或值元组；`TryGet` 有分离 `out` 与元组 `out`。外生成器 `ExternalMultiComponentTupleSourceGenerator` 只在引用库的消费方编译时运行，扫描高于 16 元的显式泛型调用点并为本程序集生成 internal 扩展方法（`Get/Set/TryGet/ToComponentTupleArray/SetComponents`），不向已编译库类型注入成员；消费方扩展没有固定宽度常量，受编译器泛型元数上限约束。库内 2–16 元 Set 直接访问列，只写现有普通组件，重复/共享/缺失在写入前拒绝，普通无观察者共享一个结构作用域，观察者/关系/共享列/Disposable 逐项 Set 可能保留前缀；消费方 >16 元 Set 用公开单组件 Set 顺序组合，失败可能留下前缀。TryGet 是副本，失效或缺失任一组件时全部 out 为 default 并返回 false，存在请求共享组件抛 `NotSupportedException`。
- 异质 Query 批次（库内直接 2–16 元）：`EntityQuery.ToComponentTupleArray<T0…Tn>(Allocator)` 返回独立 `NativeArray<(T0…Tn)>`，按当前 Shared/关系/Enabled/结构/Change 完整过滤；只包含原型具有全部请求列的匹配实体（缺少任一请求列的整块跳过），类型须互异、非共享且 `unmanaged`，调用方释放。`EntityQuery.SetComponents<T0…Tn>(ReadOnlySpan<(T0…Tn)>)` 对调用时匹配实体快照逐实体写全部请求列并返回数量；值数不符、重复类型、共享组件、任一目标缺列在库内普通写入前拒绝，普通无观察者路径共享一个结构作用域，关系/观察者路径逐实体 Set 可能保留前缀。>16 元的消费方生成扩展通过公开 `ToEntityArray`、单组件 `Has/TryGet/Set` 顺序实现：读仅返回拥有全部列的行，写先校验再逐实体逐组件提交，不保证跨组件原子性或单结构作用域。同类型 Query 批量 `AddComponents<T>(in T)`、`RemoveComponents<T>`、`SetComponents<T>(ReadOnlySpan<T>)` 保持。`EntityQuery.ToEntityArray` 返回完整过滤实体快照。`World.SpawnBatch<T>` 是创建批加 Set 批，不承诺单次结构提交或回滚，Shared/Relation 的 T 显式拒绝。
- 关键使用示例、完整泛型接口清单与生成流程见[多组件元组与异质 Query 批次](MultiComponentTuples-and-QueryBatches.md)；可运行验证见[示例 26](../../samples/EntJoySample/26_MultiComponentBatch/README.md)。
- `AddComponents<T>(ReadOnlySpan<Entity>, in T)` 为多个实体添加或覆盖同一值，普通组件共享一次结构作用域；`RemoveComponents<T>` 一次结构作用域移除，原本缺少组件的项为空操作；两者关系组件走既有单项语义，失败保留已提交前缀。`SetComponents<T>` 要求实体与值长度一致并在任何写入前校验全部目标；普通无观察者路径共享一次结构作用域，关系或观察者存在时顺序逐项 Set，可能因通知异常留下已写前缀。共享组件拒绝批量 Set。重复实体按出现顺序处理，后者覆盖前者。这些同类型 span API 不提供事务回滚或异质多组件批次；异质元组批次见上条，宽元组随机访问由多组件生成器提供。Query 批量只保证对枚举快照的过滤后实体集合操作，不隔离后续显式结构修改。
- `IJobEntity` 查询属性位于 `EntJoy.ECS`，可重复应用于作业结构：`QueryAll/QueryAny/QueryNone/QueryChanged/QueryAdded/QueryRemoved/QueryEnabled/QueryDisabled(params Type[])`。至少一个属性存在时，Execute 的非 Entity 参数自动作为每个实体的必需组件；生成 `Schedule(World world = null, JobHandle dependsOn = default)`、`ScheduleWithWorkerCap(int workerCap, World world = null, JobHandle dependsOn = default)` 与 `Run(World world = null)`，原生转译作业另有属性版 `ScheduleWithWorkerCapAndRangeSize` 与 `ScheduleManaged`。显式 `QueryBuilder` 重载保持不变，不隐式合并两套规则。
- 查询属性只接受闭合、unmanaged、非 ref 的组件 struct；类型不合法、非 Changed 的零参数数组、Added/Removed 使用共享或关系组件、Enabled/Disabled 未实现 `IEnableableComponent`、有效必需集合与 `QueryNone`/`QueryRemoved` 排除同一类型均报 EJ2025 并停止该作业的生成。`QueryChanged` 无参数要求任意块变更，带类型要求对应列变更；所有 QueryAny 类型合成一个 OR 组，其余按 AND 组合。属性生成的托管路径支持结构过滤；`[NativeTranspile]` 作业的属性重载保持原生导出（含 Added/Removed/Disabled），由宿主提交时预计算完整掩码供原生执行；仍生成显式 `ScheduleManaged` 可选托管适配路径。`ScheduleWithWorkerCapAndRangeSize` 属性重载对原生转译作业生成；普通作业沿用现有公开重载范围。
