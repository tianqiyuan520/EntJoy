# EntJoy 运行时契约与已知限制

本文定义 EntJoy v1.0 的线程、生命周期、依赖和所有权边界。未满足契约的行为不属于框架保证的支持范围；调用方应在自己的封装层保证这些前置条件。

> NativeTranspiler（源生成器 / 原生编译任务）侧的边界、诊断与回归防线另见
> [`NativeTranspiler-Boundaries-and-Diagnostics.md`](./NativeTranspiler-Boundaries-and-Diagnostics.md)。

## 调度器生命周期

- 在提交任何 Job 之前调用 `JobScheduler.Initialize()`（统一入口：native 优先，不可用时自动回退 managed；该入口显式选 `SchedulerInitPolicy.AllowFallback`，而 `NativeJobScheduler.Initialize` 默认 `RequireNativeIfPresent`——原生库文件存在却装载失败时抛错，不回退）；所有 World、JobHandle 和相关资源释放后，再调用 `JobScheduler.Shutdown()`。
- `ManagedJobScheduler` 具有相同的初始化/关闭顺序要求。
- `Initialize`、`Shutdown`、调度、`Complete` 和资源销毁不得并发交错。关闭期间不得提交新 Job，也不得在另一个线程继续调用调度器 API。
- 与 `Shutdown` 竞态（gate 读到开、提交时后端已停）的任务按「取消」收尾：cleanup 照常执行，句柄按完成结束，`Complete()` 不抛异常。调用时后端本就停着属可观测拒绝，异常仍在 `Complete()` 抛出。这是容错行为，不是支持的调用方式。
- `DrainAll()` 等批任务与 work/direct 任务全部结束；热重载换模块前用它确认「旧 adapter 已无人执行」。`Complete()` / `DrainAll()` 不得在 worker 线程调用（会在 worker 上等自己相关任务）。
- 统计结构体在 `Initialize` 时按字段指纹校验（名字/偏移/大小）；不匹配会告警并回退 managed 后端，不会带着错位布局继续读。
- `Shutdown` 必须由初始化线程（通常是主线程）调用。worker 线程或其他线程调用关闭会被拒绝。
- 调度器关闭后不得继续使用旧句柄、旧 World 或旧的原生视图；重新初始化后，旧句柄仍然视为失效句柄。

## Job 依赖和 Complete

- 依赖图必须是无环 DAG。循环依赖会使依赖回调永远无法满足。
- 不得在 Job 执行体内同步 `Complete` 自己、自己的祖先、自己的后继，或包含当前 Job 的组合句柄。
- Job 抛出的异常只在**抛出它的那个句柄**上 `Complete` 时传播；依赖方不继承该异常（native 与 managed 后端一致）。调用方必须完成需要观察异常的句柄。`JobSystem_Complete` 不向 C ABI 外层抛异常，托管侧经 `ThrowRecordedJobExceptions` 呈现。
- Managed 完成信号、回调派发与槽位回收使用同一同步边界；仍在派发的完成槽不会交给下一个 Job。
- Native 句柄是共享所有权的槽位与代次。`Complete` 或 `Release` 使同一所有权的副本失效；完成组合句柄会回收已完成的输入所有权，未完成时释放组合句柄保留输入所有权。
- `JobHandle` / `NativeJobHandle` 的相等性及哈希描述稳定身份，完成或释放改变有效性，不把历史副本变成默认身份；槽位复用使用代次区分。
- Native 句柄须显式完成或释放。槽位页作为进程高水位缓存保留地址，关闭时释放剩余任务所有权；代次校验隔离槽位复用和调度器重启。
- 预热后的转译数组 Job 调度、依赖合并和完成路径使用非托管所有权与上下文池。作业执行和上下文回收在原生层进行，异常与调试需要的批次标识按需读取原生线程局部值；含托管字段的回调 Job、Managed 回退、初始化及诊断路径具有各自的托管分配。
- Job 执行期间不得直接进行 ECS 结构变更。请使用 `DeferredCommandBuffer`，并在主线程 Playback。

## 系统依赖传播（SystemState.Dependency）

- 系统内 `job.Schedule(query)` 未显式传 `dependsOn` 时，自动继承执行上下文的累积依赖，并在调度后回写。
- `SystemRunner` 按系统的 `[Read]`/`[Write]` 声明合并冲突依赖：读等写、写等写；**读读不互相等待**。依赖按组件类型传播，两张表：`lastWrite[X]`（写系统写回，读写系统都入站合并）与 `lastRead[X]`（读系统写回，多读系统 **merge**；**只有写系统**入站合并；写系统完成后清空）⇒ `[Read(X)]` 的 Job 仍在飞时后续 `[Write(X)]` 必须等它，而读读仍并行。无冲突系统不串行；开关 `ENTJOY_SYSTEM_READ_WRITE_ORDER=0` 可回到"只传播写依赖"的旧行为。
- `ISystemWithState.OnUpdate(ref SystemState)` 可显式读写 `state.Dependency`、调用 `state.CompleteDependency()` 同步等待本系统所有 Job。
- `World.DefaultWorld` 为 `[ThreadStatic]`（每线程独立）；Job worker 线程由调度器绑定所属 World，`SystemAPI.SendEvent` 写入正确 World。

## ECS 线程模型

- `World`、`EntityManager`、`Archetype` 的结构性 API（创建/销毁实体、增删组件、Playback、换帧、Dispose）是主线程 API。
- 主线程调用结构性 API 前，框架会等待该 World 的活动 Job；调用方不得绕过该同步路径直接修改 Chunk 或组件存储。
- `World.Dispose()`、`EntityManager.Dispose()`、`Archetype.Dispose()` 不得与查询、调度、事件 drain 或其他销毁操作并发执行。
- `EntityManager.GetAllArchetypes()` 返回当前 Archetype 的快照数组；后续结构变更不会更新该快照。

## 实体关系

