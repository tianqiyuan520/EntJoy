# EntJoySample 示例目录

默认入口是 [MultiComponentBatchSample.cs](../../samples/EntJoySample/26_MultiComponentBatch/MultiComponentBatchSample.cs)。样例工程用 `EntJoySampleEntry` 选择可独立运行的入口；构建与运行命令见 [EntJoySample](../../samples/EntJoySample/README.md)。

| 场景 | 源码 | 核对内容 |
| --- | --- | --- |
| 作业调度 | [NativeJobSchedulingSample.cs](../../samples/EntJoySample/17_NativeJobScheduling/NativeJobSchedulingSample.cs) | 六种原生 Job 接口的 Run/Schedule、显式依赖、完成顺序、原生和托管回退、列变更 |
| ECS 查询与事件 | [QueryRuntimeExample.cs](../../samples/EntJoySample/08_ECS/Demos/Queries/QueryRuntimeExample.cs) | `WithChanged<T>()`、`ChangedSince()`、延迟结构变更、帧事件 |
| 快照与关系 | [SnapshotRuntimeExample.cs](../../samples/EntJoySample/08_ECS/Demos/World/SnapshotRuntimeExample.cs) | 逻辑载荷、共享值、启用位、关系复原、组克隆端点重映射 |
| 实体定位 | [EntityLookupExample.cs](../../samples/EntJoySample/10_EntityNativeLookup/EntityLookupExample.cs) | `TryGet()`、`Locate[id]`、组件指针和回收后的实体代次 |
| 原生容器 | [CollectionsRuntimeExample.cs](../../samples/EntJoySample/04_NativeCollections/CollectionsRuntimeExample.cs) | `NativeList.AsArray()` 的失效边界及 Temp 容器的作用域 |
| 数学 | [MathRuntimeExample.cs](../../samples/EntJoySample/09_SIMD/MathRuntimeExample.cs) | 大有限分量的长度和归一化 |
| 原生文本 | [18_NativeText/NativeTextSample.cs](../../samples/EntJoySample/18_NativeText/NativeTextSample.cs) | 无组件直接演示 `StringId`、展示层拼接（`伤害 1234`）与 `FixedString64` |
| 组件生命周期 | [19_ComponentLifecycle/ComponentLifecycleSample.cs](../../samples/EntJoySample/19_ComponentLifecycle/ComponentLifecycleSample.cs) | `[ECSComponentLifecycle]` 生成并注册 Dispose / Copy / Snapshot，资源字段的复制、恢复与释放 |
| AutoSIMD 控制流 | [20_AutoSimdControlFlow/AutoSimdControlFlowExample.cs](../../samples/EntJoySample/20_AutoSimdControlFlow/AutoSimdControlFlowExample.cs) | 中文注释与逐项输出，展示 varying 循环提前 `return`、多语句 `if/else` 互补掩码副作用与通用生成器回退，逐元素核对托管结果 |
| 单值原生引用 | [21_NativeReference/NativeReferenceSample.cs](../../samples/EntJoySample/21_NativeReference/NativeReferenceSample.cs) | Collections 直接读写；原生静态函数只读 `.Value` |
| 原生哈希表 | [22_NativeHashMap/NativeHashMapSample.cs](../../samples/EntJoySample/22_NativeHashMap/NativeHashMapSample.cs) | Collections 直接增删改查；原生静态函数只读查询与计数 |
| 原生哈希集合 | [23_NativeHashSet/NativeHashSetSample.cs](../../samples/EntJoySample/23_NativeHashSet/NativeHashSetSample.cs) | Collections 直接增删查；原生静态函数只读集合查询与计数 |
| 原生队列 | [24_NativeQueues/NativeQueuesSample.cs](../../samples/EntJoySample/24_NativeQueues/NativeQueuesSample.cs) | Collections FIFO/有界拒绝；原生静态函数只读状态与 TryPeek，不改变队列 |
| Required Components | [25_RequiredComponents/RequiredComponentsSample.cs](../../samples/EntJoySample/25_RequiredComponents/RequiredComponentsSample.cs) | `[RequireComponent]` 自动补齐依赖、保留显式值、运行时添加 |
| 多组件元组与异质 Query 批次 | [26_MultiComponentBatch/MultiComponentBatchSample.cs](../../samples/EntJoySample/26_MultiComponentBatch/MultiComponentBatchSample.cs) | 多组件 Get/Set/TryGet、缺列默认值、异质 Query 元组读取与多列写入、缺列投影 |

其他专题源码及其使用边界见 [EntJoySample 导航](../../samples/EntJoySample/README.md)。
