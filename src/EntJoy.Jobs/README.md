# EntJoy.Jobs

**中文** · [English](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.Jobs/README.en.md)

独立 JobSystem，提供托管 / 原生调度器、JobHandle 依赖，以及 C# → C++ / ISPC 的转译与构建工具。

## 安装

```powershell
dotnet add package EntJoy.Jobs
```

目标框架 `net8.0`，启用 `AllowUnsafeBlocks`。只写数组 Job 时无需引用 ECS；使用 ECS 时安装 EntJoy.ECS 即可。

分析器与源生成器基于 Roslyn 4.14。构建时使用包含 Roslyn 4.14 或更高版本的 .NET SDK，项目目标框架可为 `net8.0`。

## 任务与执行

| 接口 | 用途 |
| --- | --- |
| `IJob` | 单个任务 |
| `IJobFor` | 单任务内的索引循环 |
| `IJobParallelFor` | 并行处理独立索引 |
| `IJobParallelForBatch` | 按连续批次处理 |

首次提交前可调用 `JobScheduler.Initialize(JobConfig)` 配置线程数和原生设置。用 `Schedule` 提交，`JobHandle` 表达依赖，`Complete()` 等待。完成作业并释放资源后调用 `JobScheduler.Shutdown()`。

普通 C# Job 可由原生或托管调度器执行。生成内核可用时 `[NativeTranspile]` 绑定使用该内核，否则由生成的托管适配器执行同一作业。Job 结构按值复制，托管引用的线程安全由调用方保证。通过 `NativeJobScheduler.Report()` 按需输出原生诊断。

## 原生工具链

包内提供 win-x64 的 `NativeDll.dll`、链接套件、分析器与 MSBuild 接线。普通 C# Job 无需本地编译工具；`[NativeTranspile]` 需要 CMake + MSVC 或 ClangCL，ISPC 后端还需 Intel ISPC。生成的 `NativeTranspiled.dll` 与 `NativeDll.dll` 需一同部署。

四个包版本同步。[发布与安装](https://github.com/tianqiyuan520/EntJoy#发布与安装) · [Job 示例](https://github.com/tianqiyuan520/EntJoy#job-示例) · [转译指南](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Native-Jobs-Guide.md) · [运行时契约](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md)