- 普通 `IRelationComponent` 为 N:1：每个 source 在同一种关系下至多一个 target，target 可以被多个 source 指向。`RelationshipComponent(ExclusiveTarget = true)` 再要求目标持有者唯一，形成 1:1；新 source 接管时解除旧 source。`Hierarchy = true` 声明单父级并拒绝同类型的自环与间接环，删除联动由 `DeleteWithTarget` 独立声明。
- `RelationshipComponent(Multiple = true)` 为 M:N；MaxTargets=0 使用按完整 source ID/Version 存储的托管目标列表，MaxTargets≥2（自动启用多目标） 使用定长槽列。重复边保持原状态，定长容量不足在提交前拒绝；`ExclusiveTarget = true` 约束每个 target 至多一个 source，转移时先准备再统一提交。无环约束用于单目标类型。
- 目标列表保持插入顺序，超过 32 个目标时在准备阶段建立成员索引；批量删除同一大列表的多个目标使用一次保序压缩。目标列表是正向数据，成员索引随提交、复制与恢复同步维护。
- 关系类型是 sequential unmanaged struct，首字段为偏移 0 的 `RelationSlot Target`，可以附带业务数据。Shared、Enableable、资源所有权 hook 及矛盾的关系属性组合在注册时拒绝；多槽字段数量、类型、偏移与总宽度必须匹配声明。
- 空列使用 `RelationSlot.Default`，不能用全零槽表示无边。`HasComponent<TRel>` 只检查列存在；`TryGetRelationship<TRel>` 与 `HasRelationship` 检查两端完整 ID/Version。`GetRelationship` 无边时返回 default Entity，调用方需要区分实体 0 时使用 TryGet。
- `AddRelationship` 建立或重绑目标并保留已有业务数据，相同目标重复 Add 是 no-op。普通 Add/Set/RemoveComponent、SetRaw、ECB 和 ParallelWriter 的组件写入走同一单目标关系维护逻辑；目标重绑不改变 Archetype，但更新变更标记。
- 目标删除默认解除存活 source 的关系并移除对应关系列；`RelationshipComponent(DeleteWithTarget = true)` 将 source 纳入销毁闭包。单删、批删、Archetype 清空与 ECB 使用相同规则；批量返回数包含级联销毁。显式 `DestroyEntityCascade` 沿全部关系类型级联，迭代防环。
- 关系图删除先准备目的存储、共享头、通知和回收容量，再提交解除与销毁；同一存活 source 的多列解除合并为一次迁移，多目标仅解除命中的边。迁移保留其他组件的共享分组、Enabled 位和资源所有权。准备阶段失败保持原图；空准备 Chunk 可复用。普通无关系批删与任意进程级内存耗尽不提供整批回滚保证。
- 多目标 Observer 以边为单位提供 Added、Removed、Destroyed，TRel.Target 标识该边，其他定长槽为规范空值；Clear 对每条有效边发送 Removed。普通 RemoveComponent 清除多目标正反状态并移除存在的列。source 销毁不重复发送 Removed，回调看到完整提交后的图。
- 关系 Observer 在完整提交后、结构锁外通知：空边变有效边为 Added，重绑/整体替换为 Set，解除为 Removed，source 销毁只发 Destroyed。预建空列与重复 Add 不发关系事件；值快照使用完整 TRel。Observer 与组件 Dispose 中的同步 ECS 变更会拒绝，请记录 ECB。销毁中的 Dispose 异常会记录并继续清理已提交状态。
- 托管安全入口拒绝关系列的可写 ref、Span 和 NativeArray 视图，包括 ComponentLookup、QueryResult 与 Chunk/Archetype；普通组件继续可写。关系值使用 `GetComponentReadOnly`、`GetReadOnlyComponentLookup`、`ReadOnlyCompN`、`GetComponentReadOnlyDataSpan/NativeArray` 或 Chunk 查询的 `GetReadOnlySpanN` 读取，更新使用 EntityManager 或 ECB。
- 关系写入递增 RelationshipVersion；重复 Add 相同目标不改变它。带关系的查询与 lookup 在重绑、结构变化、恢复或释放后检查过期，调用方重新获取后继续使用。已取出的 ref readonly、Span、NativeArray.ReadOnly 和原始指针仍是借用，不能跨这些边界保留；原始 Chunk/独立 Archetype 的寿命由调用方保证。
- 已登记 Job 的 Chunk 借用由调度依赖保护；无关 Archetype 的结构变更不会仅因全局版本变化中断这个 Job。主线程检查型视图与只读 lookup 按其捕获版本校验，lookup 不作为跨线程的通用读句柄。
- `NativeArray<T>.AsSpan()` 返回可写 Span 并登记**写**声明（与索引器写入同等对待）；只读用途用 `AsReadOnlySpan()`，它登记读声明、可与其它读者并行。用 `AsSpan()` 做只读会让两个并行读者互报冲突，用 `AsReadOnlySpan()` 做写入则该写不受检测。
- `EntityQuery.CalculateEntityCount` 和 `ToComponentDataArray` 逐实体应用关系与 Enabled 条件；MatchingArchetypes/Chunks 是候选集合。复制的组件数组与反向 NativeList 归调用方所有；`GetRelationsOf(target, Span)` 返回所需总数并写入可容纳前缀，`GetRelationsOfAll` 跨类型去重。
- 托管 IJobEntity/IJobChunk 的 Run/Schedule 精确匹配关系类型、target ID/Version，并与 Enabled 位图取交集。零匹配 Chunk 不执行，部分匹配携带实际长度掩码，尾部无效 bit 清零；IJobEntity 自动应用掩码，IJobChunk 使用传入掩码遍历。重绑后重新计算匹配结果；关系筛选 Job 保守登记为全局读者，保护 source、target 及定位表寿命。原生调度器的托管回调遵循同一规则。
- C++/ISPC 内核支持只读关系列；IJobEntity 关系参数接受值或 in，值参数使用局部副本，ref/out 在编译期拒绝（EJ2021/NT036）。IJobChunk 使用只读 Span/NativeArray getter，原生转译拒绝可写关系 getter。
- 原生关系筛选在 Chunk、Range 和紧凑 EntityBatch 入口按实体匹配，并与 Enabled 条件取交集。关系位图在调度时复制，Enabled 位图在依赖完成后读取；本次过滤缓冲保留到 Job 完成。零匹配 Chunk 不执行，IJobChunk 每个非空物理 Chunk 调用一次并读取传入掩码，IJobEntity 自动过滤。含关系的原生查询保守登记生命周期依赖；重绑后重新构建过滤数据。
- 托管列表也支持 WithRelationship 的精确筛选，位图在调度时按旁表生成；原生内核不访问托管列表。列表类型不能作为 Execute 的关系列参数；单组件关系查询的 ReadOnlyComp1 对列表明确拒绝，业务组件仍可枚举。定长列提供只读参数及 Chunk 访问。
- `GetRelationships(source, Span)`、`CopyRelationships(source, NativeList)` 提供正向目标副本，与反向复制使用相同拥有关系。NativeArray.ReadOnly 字段支持 C++/ISPC 数组 Job，只读借用保留到 Job 完成；GetUnsafeReadOnlyPtr 的调用方负责寿命、同步与只读约定。
- 手写原生 IJobChunk 支持 Length/IsEnabled/位图读取，C++ 支持范围遍历，ISPC 使用受支持的实体循环。显式掩码访问与 AutoSIMD.Enabled 的组合报 NT031；改用 AutoSIMD.Disabled。NativeDll 与 NativeTranspiled 的 ABI 均为 4，生成内核必须与运行时一致，不匹配时拒绝加载。
- ECB 提供 SetRelationshipTarget/RemoveRelationship，主线程及托管 Job 可记录；ParallelWriter 版本要求 sortKey。目标设置保留已有业务数据，解除移除列；回放重新校验端点及约束，已失效的 source 跳过。普通并行命令的 key 为 0；同 writer、同 key 保持记录顺序，相同 key 的跨 writer 冲突不承诺胜者。C++/ISPC 内核的 ParallelWriter 方法不做自动转译。
- ECB 的 AddRelationship 对单目标建立/重绑，对多目标追加；带 target 的 RemoveRelationship 删除一条多目标边，ClearRelationships 清空全部多目标边。无 target 的 RemoveRelationship 对多目标清空边、保留定长列。ParallelWriter 提供对应的 sortKey 重载，沿用每命令提交和失败批次消费规则。
- Playback/PlaybackParallel 先在记录锁外等待 EntityManager 已跟踪的 Job，再捕获并消费一批记录；外部 Task 或独立记录 Job 由调用方先完成。命令失败抛 CommandPlaybackException，报告失败下标、writer 下标及后续未执行数；已提交前缀不隐式重放。Observer 新记录的命令留到下一次回放；禁止嵌套回放、在回放中释放 ECB 或移动 writer 表。
- `SpawnFrom(prefab, count)` 与 `CloneEntities(sources)` 共用复制核心，结果去除 Prefab 标记并保留共享值、启用状态及业务数据。源集合须有效且无重复；单目标、定长槽和托管列表中的内部目标映射到副本，外部普通目标保持不变，外部已占用的 ExclusiveTarget 在复制前拒绝。其他业务字段中的 Entity 值按值复制；含所有权 hook 的共享组件不支持复制。
- 复制的资源组件须注册 ICopyable 与 IDisposable hook；OnCopy 接收空目标值，抛异常时目标须可安全析构。钩子中拒绝同步 ECS 变更和可写组件借用，准备失败回收本次资源。整组实体与索引发布后才通知 Added；存储准备导致地址或布局变化时，失败也会保守使旧视图失效。
- 每条关联独立的等级、冷却等可由边实体承载：两个单目标关系指向端点，普通组件保存边数据。两个端点关系声明 DeleteWithTarget 时删除任一端点销毁边、保留另一端点。组复制显式包含边和需要重映射的端点；多条业务调用不是整批事务，同端点边的业务唯一性由应用决定。
- 当前成本基线覆盖 1万/10万/100万 source。百万规模整组复制与宽目标删除存在较高的临时托管分配；随机图与长稳通过不表示这些操作适合每帧执行。基线只描述本机构建，不构成跨框架性能对比。

## ECS 查询和组件布局

