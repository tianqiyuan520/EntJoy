# ECS 状态与职责地图

本文说明 `EntJoy.ECS` 的主要状态由谁拥有、哪些边界不能随意拆。项目级依赖见[架构地图](Architecture-and-Project-Layout.md)，公共保证见[运行时契约](Runtime-Contracts-and-Known-Limitations.md)。

## EntityManager 是协调根

`EntityManager` 是一个 `unsafe partial class`，协调实体身份、原型/Chunk、组件列、查询缓存、关系、观察者、Job 跟踪与结构变更。partial 文件按主题组织，不代表每个文件可以独立成服务；它们共享同一组不变量和结构锁。

| 职责 | 文件/类型 | 拥有的关键状态或动作 |
|---|---|---|
| 核心身份与存储协调 | `Entity/EntityManager.cs` | 字符串表、原型数组及身份版本、实体定位表、实体 Id 上界、结构版本、作业依赖检查后的结构变更入口、构造与释放 |
| 实体创建/销毁 | `EntityManager.Creation.cs`、`.Destroy.cs`、`.Compaction.cs`、`.Identities.cs` | 建实体、Prefab 实例化入口、销毁与回收、压缩；只通过结构变更作用域修改 Archetype |
| 非托管实体回收栈 | `EntityManager.Recycling.cs` | LIFO 的 `Entity*`、容量与计数、入栈/扩容/清空/释放；销毁路径入栈，关系删除准备可预留容量，释放路径在核心 Dispose 中调用 |
| Job 跟踪状态 | `EntityManager.JobState.cs` | `_activeJobLock`、`TrackedJob`、活跃/未定原型 Job 集合、写入组件映射、按来源索引，以及组件最后读写归属 |
| Job 生命周期与依赖 | `EntityManager.JobTracking.cs` | 在 `_activeJobLock` 下登记、完成、收割和判定读写依赖；与调度器的完成/快照对接 |
| 结构变更协议 | `EntityManager.cs` + `.JobTracking.cs` | 检查活跃迭代、作业依赖、延迟队列，再由 `BeginStructuralMutation` 进入结构锁；各写路径持有结构/操作锁后做原型与列更新 |
| 组件与元数据 | `EntityManager.Components.cs`、`EntityManager.ComponentAccess.cs`、`ComponentTypeManager`、`ComponentMeta` | 组件类型身份/布局、普通列读写、可启用位、变更位与元数据注册；ComponentAccess 是泛型 Set/Get/TryGet/Has/lookup 入口 |
| 查询 | `EntityManager.QueryCache.cs`、`EntityQuery`、`QueryBuilder`、`QueryReadState` | 查询键缓存、匹配集合刷新、动态筛选、迭代计数租约；QueryCache partial 拥有结构与关系借用版本及失效入口，`QueryBorrowVersion` 使旧视图失效 |
| 关系 | `Entity/EntityManager.Relation.cs`、`RelationIndex`、`RelationListStore`、`RelationTargets` 与其余 `EntityManager.Relation*.cs` | Relation partial 拥有反向与多实例正向存储字段；其余 partial 负责关系命令、级联删除准备、迁移/克隆与快照恢复 |
| 共享组件 | `EntityManager.SharedComponent*.cs` | 按实体共享值存储、创建与回收；不是可写普通列 |
| 观察者/事件/系统 | `Observer/`、`Event/`、`System/`、`Observer*.cs` | 对结构/组件变化排队回调；System 分组和运行期 API；事件流有独立生命周期 |
| 快照 | `EntityManager.Snapshot.cs`、`.RelationSnapshot.cs`、`.MultiRelationSnapshot.cs`、`World.TakeSnapshot/Restore` | Snapshot 写入组件/启用位段，关系 partial 负责关系段，整体恢复保持整 World 校验边界；运行布局不是持久化格式 |
| 诊断 | `EntityManager.Diagnostics.cs`、`.DebugDump.cs`、`.DebugJson.cs`、`Entity/MemoryReport.cs` | Diagnostics 生成内存报告，MemoryReport/ArchetypeMemoryInfo 是报告数据模型，DebugDump/DebugJson 只读导出字段、实体与原型；不拥有写权限 |

## 同步边界

1. **查询借用与结构锁是两种不同协议。** `QueryBorrowVersion` 用原子代次与令牌使结构/关系变化后的旧查询视图失效；`_structuralLock` 是保护实际结构修改的可重入 `Monitor`。不能把查询只读迭代误当作持有结构锁。
2. **`_activeJobLock` 只保护 Job 跟踪状态。** 读写依赖查询、登记与收割在该锁内；结构写先检查依赖并按需等待，不能把外部 Job 执行或任意 ECS 回调带入这个锁造成死锁。
3. **延迟结构变更必须先分流。** 在 `BeginDeferred` 作用域中，可排队操作进入 `DeferredCommandBuffer`，不支持延迟的操作显式拒绝；不能在持有结构锁时部分立即执行、部分排队，否则破坏书写顺序。
4. **Job 执行体内禁止结构变更。** 必须在争用结构锁前识别当前由调度执行的 Job，把可能的主线程等待/Job 抢锁死锁变成明确异常。
5. **迭代中禁止立即结构修改。** `EnterStructural` 在取得可重入结构锁后检查 `_activeQueryIterations`；需要变更时使用显式延迟作用域，由退出时统一回放。
6. **失败路径优先显式化。** 结构写、关系删除准备和 Job 收割中的顺序由测试固定；不能为“看起来更松”去掉预检查或改成事务假象，ECS 没有通用回滚。

