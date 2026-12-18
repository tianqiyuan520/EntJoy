# EntJoySample 示例目录

默认入口是 `18_NativeJobScheduling/NativeJobSchedulingSample.cs`。切换示例时，注释当前 `Main`，取消注释目标源码中的 `Main`，然后重新构建。构建与运行命令见 [EntJoySample](../../samples/EntJoySample/README.md)。

| 场景 | 源码 | 核对内容 |
| --- | --- | --- |
| 作业调度 | [NativeJobSchedulingSample.cs](../../samples/EntJoySample/18_NativeJobScheduling/NativeJobSchedulingSample.cs) | 六种原生 Job 接口的 Run/Schedule、显式依赖、完成顺序、原生和托管回退、列变更 |
| ECS 查询与事件 | [QueryRuntimeExample.cs](../../samples/EntJoySample/09_ECS/Demos/Queries/QueryRuntimeExample.cs) | `WithChanged<T>()`、`ChangedSince()`、延迟结构变更、帧事件 |
| 快照与关系 | [SnapshotRuntimeExample.cs](../../samples/EntJoySample/09_ECS/Demos/World/SnapshotRuntimeExample.cs) | 逻辑载荷、共享值、启用位、关系复原、组克隆端点重映射 |
| 实体定位 | [EntityLookupExample.cs](../../samples/EntJoySample/12_EntityNativeLookup/EntityLookupExample.cs) | `TryGet()`、`Locate[id]`、组件指针和回收后的实体代次 |
| 原生容器 | [CollectionsRuntimeExample.cs](../../samples/EntJoySample/04_NativeCollections/CollectionsRuntimeExample.cs) | `NativeList.AsArray()` 的失效边界及 Temp 容器的作用域 |
| 数学 | [MathRuntimeExample.cs](../../samples/EntJoySample/10_SIMD/MathRuntimeExample.cs) | 大有限分量的长度和归一化 |

其他专题源码及其使用边界见 [EntJoySample 导航](../../samples/EntJoySample/README.md)。