- 查询缓存以完整条件区分身份，哈希相同仍比较条件及所需组件的有序列表。缓存项保存条件数组快照；缓存命中的查找借用调用参数，不复制数组。
- 原生作业写入的列在进入块体时置列级变更位：`IJobChunk` 由块访问是否只读决定，`IJobEntity` 由参数是 `ref`/`out`（写）还是 `in`（只读）决定。链路是 `ChunkJobData.requiredColumnIndices` + `changedColumnMask`，每块一次 OR，不逐实体记账。只读访问不置位。

- 带变更过滤的查询按当前帧变更位重新筛选，数据变更或清除变更位后，调度缓存会重新收集匹配 chunk。`WithChanged()` 的粒度是 chunk 内任意实体的帧级标记，`WithChanged<T>()` 收敛到 T 那一列的块级标记（每列一位，8 字节/64 列）。版本阈值筛选不受支持，`ChangedSince` 报 `NotSupportedException`。
- 组件列、共享值、泛型指针访问和原生转译使用 C# 无托管引用值类型的实际内存布局；`bool` / `char` 保持其 C# 大小。普通组件包含托管引用时注册失败；managed shared 仍存独立旁表索引。
- `SetComponent<T>` 等待相关已登记作业，覆盖前销毁旧值，并更新变更位及版本。内部批量写入按实体代次检查，跳过已回收 ID 的旧引用。
- 原生事件缓冲使用相同的 C# 元素大小，当前元素大小须为 4 的整数倍。

## World 快照

- `TakeSnapshot` 等待已登记作业，保存普通值组件、单目标、定长多目标及托管目标列表。共享旁表、启用状态及拥有资源/复制钩子的组件报 `NotSupportedException`；外部指针不深拷贝，也不转移所有权。
- 格式为 `EJSNAP03`，记录指针宽度及组件的类型 ID、大小、程序集类型名和模块标识，托管关系另存按类型分组的 source/target 完整身份。恢复要求全部标识匹配；其他格式及不兼容布局明确拒绝，不做自动迁移。
- 创建和恢复都验证关系端点完整身份、规范空值、1:1 唯一性及声明的无环约束；普通关系环保留。恢复先装载独立临时存储并构建索引，校验成功后切换；拒绝非法输入时保留当前实体、资源、索引和视图版本。
- Restore 不逐边重放 Observer；成功后推进结构、关系和 Archetype 集合版本。旧存储在切换后释放，析构错误记录后继续清理。World 释放在改变自身状态前等待读者，并拒绝复制/析构钩子内的同步释放。
- 恢复后的实体代次在托管索引和原生定位表中保持一致；外部 Entity 缓存不因此成为跨快照稳定身份。

## EventStream

- `SendEvent`、`NextFrame`、`ReadBuffer` 和 `Dispose` 内部已串行化，可安全地并发调用；但应用层仍应在换帧后再消费上一帧数据。
- 调用 `NextFrame` 前必须确保本帧事件生产已结束；读取只允许发生在换帧完成后。
- `EventStream.Dispose()` 后不得再发送、读取或 drain 事件。
- `World.SendEvent` 返回 bool，满容量（默认 1024）返回 false；累计丢弃数通过 `EventStream<T>.OverflowCount` 观测（丢弃是显式、可观测的，不是静默行为）。
- `[RunWhen(typeof(T))]` 系统在「上一帧有 T 事件」时运行（一帧事件延迟）；事件计数由 `World.SendEvent` 在帧末自动统计，无需手动 `EventCounter.Increment`。

## 原生内存和容器

Chunk 列对齐和间隔依据硬件缓存参数确定，信息不可用时默认采用 64 字节缓存行、4096 字节检测周期。参数来源、容量计算与适用边界见 [ECS Chunk 缓存布局](ECS-Chunk-Cache-Layout.md)。

- `NativeArray`、`NativeList`、`UnsafeList` 和 `DeferredCommandBuffer` 的长度、索引、容量和字节数必须是非负且不发生整数溢出；复制区间必须完全落在源/目标范围内。
- 拥有内存的容器必须由其拥有者准确调用一次 `Dispose()`；视图不会延长底层内存生命周期。
- `PersistentAllocator.Free` 只应接收 `PersistentAllocator.Alloc` 返回的 payload 指针。其他 allocator、CRT 或第三方 DLL 的指针必须使用其对应的释放函数。
- Persistent 分配记录保存在独立表中，未登记的指针不会被释放。原生容器按标签调用 `NativeDll` 注册的分配和释放回调，同一标签的回调只能以相同函数重复注册；缺少回调或注册不同回调会终止进程。
- 原生 Temp 和 TempJob 标签共用 `TempAllocator`，由 `TempAllocator.Reset()` 回收未手动释放的分配。公开的 C# `NativeList` 构造仍只支持 Persistent；原生回调路由不改变该限制。
- 原生回调调用托管分配器，分配时抛出的异常不能跨原生调用边界传播，内存不足可能终止进程。部署时须使用同版本的托管程序集、`NativeDll`、原生头文件和 `NativeTranspiled`。
- `NativeArray.FromExternalPtr` 创建的视图不拥有外部内存；调用方必须保证该指针在所有读写和 Job 完成前保持有效。

## 并行读写冲突检测

EntJoy 在读写点按「Job 执行上下文」登记持有者（写者或读者），用于在运行时捕获主线程与活动 Job 之间、以及多 Job 对同一容器的并发访问冲突。语义如下：

- **主线程访问拦截（完整双向）**：只要一个容器的句柄正被某个活动 Job 引用（无论读或写），主线程对它的任何访问（读或写）都抛 `InvalidOperationException`，提示"Complete() 后再访问"。Job 内写入若抛出，异常由对应句柄 `Complete()` 归集后以 `AggregateException` 重抛。
- **Job 间冲突（写-写）**：不同 Job（不同执行上下文）在未形成依赖的情况下交叉写同一容器，冲突在冲突那次写入抛出。
- **豁免（合法并行，不检测）**：同一 Job 的并行分块 tile 共享同一执行上下文，放行；ECS chunk 任务的组件列使用共享句柄（`ExemptWriteTracking`），对该句柄的持有跟踪整体豁免。
- **检测范围**：完整双向——主线程 vs Job 的读/写任意组合均拦截；Job 之间的「读-读」「读-写」不冲突（读共享合法）。Job 间冲突检测仅覆盖「写-写」。
- **拦截窗口从"某 worker 首次访问该容器"开始**（声明是**惰性登记**的）：
  写声明在 job 内首次写时登记（`AtomicSafetyHandle.TryAcquireWriteContext`），读登记在 job 内首次读时登记（`RegisterRead`），二者都在 job 结束（`Complete()`）时按执行上下文释放。
  ⇒ `Schedule()` 返回后、任何 worker 尚未触碰该容器之前的**短暂窗口内**，主线程访问不会被拦（此时确实没有任何 job 持有该容器）。
  这是"登记开销只在真正访问时付"的代价；需要严格顺序时请先 `Complete()` 再访问，或按 job 依赖串行化。
  该惰性语义下，测试不能用"多试几次"赌 worker 先写：用例改为显式握手，把 job 钉在拦截窗口内（见 `NativeArray-Index-Safety-Overhead-and-Fixes.md` 第八节）。
- **异常文本**（测试与工具依赖，勿改动）：
  - Job 间写冲突（写入点，经 `Complete()` 以 `AggregateException` 重抛）：`"NativeContainer already being written by another parallel job (ctx={ctx} vs {existing}); schedule it after that job with a dependency, or use separate containers."`
  - 主线程读 × Job 写：`"NativeContainer is being written by an active job; Complete() before accessing it from the main thread."`
  - 主线程读 × Job 读：`"NativeContainer is being read by an active job; Complete() before accessing it from the main thread."`
  - 主线程写 × Job 写：`"NativeContainer is being written by an active job; Complete() before writing from the main thread."`
  - 主线程写 × Job 读：`"NativeContainer is being read by an active job; Complete() before writing from the main thread."`

### 开关与开销

