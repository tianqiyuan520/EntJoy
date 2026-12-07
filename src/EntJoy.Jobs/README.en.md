# EntJoy.Jobs

[中文](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.Jobs/README.md) · **English**

Independent JobSystem with Managed/native schedulers, JobHandle dependencies, and C# → C++/ISPC transpilation and build tools.

## Install

```powershell
dotnet add package EntJoy.Jobs
```

Target `net8.0` and enable `AllowUnsafeBlocks`. Array jobs need no ECS reference. ECS applications can install EntJoy.ECS instead.

Build with a .NET SDK that includes Roslyn 4.14 or newer. The project can target `net8.0`.

## Jobs and execution

| Interface | Purpose |
| --- | --- |
| `IJob` | One task |
| `IJobFor` | Indexed loop inside one task |
| `IJobParallelFor` | Parallel independent indices |
| `IJobParallelForBatch` | Contiguous batches |

Use `JobScheduler.Initialize(JobConfig)` before the first submission to configure workers and native options. Submit with `Schedule`, express dependencies with `JobHandle`, and wait with `Complete()`. After completing work and releasing resources, call `JobScheduler.Shutdown()`.

Ordinary C# jobs can run on either scheduler. A `[NativeTranspile]` binding uses the generated native kernel when available and otherwise uses its generated managed adapter. Job structs are copied by value. Callers ensure thread safety for managed references. Call `NativeJobScheduler.Report()` for native diagnostics.

## Native toolchain

The package includes win-x64 `NativeDll.dll`, link assets, analyzers, and MSBuild integration. Ordinary C# jobs need no local compiler. `[NativeTranspile]` needs CMake and MSVC or ClangCL; ISPC also requires Intel ISPC. Deploy generated `NativeTranspiled.dll` alongside `NativeDll.dll`.

All four packages share a version. [Releases](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#releases-and-installation) · [Example](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#job-example) · [Transpilation guide](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Native-Jobs-Guide.md) · [Runtime contracts](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md) (guides in Chinese)