## 子系统的边界

| 目录 | 主要职责 | 不负责 |
|---|---|---|
| `Entity/` | 实体身份、创建/销毁、EntityBuilder、EntityManager 各主题 partial | 原生 Job 调度内核 |
| `Archetype/` | 原型类型集合身份、列指针布局、迁移与销毁 | 外部查询条件语义 |
| `Chunk/` | 连续 Chunk 存取、枚举、启用/变更掩码、延迟命令缓冲 | 跨实体事务 |
| `Query/` | QueryBuilder、EntityQuery、过滤器、遍历游标、可选读取与随机访问 | 结构变更本身 |
| `Component/` | 组件标记、类型元数据、生命周期/注册 | 调度或持久化的通用事务 |
| `Relation/` | 关系标记、槽、目标存储与原生 lookup | 普通单实体组件存储 |
| `JobSystem/` | ECS 作业适配、调度、依赖跟踪、原生桥接 | 通用原生调度器实现（在 Jobs/NativeDll） |
| `Observer/`、`Event/` | 变更回调登记/派发、事件流 | 通用消息总线或托管任务调度 |
| `Storage/`、`Text/` | ECS 定位存储、`StringId` 与短文本；原生容器统一由 `EntJoy.Collections` 提供 | 图形渲染、游戏业务逻辑 |
| `World/`、`System/` | World 门面、系统组、运行期 API 与查询调试 | 引擎渲染循环或场景编辑器 |

## 为什么不再按行数拆 EntityManager

- `EntityManager.cs` 从最初约625行降到当前523行：Job 状态/回收栈、查询借用版本与失效方法、关系存储字段分别归位到 `JobState`、`Recycling`、`QueryCache`、`Relation` partial（当前 QueryCache 69 行、Relation 286 行，含 using/空行）。这是同类型内状态归位，不改方法逻辑。
- 其它大文件也有明确主题：`RelationClone`、`RelationMutation`、`SnapshotValidation` 等。原 536 行 `Diagnostics.cs` 已按职责分为内存报告 65 行、调试打印 123 行、快照写入与恢复入口 155 行、泛型组件访问 199 行；Prefab 实例化入口归入 `Creation.cs`。
- 可安全独立的是**无状态纯计算**或**单一资源拥有者**；当前回收栈、Job 跟踪、查询失效版本与关系存储字段满足后者。跨关系、观察者、迭代租约与结构锁的写入流程暂不抽成服务。
- 若未来抽出真正独立服务，必须先满足：明确字段所有权、无跨锁回调、失败语义可测试、结构变更入口仍保持唯一协议。仅换文件名或 partial 不构成这种收益。

## 修改定位

| 要改的行为 | 先读/改 | 必查回归 |
|---|---|---|
| 创建/销毁实体或复用 Id | `EntityManager.Creation/Destroy/Recycling` | ECS 全量；实体生命周期、快照、回收相关 |
| Prefab 批量实例化 | `EntityManager.Creation.SpawnFrom` → `RelationClone.CloneEntitiesCore` | 克隆、关系重映射、回收与快照 |
| 作业完成与组件最后写者 | `EntityManager.JobState/JobTracking` | ECS Job/调度、NativeTranspiler 生成与原生套件 |
| 查询结果陈旧/结构变更异常 | `EntityManager.QueryCache`、`QueryReadState`、结构变更入口 | 查询、迭代、延迟命令、观察者、关系 |
| 关系存储/级联删除 | `EntityManager.Relation*`、`Relation/` | 关系、快照/克隆、多目标与原生关系 |
| 组件列布局或变更标记 | `ComponentTypeManager`、Chunk、生成元数据 | ECS 全量 + NativeTranspiler 原生对照 |
| 泛型组件读写/可选值 | `EntityManager.ComponentAccess`、`Components`、`ComponentTypeManager` | 组件、可启用位、观察者、原生读取 |
| 报告/调试输出 | `EntityManager.Diagnostics`、`DebugDump`、`DebugJson` | ECS 全量；确认字段布局或报告文本改动 |
| 快照段格式/写入 | `EntityManager.Snapshot`、`RelationSnapshot`、`MultiRelationSnapshot`、`SnapshotValidation` | 快照、克隆/恢复、关系、字符串表 |

这是维护导航，不是新的公共 API 或并发承诺；精确线程安全与失败边界以运行时契约为准。