- 由 `ENTJOY_SAFETY` 或 `ENTJOY_SAFETY_BOUNDS` 宏启用（委托原生实现时二者之一生效），因此 **Release 默认开启**，作为防 Use-After-Free 兜底的一部分。注意 Debug 与 Release 走的是**同一段**追踪代码，Release 并不免除该开销。
- 实测每次索引的检查开销（`tools/SafetyLockOverheadBench`，Native 后端，1,048,576 实体 × 20 次、5 轮取中位）：
  - 主线程访问：约 2.7ns/次（`ctx==0`，只做状态/版本/持有者判定，不登记）。
  - **Job 内、同线程反复访问同一容器：约 0.8ns/次**（命中 thread-static 快路径，见下）。
  - Job 内经 `NativeArray` 索引器跨容器访问（如每元素 2 读 2 写）：残余检查约 1.7ns/访问；同一 job 改用 `AsSpan()` 后残余为 0，实测整任务 **2.1~2.2x** 加速。
- 通过编译期宏控制：Debug 定义 `ENTJOY_SAFETY`，Release 定义 `ENTJOY_SAFETY_BOUNDS`；`-p:DefineConstants=` 可全部关闭，关闭后不再检测冲突。
- 依赖调度之下冲突不会误报：前一 Job 结束即释放其对容器的主持有声明，后继 Job 正常接续。冲突检测只在运行时出现真正交错的访问时才触发，并非调度期确定性检测。

### 登记机制与四条必须保持的顺序/唯一性契约

读写持有登记的状态由 `SafetyHandleManager` 维护，其中有四处是**正确性前提**，改动前请先读此处与代码注释：

1. **写声明按 Job 完成点释放，不得按 tile 释放。** 同一 Job 的所有 tile 共享一个执行上下文（ctx）。`TryAcquireWriteContext` 先以 CAS 发布 `_writerCtx[index] = ctx`，再把 index 登记进该 ctx 的定长声明槽，登记失败立即撤销发布；`ReleaseWritesForContext` 按声明槽逐条清 `_writerCtx`，`ReleaseReadsForContext` 随后回收槽位。发布、登记、释放必须成对且都在 job 完成点发生，否则 `_writerCtx[index]` 永久残留该 ctx，`Complete()` 后主线程访问与后续 Job 写入被**永久拒绝**。声明槽是初始化期分配的定长表（256 个 ctx 槽 × 64 条声明），槽位在 job 结束时可复用，登记路径不分配。超出上限即抛：并发上下文超过 256 抛 `Out of parallel job declaration slots`，单个 job 登记的容器数超过 64 抛 `A parallel job touched too many NativeContainers`。ctx 取值按后端不同：Native 后端是上下文池地址（16 字节对齐），Managed 后端是从 2^40 起的递增计数，诊断时不要跨后端比较该数值。2. **读者计数的 `+1` 必须与「首次声明」判定在同一把锁内。** 若「先判条目现役、再 Add」，两步之间条目可能被并发释放移除，`+1` 会落在已丢弃的声明上而永不配对 → `_readerCount` 永久为正，同样导致主线程被永久误拦。`RegisterRead` 的写法是锁内 `DeclareRead` 返回是否首次、首次才 `Interlocked.Increment`。

3. **「已完成」的发布必须晚于声明释放。** 完成计数（`ManagedCompletion.Remaining`）归零发生在释放之前；若完成判定只看计数，主线程会在「计数已归零、声明未释放」的窗口内 `Complete()` 返回并立即访问容器 → 被误拦。Managed 侧用 `_declReleased` 门把发布推到释放之后（`Signal` 中：释放写/读声明 → 置位 → `_done.Set()`）。
4. **并行冲突检测的 ctx 必须每次调度唯一。** 不得用池化对象的哈希充当 ctx（box 复用 ⇒ 相邻两次 Job 同 ctx ⇒ 幂等写登记与 `_readMark` 快路径跨 job 串味）。Managed 侧由 `ManagedJobScheduler.NextCtx()` 分配，tile 从所属 Job 的 completion 取，槽位复用时 `Reset` 清 `HostCtx`。

四条契约都有回归护栏：`MultiTileWriteJob_AfterComplete_MainThreadNotBlocked`、`RepeatedParallelReadJobs_NoReaderCountLeak`、`ReadClaimReleaseTests` 与探针 `tools/SafetyInterceptProbe`。

另有一条实现约束：读快路径的标记是每容器一个 `long`，值为 `(epoch << 32) | (uint)ctx`，命中即返回；未命中才进 `RegisterRead`。`_readMarkEpoch` 由 `ReleaseReadsForContext` 原子自增 ⇒ 任何 Job 结束都令全部标记失效，这是防「ctx 复用」的前提：native ctx 来自上下文池（指针可复用），只按 `(ctx, 容器)` 命中会让新 Job 跳过登记，读者计数偏少、主线程拦截失效。句柄代际不参与该标记——索引器在比对标记之前先校验 state 与 version，陈旧句柄到不了标记比对。

**第 5 条契约**：**读者声明必须与写声明同在 Job 完成点释放，不得按 tile 释放。** 所有 tile 共享一个 ctx，任一 tile 结束就 `ReleaseReadsForContext(ctx)` 会把整个 ctx 的读者计数清零，而兄弟 tile 仍在执行；主线程随后的访问因此不再被拦截。回归用例：`ReadClaimReleaseTests.SiblingTileStillRunning_MainThreadAccess_MustBeIntercepted`（双后端都跑）。

### ⚠ 跨 Job 共享的容器必须用 `GetUnsafePtr()` 访问（**不能用索引器**）

**契约**：当**多个并列的 Job** 需要访问同一个容器（哪怕各自处理的索引区间互不相交、逻辑上完全无冲突），job 体内必须
通过 **`GetUnsafePtr()` 裸指针**读写；用 `NativeArray` 索引器（`arr[i]`）会被写跟踪当成"另一个 Job 正在写该容器"而抛错：

```
System.AggregateException: One or more scheduled C# jobs failed.
  ---> System.InvalidOperationException: NativeContainer already being written by another parallel job
       (ctx=… vs …); schedule it after that job with a dependency, or use separate containers.
```

原因：写跟踪的粒度是容器而不是索引区间，并以「Job 执行上下文（ctx）」为持有者标识——并列的两个 Job ctx 不同，第二个 Job 写同一容器即判定冲突（见上文「Job 间冲突（写-写）」）。`SafetyHandleManager.ExemptWriteTracking(handle)` 对**单个句柄整体**关闭持有跟踪：调用后该句柄在主线程与 Job 中都不再被拦，框架用它给 `CreateView` 出来的外部内存视图开豁免，应用的自有句柄如需同样的"外部所有权"语义也可以这样用。

**实测症状（CPU 百万同屏工程，2026-09-13）**：把 `YSort` 的直方图阶段新增的 `Keys[i] = key`（索引器）从
`histPtr[key]++`（裸指针）风格改写成索引器后，47 个直方图 Job 并列写同一 `Keys` 数组
⇒ 上述异常直接冒泡到主线程 ⇒ **仿真中止**（外部可见现象是"单位不再生成/存活数恒 0、统计窗口稀疏"），
而同一段代码用 `keysPtr[i] = key`（裸指针）则完全正常。该工程的原实现一直用裸指针，所以此前从未暴露。

**并列 Job 共享容器的三种正确写法**：
1. `var p = (int*)arr.GetUnsafePtr();` ⇒ `p[i] = …`（最常用；ECS chunk 组件列也是这么用的）；
2. 让容器走 `NativeArray<T>.CreateView(...)` 的共享句柄（仅适用于外部内存视图）；
3. 拆成"每个 Job 独占一个容器"（各自一份私有 scratch），事后由主线程归约。

**排查建议**：看到 `AggregateException … already being written by another parallel job` 时，先找"哪个容器被两个并列 Job 同时写"，
而不是先怀疑依赖缺失 —— 索引区间不相交也会触发，这是最常见的成因。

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

### `Interlocked.CompareExchange` 的参数序（2026-09-13 修）

- **契约**：C++ 后端生成的 `Interlocked.CompareExchange(ref loc, value, comparand)` 与 C# 语义一致
  （命中 `comparand` 时写入 `value`，返回旧值）。宏形参名是 `(ptr, oldVal, newVal)`
  ⇒ 生成器必须**先 comparand（期望旧值）再 value（新值）**。
