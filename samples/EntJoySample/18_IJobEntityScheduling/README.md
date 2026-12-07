# IJobEntity 调度

[IJobEntitySchedulingSample.cs](IJobEntitySchedulingSample.cs) 是样例工程的默认入口。按 [构建步骤](../README.md#构建与运行) 运行。

`JobScheduler.Initialize(new JobConfig { Workers = 2 })` 配置两名工作线程。两次 `SchedShiftJob.Schedule` 处理同一组件列，第二次显式依赖第一次。完成两个句柄后读取结果，并通过 `WithChanged<SchedPosition>()` 检查本帧的列写入。

生成内核可用时使用原生实现，否则调用同一份 `Execute` 的托管适配器。预期结果为 `IJobEntity: Value=3, changed rows=1`。输出首行分别显示调度器后端和生成内核可用状态。
