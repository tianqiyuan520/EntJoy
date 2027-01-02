# Native Job 调度（参考）

[NativeJobSchedulingSample.cs](NativeJobSchedulingSample.cs) 是原生 Job 调度的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行；实际可运行的原生转译验证见 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md)。

下表保留各 Job 接口的调度入口与核对内容作为设计参考：

| Job 接口 | 调度入口 | 核对内容 |
| --- | --- | --- |
| `IJob` | `Run()` / `Schedule()` | 无 index 的单次执行 |
| `IJobFor` | `Run(length)` / `Schedule(length)` | 串行逐 index 执行 |
| `IJobParallelFor` | `Run(length)` / `Schedule(length, innerBatchCount)` | 每个 index 一份工作 |
| `IJobParallelForBatch` | `Run(length)` / `Schedule(length, innerBatchCount)` | `Execute(startIndex, count)` 的批次切分 |
| `IJobChunk` | `Run(query, world)` / `Schedule(query, world)` | Chunk 组件 Span |
| `IJobEntity` | `Run(query, world)` / `Schedule(query, world, dependsOn)` | 显式依赖、列写回与变更查询 |

接口与支持边界以 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md) 为准。