- **曾经的 bug**：`Ast/StatementTranslator.cs` 按 C# 参数顺序直传，等价于写出
  `_InterlockedCompareExchange(ptr, comparand, value)` —— 命中时**写入 comparand**、把期望值当新值，
  语义完全相反。ISPC 后端一直是正确次序（`IspcStatementTranslator` 有显式换序与注释），只有 C++ 后端错。
- **症状**：转译内核里用 CAS 做「比较并更新」的代码静默失效。实测症状是
  `while (cur > mx) { var seen = Interlocked.CompareExchange(ref mx, cur, mx); ... }` 的自旋最大值计数器恒为 0
  （值写不进去，且返回值恰好等于比较值 ⇒ 循环立刻 break，不报错、不崩溃）。
- **修复判据**：生成产物里应为 `INTERLOCKED_COMPARE_EXCHANGE32(&x, <comparand>, <value>)`；
  运行期用「CAS 自旋最大值」这类探针应能看到非零结果（修复前恒 0）。

## World 调试快照

`EntityManager.ExportDebugJson()` 在宿主线程调用，等待已登记作业后导出当前实体、版本和组件。字段来自组件元数据，仅包含生成器支持的公开字段；私有字段、指针和其他不受支持的字段不会导出。`fieldsAvailable` 表示存在可用的字段元数据，并不表示组件所有字段均已导出。共享托管组件和关系组件只导出类型。非有限浮点数以字符串表示。

`WorldDebugServer` 显式创建后监听本机，宿主线程在安全点调用 `Publish(world)` 发布快照；`GET /world` 返回最近发布的快照，首次发布前返回 503。HTTP 线程不访问 World，调用方负责更新快照和释放服务。此接口只用于可信的本机调试。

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

EntJoy / Arch 的最新同形式配对结果单独记录在[跨框架 ECS 性能对比](../gridsearch/28-跨框架ECS性能对比.md)。该轮比较 Query 区间枚举器与结构体回调，组件数为 2 和 3，实体数为 100,000；全量矩阵中的 Unity、Flecs、EnTT 和 Job 结果仍按各自记录批次解释。

## 结构变更基准

`tools/EcsComparison` 的 `--struct <实体数> <轮数>` 量四项逐实体结构变更：创建实体、销毁实体、添加组件、移除组件。两侧使用相同的逐实体调用语义，且都传**预解析的组件类型**（EntJoy `NewEntity(ComponentType[])`/`DestroyEntity`/`AddComponent`/`RemoveComponent`，Arch `Create`/`Destroy`/`Add`/`Remove`）；EntJoy 的 `NewEntity(params Type[])` 重载会在每次调用解析类型，与 Arch 的入口不同形，不用于对照。复位（预建或销毁）一律在计时之外，单次计时按轮取最小，输出每实体纳秒，并逐操作交错两侧、输出同批比值。首轮是预热轮、不计入：首轮既带 JIT 增量，又落在全新建的 Chunk 上（复用槽位无需清槽），与后续轮不是同一份工作。默认 5 轮，同一构建重复三次的比值波动在 ±0.07 内。两侧都用非线程安全 World，EntJoy 的结构锁因此不计入读数。Unity 未纳入，需要 Editor batchmode。

```powershell
dotnet run -c Release --project tools/EcsComparison/EcsComparison.csproj -- --struct 100000 5
dotnet run -c Release --project tools/EcsComparison/EcsComparison.csproj -- --query-snapshot 100000 300
```

结构变更路径的每次调用包含 Archetype 迁移、实体搬运与借用失效；遍历性能不反映这部分成本，两者需分开验收。`--query-snapshot` 单独量「结构变更后的首次查询」与「紧随其后的查询」：前者重建 Chunk 快照、后者复用，差值即逐帧结构变更世界每查询每帧的重建成本，`--struct` 的批量结构变更看不到它。

当前实现与 Arch 的相对位置：创建约 1.00 倍、添加组件约 1.10 倍、移除组件约 0.83 倍、销毁实体约 0.89 倍（10 万实体、5 轮成对取最小，`tools/EcsComparison/results/struct-entjoy-vs-arch-20261116-b.log`）。四项差额全部落在入口层：结构锁、Job 记账、原生镜像位置表写入，三者都是线程安全与原生定位所必需的；搬移本身（迁移、swap-pop、写新组件值）与 Arch 同序同量。具体数值随实现变化，用上面的命令重新测量，不引用文档里的旧值，也不与 `obj/` 下的历史记录混用。

内存回收时机：销毁实体与移除组件保留空 Chunk 与 slab，避免为了合并 Chunk 而给其中每个实体重写位置索引。普通原型新增实体复用已有未满 Chunk；扫描游标在删除时回退，压缩和整批清空时重置。指定共享值的实体通过共享值匹配器选择未满 Chunk；未指定共享值的入口沿用末块分组。内存通过 `EntityManager.CompactChunks(float thresholdPercent = 30f)` 显式归还：它把利用率低于阈值的 Chunk 合并到前面共享值组合一致的未满 Chunk，并移除、归还空 Chunk。关卡切换、批量卸载后可按内存预算在安全点调用压缩。

## 成对 A/B 与统计口径

`--ab-pair <臂A> <臂B> <轮数> [容量]` 在同一进程内只运行两臂，并逐轮反转执行顺序。2026-11-21 的同形式遍历复测使用 7 轮，每臂先预热 512 次，再执行 12 组、每组 1,024 次；每轮耗时取 12 组中位数，最终耗时取 7 轮中位数，配对比取 7 个逐轮比值的中位数。计时前后验证组件数据。具体结果和运行环境见[跨框架 ECS 性能对比](../gridsearch/28-跨框架ECS性能对比.md)。

两侧使用相同实体数、组件类型和标量更新；Chunk 容量沿用各自默认值。100,000 个实体时，两组件 Chunk 数为 EntJoy 105、Arch 100，三组件为 EntJoy 131、Arch 125。Chunk 数不做归一，结果同时反映各框架默认布局。

`Query<T...>` 的枚举器按连续匹配区间推进。无实体级过滤时，每个匹配 Chunk 返回一个区间；实体级过滤可能使一个 Chunk 返回多个区间。每次 `MoveNext` 验证迭代租约，`Current` 在返回区间前验证租约，结果的 Count 与 Span 访问验证查询借用状态。迭代租约在遍历期间阻止结构与关系变更；遍历结束后保留的结果视图通过查询借用状态检查版本。结构变更和 `EntityManager.Dispose()` 会拒绝仍有活动查询的情况；管理器已释放时查询借用检查抛出 `ObjectDisposedException`。查询枚举器副本共享租约，对一个副本调用 `Dispose()` 会使同次枚举的其他副本在 `MoveNext()` 或 `Current` 时抛出 `InvalidOperationException`。

Enabled 与关系过滤由游标寻找连续匹配区间，不以每个实体调用一次 `MoveNext`。写入关系列仍被拒绝，以维护关系索引；组件复制钩子内的 ECS 可写访问也会被拒绝。已经取得的 `ref`、`Span` 和原始指针无法由版本检查撤销，调用方须保持其存储有效，并避免与结构变更并发访问。

`World.GetOrCreateEntityQuery` 和双组件及生成的多组件 foreach 共用 EntityManager 的查询注册表。规则数组顺序不影响查询身份；首次注册保存键的数组快照，缓存命中不复制数组。显式 EntityQuery 的键包含完整过滤规则；foreach 的 Archetype 匹配键保留组件条件及 Shared/关系类型，动态 Shared 值、关系目标、Changed 条件和数量限制由当前枚举器保存。foreach 复用匹配 Archetype 集合，仅在 Archetype 集合版本改变时刷新；Shared 和 Changed 条件进入 Chunk 时检查，获取匹配 Archetype 不重建动态 Chunk 过滤缓存。

