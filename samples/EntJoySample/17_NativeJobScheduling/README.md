# Native Job 调度

[NativeJobSchedulingSample.cs](NativeJobSchedulingSample.cs) 通过 `EntJoySampleEntry` 选择入口后按 [构建步骤](../README.md#构建与运行) 运行。

示例覆盖所有支持原生转译的 Job 接口，每种接口都同时执行 `Run` 和 `Schedule`：

| Job 接口 | 调度入口 | 核对内容 |
| --- | --- | --- |
| `IJob` | `Run()` / `Schedule()` | 无 index 的单次执行 |
| `IJobFor` | `Run(length)` / `Schedule(length)` | 串行逐 index 执行 |
| `IJobParallelFor` | `Run(length)` / `Schedule(length, innerBatchCount)` | 每个 index 一份工作 |
| `IJobParallelForBatch` | `Run(length)` / `Schedule(length, innerBatchCount)` | `Execute(startIndex, count)` 的批次切分 |
| `IJobChunk` | `Run(query, world)` / `Schedule(query, world)` | Chunk 组件 Span |
| `IJobEntity` | `Run(query, world)` / `Schedule(query, world, dependsOn)` | 显式依赖、列写回与变更查询 |

`JobScheduler.Initialize(new JobConfig { Workers = 2 })` 配置两名工作线程。`IJobEntity` 的两次调度写入同一组件列，第二次显式依赖第一次；`WithChanged<SchedPosition>()` 只返回一行。

生成内核可用时使用原生实现，否则调用同一份 `Execute` 的托管适配器。首行输出调度器后端和生成内核可用状态；托管构建的首行为 `Scheduler: managed; transpiled jobs: False`，其余行相同。原生路径的预期输出：

```text
Scheduler: native; transpiled jobs: True
IJob: Run=7, Schedule=11
IJobFor: Run=46, Schedule=86
IJobParallelFor: Run=12, Schedule=18
IJobParallelForBatch: Run=4, Schedule=8
IJobChunk: Run=1, Schedule=3
IJobEntity: Run=7, Schedule=18, changed rows=1
```