Query 枚举器保存当前 Chunk、连续区间边界和查询借用状态；游标负责过滤与 Chunk 切换。无实体过滤时区间覆盖整个 Chunk；Enabled 过滤按位图寻找连续启用区间，枚举器各自保存扫描状态，不分配组合位图。启用位在读取对应位图字时采样，枚举期间修改启用状态不保证实时反映到当前枚举。关系过滤由游标按目标匹配并产出连续区间。管理器持有结构与关系两个借用版本源；结构变化使两者失效，关系变化使关系版本源失效，释放管理器使两者失效。`QueryReadState` 保存共享借用标记，结果访问时验证其有效性。组件类型元数据按泛型类型缓存，Archetype 使用稠密索引查找常用类型，稀疏类型 ID 回退到字典。Chunk 视图构建 Span 时校验借用版本；关系只读限制、copy hook 写保护及 Job 依赖仍然生效。

Chunk 快照按两代缓冲复用：结构变更后的首次查询改写上一代，稳态不分配数组；结构变更使已有查询借用失效；实体枚举器在下一次推进、读取 Current 或访问结果属性时拒绝访问，Chunk 视图在获取列视图时拒绝访问。底层游标不提供独立的生命周期保护，使用方须在读取快照前校验借用。实体位置把槽位放在低 16 位、块号放在高 16 位的正数区：单块实体数不得超过 65536，单原型块数不得超过 32768，超限在建立边界时抛出。`EntityIndexInWorld.ClearLocation` 之后块号读 -1、槽位读 65535，存活判定只看 `Archetype`。

C++ Chunk 转译器在每次 Execute 入口保存实体数量，Count 和组件数组长度使用同一局部值。该调用内禁止结构修改，数量保持固定；编译器可据此优化循环，并自行生成别名检查、向量循环和标量回退。C# IJobEntity 的生成代码逐 Chunk 解析组件列，按参数的读写声明选择 Span 或 ReadOnlySpan，从组件 Span 长度取得循环上界；包含 Entity 参数时缓存实体列并保留真实 Id 和 Version。无启用过滤时整块交给一个非内联方法，该方法内递减迭代，形参以列基址加索引偏移代入；有启用过滤时按位图字推进，连续启用区间达到 8 个实体即整段交给同一方法，更短的区间逐实体内联执行。按值组件参数使用局部副本。C# IJobChunk 同样逐 Chunk 构建视图并检查 Span 边界。矩阵中的 EntJoy 和 Unity Chunk 循环均在循环前缓存 Count。

`Query<T...>()` 每次枚举产出一个连续匹配区间的 `ChunkResult<T...>`，调用方可访问该区间的列视图。`QueryChunks<T...>()` 提供 Chunk 视图入口，调用方在 Span 上自行编写实体循环。两者都受查询借用和结构变更租约约束，具体性能需按相同循环体与 API 形式比较。

Enabled、关系过滤、多 Archetype、复杂计算和调度依赖不在此矩阵内。现有 `--matched-filtered`、`--matched-dependency`、`--verify-native-filters` 为独立入口；其结果需单独注明协议。

## SharedBlob 和调试 pin

- `SharedBlob<T>` 是带显式引用计数的值类型。复制其值不会自动增加引用计数；需要共享副本时必须调用 `Clone()`，每个成功的 `Clone()` 对应一次 `Dispose()`。
- 固定对象只经 `NativeArray.FromExternalPtr` 显式声明；该 API 不拥有外部内存，调用方自行保证生命周期，无需额外释放调用。

## 已知设计限制（不是实现性 bug）

以下行为需要调用方遵守契约，框架不会把它们转换为可恢复错误：

- 依赖图中的环、在 Job 内同步等待自身相关句柄会造成逻辑死锁；调度器不尝试推断或破坏依赖关系。
- ECS 结构性 API 仍是主线程模型；并发调用属于未定义的应用层行为，即使底层容器本身具备部分线程安全能力。
- `SharedBlob<T>` 的值复制不增加引用计数，跨系统共享必须使用 `Clone()`。
- 重复 `JobSystem_ReleaseHandle` 属未定义行为：C ABI 的句柄是不带代次的裸指针，无法区分「已释放」与「已被复用」；托管层用槽位 + 代次拦截，裸 C/C++ 调用方需自行保证只释放一次。
- 隐式批收集层已移除；成批提交请用 `BatchScope`（显式 Add/Submit/CompleteAll），语义在两个后端一致。
- 丢弃未完成、未释放的 `JobHandle` 会泄漏槽位与原生所有权（结构体无终结器，框架无法判定「确定不要了」）；`Shutdown` 的 `ReleaseAll` 只兜底清理仍登记的句柄。
- 调试 pin 地址只在对象保持存活且未释放 pin 时有效；不得缓存到业务生命周期。
- Job 之间的冲突检测只覆盖「写-写」：不同 Job 对同一容器的并发读（读读共享）或读-写组合不作为 Job 间冲突检测目标，并行读写同一容器时的确定性需由上层保证。主线程与 Job 的任意读/写组合则由上述「主线程访问拦截」覆盖。
- **2026-09-27 审计收尾修复（均有可复现 RED → 回归）**：
  - `EntityQuery.RefreshIncremental` 原来只比 **Archetype 数量**判断能否复用匹配集合；`World.Restore()` 会整体重建且数量常相同 ⇒ 查询继续引用**已释放** Archetype、**静默返回 0 个实体**（实测 `Expected: 3, Actual: 0`）。现在比 `EntityManager.ArchetypeSetVersion`（新建/清空/Restore 递增）。回归：`QueryRestoreAndMemoryReportTests`。
  - `MemoryReport.TotalEntityCount` 原来填的是 `entityCount`（**已发放 id 计数**，Destroy 不递减）⇒ 销毁后仍显示历史峰值（实测 `Expected: 3, Actual: 10`）。现在填**存活数**（各 Archetype 计数求和）。`EntityManager.EntityCount` 保留原语义并在 XML 文档中写明"不是存活数"（兼容按 id 遍历的既有用法）。
  - `ScheduleGraph` 的执行顺序原来依赖**注册顺序**（对称读写冲突的自动边按 i<j 定方向；层内 `List.Sort` 不稳定）⇒ 同一组系统换个注册顺序就产生不同的提交顺序。现在双向冲突按类型全名定方向、层内按 `Order` + 类型全名排序。回归：`ScheduleDeterminismTests`（两种注册顺序拍平后必须逐位相同）。
  - `SystemRunner.ComputeIncomingDependency` 对**单个**依赖不再构造组合句柄（`JobHandle` 在 `Complete` 时确定性释放原生所有权）⇒ 消除每帧每冲突系统的无谓句柄抖动。
  - `TempAllocator.Reset()` 的锁序：旧实现**先取 `_resetLock` 再等待活跃 job**，而跨线程 `TempAllocator.Free` 要拿同一把锁 ⇒ 「Reset 等 job、job 等锁」永久死锁。现在先完成任务再取锁。回归：`TempAllocatorLockOrderTests`（受控 hook 精确复现交错，旧锁序下有界等待超时失败）。
  - `SparseTileDeque` 容量校验：`RoundUpPow2(0xFFFFFFFF)` 溢出成 0 ⇒ `capacity_=0`、`mask_=2^32-1` ⇒ `new Slot[0]` 后用 mask 索引**越界读写**；且 ctor 标 `noexcept` 时 `new[]` 失败直接 `std::terminate`。现在显式拒绝过大/溢出容量。回归：`SparseTileDequeTests` 的 `PASS SparseTileDequeCapacityValidation`。
  - `ChaseLevScheduler::ApplyAffinity` 的 `KAFFINITY(1) << (1+i)` 在 `1+i ≥ 64` 时是 UB 且掩码为 0（静默不绑核）：现在跳过超范围核心。**本机 worker 数 ≤ 8，无法构造该分支的运行时用例**（属防御性修复，未取得 RED）。
  - **ImGui 调试面板的停止路径**（2026-09-27）：面板线程在 `Launch()` 里 `std::thread::detach()`，而 `JobDebuggerGUI::Shutdown()` 是空实现、`Scheduler::Shutdown()` 也不调用它 ⇒ 面板线程**比 JobSystem 活得更久**并继续读状态，且一次性 `g_guiLaunched` 永不复位（关停后再也无法打开面板）。现在：GUI 主循环每帧检查 `g_guiStopRequested`；`Shutdown()` 置位后**有界等待**（≤3s）`g_guiRunning==false`；退出路径复位 latch；`Scheduler::Shutdown()` 在拆 worker/状态**之前**调用它。**注意**：原先怀疑的"关停期 UAF"**不成立**——读取器都不 deref 调度器（`CurrentWorkerCount()` 读全局原子、`GetWorkerSnapshots` 读全局数组、名字表受锁保护），本次修的是生命周期与可重启性。无 ImGui 构建（CMake/CI）走空实现分支；ImGui 分支已用 `cl /DENTJOY_IMGUI_ENABLED=1` 单独编译验证（exit 0），**运行时未验证**（无头环境无法创建 D3D11 窗口）。
  - **帧末回收后陈旧 Temp 容器的 `Dispose`**（B18 残留，2026-09-27 修复）：`TempAllocator.Reset()` 会对帧末未手动释放的 Temp 容器 `MarkReleased` 并把内存归还池子；此后若调用方仍对那个**陈旧容器**调用 `Dispose()`：① index 已被新容器复用 → 旧实现会把**新容器的 index 再次入队**（同一 index 可能被发给两个容器，安全跟踪失效）；② index 未复用 → 仍按地址 `UnsafeUtility.Free`（那块内存可能已重分配给别人 ⇒ 释放别人的块）。现在释放路径要求"句柄仍活着"（`SafetyHandleManager.IsLive` = 状态 `Active` **且** version 与句柄一致），陈旧 Temp/TempJob 容器的 `Dispose` 降级为**幂等空操作**，活着的容器仍正常释放。回归：`TempStaleDisposeTests`（索引复用 RED 锚点 + "活容器必须真释放"反向守卫）。**规避仍成立**：Temp/TempJob 容器按契约由帧末统一回收，不要手动 `Dispose()`。
  - **codegen marker 缺口核对**（2026-09-27）：`__ENTJOY_UNSUPPORTED` 标记由 7 个核心翻译器的 `default` 分支与 SIMD/ISPC/嵌套 `return` 路径发射；新增 `NT15_UnsupportedMarkerCoverageTests` 表驱动探针（`unchecked` 块、`goto`/label、`throw`、`try/catch`、`lock`、`using` 语句、`switch` 语句、`checked` 块、`stackalloc`、lambda/委托、非数组 `foreach`），断言每种构造**必须"有 marker 或 有生成器诊断"**，11/11 通过（`GeneratorDriverRunResult.Diagnostics` 只含生成器诊断、不含 C# 编译错误，故不会假绿）。这不是穷举（构造清单会随后续发现扩充），但把"新增分支漏写标记"变成了红灯。**同日补齐 ISPC 侧最后一处漏标记**：`IspcStatementTranslator` 的 `SendEvent(非对象创建实参)`（即 `SendEvent(已有变量)` 而非 `new T { ... }`）原本只写一行普通注释 ⇒ ISPC 后端**静默丢掉该次事件写入**且构建照过；现改为 `{UnsupportedMarkers.Stmt}ISPC_SendEventNonObjectCreationArg`，构建期扫描会让它失败。全仓所有 `SendEvent(...)` 调用点都是 `new T {…}` 形态（无此形状）⇒ **零爆炸半径**，不会打断任何 shipped 样例。ISPC 侧其余静默面已逐条核过（见 `NativeTranspiler-Boundaries-and-Diagnostics.md`）。
- **2026-09-27 复核后驳回的两条审计疑点（有证据，不修）**：① **defer-wake"漏唤醒"**——`ENTJOY_DEFER_WAKE=1` 时 `SubmitBatch` 只置 `g_pendingDeferredWake`，但 `JobHandle::Complete()`（`JobSystem_State.cpp`）与批量提交导出（`Exports.cpp` 末尾 + 异常路径）都会 `FlushDeferredWake()`/`WakePending()`，且 `DeferWakeEnabled()` 把 env 缓存进 `static const bool` ⇒ 框架内调用点不存在漏唤醒窗口。② **JobProfiler seqlock**——写侧 `seq` 奇/偶 + release 配对、读侧 `s1` 奇偶判断 + 二次读比对，逻辑正确；`ReadAll` 在并发 Push 下的少量丢失/重复已在源码注释中显式声明为诊断设施的可接受行为。
- **系统间"读→写"已串行（2026-09-27 修复，口径 3：默认安全 + 可回退）**：原先只对 `slot.WriteComponents` 调 `SetLastWriter`，`[Read(X)]` 系统结束后不给后续 `[Write(X)]` 留依赖 ⇒ 前一系统的 Job 仍在飞时，后一系统可与它并发访问 X（撕裂/陈旧读）——这是当时唯一**静默**的竞态。现在 per-type 表拆两份：
  - `lastWrite[X]`：写系统写回；读系统与写系统入站合并（原行为）。
  - `lastRead[X]`：读系统写回（多读系统时 **merge**，不是覆盖——写系统要等的是全部读 Job）；**只有写系统**入站合并；写系统完成后清空（这次写已经等过所有读）。
  - 读系统**不**合并 `lastRead` ⇒ **读读仍然并行**（反向守卫用例断言两个读系统的 Job 时间窗必须重叠）。
  - 回退开关：`ENTJOY_SYSTEM_READ_WRITE_ORDER=0`（或 `SystemRunner.ReadWriteOrderingEnabled = false`）恢复旧行为。
  - 代价实测（交错 A/B，8 对；本机 4 worker）：**读多写少**图（3 组件 × 3 读 + 1 写，读系统排在写系统之前 = 真正会命中的形状）ON 中位 1.643 ms / p95 1.807 ms，OFF 中位 1.644 ms / p95 1.773 ms，成对中位比值 OFF/ON = 0.9996 ~ 1.00；把单系统 Job 加重到 ~1.9 ms（8192 实体 × 512 轮，22.5 ms/帧）后成对中位比值仍是 0.9996。**结论：本机/workload 上测不出代价** —— 帧末尾的全量等待（`TempAllocator.Reset → CompleteActiveJobs`）与"每帧系统数 × 每系统 Job 时长"决定了关键路径，读→写串行边落在这条路径之外。⚠ 未测场景：并行度**未饱和**（读 Job 比 worker 少）且读 Job 很长时，写 Job 原本能挤上空闲 worker，此时串行化代价会显现（理论上限 ≈ 写 Job 时长占帧时间的比例）。
  回归：`SystemReadWriteOrderTests`（`WriterSystem_WaitsForReaderSystemJob` 红→绿主用例 + 读读并行反向守卫 + 开关回退 + 读表生命周期）。
- **`JobHandle.CombineDependencies` 组合句柄已确定性回收（2026-09-27 修复）**：三条回收路径——① 单个依赖不再组合（R11）；② `SystemRunner` 自己组合出的入站句柄"用后即释"（未 adopted 进写表时）；③ `EntityManager` 在"剪枝已完成 Job""覆盖依赖表旧值""全量等待后清空依赖表"三处，对**已完成**句柄显式 `Release`。未完成的句柄**绝不**提前释放（所有 `JobHandle` 拷贝共享同一槽位和代次，提前释放所有权 会让 `_activeJobs` 记账项与用户手里那份拷贝的 `Complete` 双双退化成空操作 ⇒ 等待/结构变更屏障静默消失）。原生侧新增 `JobSystem_GetLiveHandleCount`（`CreateState - RecycleState`）作为断言口径：1000 帧 + 无 GC 区域下 `EntJoy.ECS.Tests` 的 `TwoDependencyGraph_NativeHandlesDoNotGrowAcrossFrames` 实测增长 **0**（关掉上述任一路径分别增长 2997 / 2996）。
- **`ScheduleGraph` 的对称读写冲突，边方向取决于注册顺序**：当两个系统互相冲突（A 写 X 读 Y、B 写 Y 读 X）时，单一冲突边的方向按注册先后决定，因此提交顺序随注册顺序变化；层内顺序用 `Order` 排序但排序不稳定（同 Order 时）。需要确定顺序时请显式使用 `[OrderBefore]/[OrderAfter]`。
- **Managed 回退后端的完成协议（2026-09-16 已修复，此处保留记录）**：此前的缺陷是「完成态发布」与「安全声明释放」不在同一同步点 —— `IsCompleted` 只看 `Remaining == 0`，而读写声明在计数归零之后才释放，主线程可能在声明释放前观察到「已完成」→ `Complete()` 后的合法访问被误拦；另一个成因是托管路径的 ctx 取自 `RuntimeHelpers.GetHashCode(box)`，而 box 被 `ParallelCache<T>` 池化复用，相邻两次 Job 可能拿到同一 ctx。现实现为：`ManagedCompletion.Signal()` 按「释放写声明 → 释放读声明 → 置 `_declReleased` → `_done.Set()` → 派发回调」的顺序发布，`IsCompleted` 要求 `Remaining == 0 && _declReleased == 1`（`EntJoy.Jobs/Managed/ManagedJobHandle.cs`），且每次调度由 `ManagedJobScheduler.NextCtx()` 分配唯一 ctx。回归证据：`tools/SafetyLockOverheadBench/repro`（隐藏 `NativeDll.dll` 强制 Managed）**触发=0、残留状态为空、正常退出**；守卫用例见 `MultiTileWriteJob_AfterComplete_MainThreadNotBlocked`、`RepeatedParallelReadJobs_NoReaderCountLeak`。
- **两条后端都必须被测试覆盖，且不得隐式切换**：`EntJoy.ECS.Tests` 的运行后端取决于进程能否找到 `NativeDll.dll`（`AppContext.BaseDirectory` → 入口目录 → 程序集目录 → CWD 上溯）。历史上因此出现过「同一套测试本地跑 Native、CI 跑 Managed」的静默差异。现在测试用环境变量 `ENTJOY_TEST_BACKEND=native|managed` 显式指定，并由 `BackendSelectionTests` 断言实际后端与请求一致；CI 对两条后端分别跑一遍。
- 托管 `IJobEntity.Execute` 支持块体和表达式体，原生转译要求块体。DOTS 式 `Entity` 参数的 `e.Id` 是全局实体序号（对齐镜像 SoA 槽位），三后端（C# / C++ / ISPC）均支持，且仅当 Execute 声明了 `Entity` 参数时才传递实体数组。
- **并行创建未提供**：`ParallelWriter` 支持销毁、组件写入及关系目标设置/解除。
  `CreateEntitiesRange` 由主线程记录；所有结构变更在主线程回放。
- **ISPC 后端未接逐组件 enable 位图 API**：`ArchetypeChunk.GetEnableBitMapPtr<T>()` 目前只有 C++ 后端转译
  （ISPC job 使用它会得到 ISPC/C++ 编译错误，不会静默错值）。
- **`IJobChunk` + `AutoSIMD` 的收益未证明**：双组件整结构体回写的正确性已逐实体验证（不一致=0），
  但没有证据表明该路径比标量 C++ 更快（历史结论是 `AutoSIMD` 在 `IJobParallelFor` 上慢 ~10%）。

## 通过 NuGet 包消费时的运行时契约（2026-09-17）

包的组成（`EntJoy.ECS` / `EntJoy.Jobs` / `EntJoy.Collections` / `EntJoy.Mathematics`，lockstep 版本，**仅 win-x64**）：

- `EntJoy.Jobs` 携带运行时 `runtimes/win-x64/native/NativeDll.dll`、原生链接套件（`build/native/`：`NativeDll.lib` + 头 + `tasksys.cpp`）、
  `NativeTranspiler` 分析器与 MSBuild 任务（`tools/`）、以及 `buildTransitive/` 接线。`EntJoy.ECS` 依赖它，因此**只写一条 `PackageReference EntJoy.ECS` 即可**。
- 包模式下 `NativeDll.dll` 由 props 复制到 `$(OutDir)` / `$(PublishDir)`；消费者**不重编 NativeDll**（也不编 imgui）。
  用 `[NativeTranspile]` 时，本地只编出 `NativeTranspiled.dll` 并链接包内 `NativeDll.lib`。
- **发布渠道与还原凭据**：包发布到 **nuget.org**（可匿名还原）与 **GitHub Packages**（`nuget.pkg.github.com/tianqiyuan520`）。
  后者对**公开包也不支持匿名还原**（实测 `401 (Unauthorized)` / `NU1301`），消费方必须配 classic PAT（`read:packages`，
  fine-grained 不支持），并建议加 `packageSourceMapping`——否则该源的鉴权偶发失败会连累整个 restore（连它上面根本没有的
  公共包也失败）。发布由 `v*` tag 触发，见 [NativeTranspiler：边界、诊断与回归防线](NativeTranspiler-Boundaries-and-Diagnostics.md) §7。

必须遵守的契约：

- **两个原生 DLL 必须同目录**：`NativeTranspiled.dll` 与 `NativeDll.dll` 由运行时从同一目录解析
  （查找顺序见加载器实现）。缺任一者：前者静默降级为"仅托管路径"，后者直接 `NativeDll.dll is not loaded`。
- **头文件/布局必须与预编译 DLL 同版本**：包内头与 `NativeDll.lib`、`NativeDll.dll` 来自同一次打包 ⇒ 消费者**不得**
  混用不同版本的包（例如把 `EntJoy.Jobs` 1.0.0 的头与该包 1.0.1 的 DLL 拼在一起）；升级请整体升级四个包（lockstep）。
- **ABI 校验覆盖到「版本号 + 统计结构布局」，未覆盖「任意 ABI 结构的布局哈希」**：`LoadNativeDll` 会要求 `JobSystem_GetAbiVersion` 导出存在且等于 `ExpectedAbiVersion`，不满足则 `NativeLibrary.Free` + 回退 Managed（`EntJoy.Jobs/Native/NativeJobCore.cs`，回归用例 `tools/JobSystemBugTests/Stage11_AbiFixture` 的 `stub_no_abi` / `stub_wrong_version`）；初始化后还会由 `ValidateStatsLayout()` 校验统计结构的偏移/大小。残留缺口是：**改动任何跨 ABI 的 job 结构/适配器布局时必须手动递增 `ExpectedAbiVersion`**，没有基于头文件/布局哈希的自动门禁 ⇒ 忘记递增时错配仍是静默错值。
- **写 native job 需要本机 C++ 工具链**：CMake + MSVC（或 VS 自带 ClangCL；缺 ClangCL 自动回退 MSVC）；
  `Target = Ispc` 还要求 `ispc` 在 `PATH`。**纯 C#（不写 `[NativeTranspile]`）不需要任何工具链**。
- **独立消费 `EntJoy.Jobs` 时**：只有数组类 job（`IJob`/`IJobFor`/`IJobParallelFor`/`IJobParallelForBatch`）可转译；
  `IJobChunk`/`IJobEntity`/`SendEvent` 的类型定义在 `EntJoy.ECS` 内，无该引用时无法表达。
  生成器会在"生成物与是否引用 ECS"不一致时报 **NT029/NT030**（见边界文档 §4）。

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

## 调度与命令缓冲的错误边界

- 类型化 Native 调度在分配上下文前准备回调与清理指针；Raw 调度从调用开始接管上下文，负责提交失败时的清理。成功提交后的依赖登记使用既有句柄所有权回滚路径，类型化入口不会重复清理已接管的上下文。
- 带非空 `ThreadCounter` 的调度重载报 `NotSupportedException`；空计数器转发普通调度入口并保留原依赖。
- ECB 在分配和写命令前检查字节数、元素数与容量溢出。共享销毁的字节区和销毁表槽位一起预留；失败不推进任一计数，成功预留后的有效载荷由生产者独立写入。Playback 仍要求全部生产者先完成。

## 同步执行与未初始化提交

- `Run` 路径不发布句柄、不注册作业名与诊断 id；诊断仪表里看不到这些作业。
- 同步执行抛出的 C++ 异常统一为 `InvalidOperationException`，异常文本为原始 `what()`。
- 未调 `JobScheduler.Initialize()` 就提交时，四类入口都会自行启动调度器；不再抛「尚未初始化」。
- 若要保留显式报错的行为，需在提交前自行检查调度器状态。