# EntJoySample

[中文](README.md) · **English**

The default entry is `MultiComponentBatchSample` from example 26. Select an entry with `EntJoySampleEntry`; for example, add `-p:EntJoySampleEntry=EntJoySample.NativeHashMapSample.NativeHashMapSample` when building the NativeHashMap example. Examples 21–24 demonstrate both direct `EntJoy.Collections` usage and supported native read-only Jobs; native builds include the generated C++ kernels.

## Build and run

Run from the repository root. The project targets .NET 8 and requires a .NET SDK with Roslyn 4.14 or newer. Native builds also require CMake, the Visual Studio C++ toolchain, and `ispc` for the project's ISPC kernels.

```powershell
$env:CMAKE_BUILD_PARALLEL_LEVEL = '1'
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -o artifacts/entjoy-sample/native
dotnet artifacts/entjoy-sample/native/EntJoySample.dll
```

Use a separate output directory for a managed-only build.

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EnableNativeCompile=false -o artifacts/entjoy-sample/managed
dotnet artifacts/entjoy-sample/managed/EntJoySample.dll
```

The scheduling example prints a `Scheduler:` line with the scheduler and transpiled kernel availability. Both builds should produce the same example results.

## Browse the samples

| Directory | Covers |
| --- | --- |
| [01 JobSystem](01_JobSystem) · [02 ECS Jobs](02_IJobChunkECS) | Scheduling, access conflicts, profiling, chunk jobs and movement |
| [03 NativeTranspiler](03_NativeTranspiler) | C++, ISPC, and [AutoSIMD](03_NativeTranspiler/AutoSIMDTest/README.en.md) |
| [04 Collections](04_NativeCollections/CollectionsRuntimeExample.cs) | `NativeList.AsArray()` lifetime and scoped Temp memory |
| [05 GridSearch](05_Algorithms/GridSearch) · [06 HotField](06_HotFieldHandle) · [07 Random Access](07_EntityRandomAccess) | Spatial queries and random access |
| [08 ECS](08_ECS) | Change queries, deferred mutations, frame events, snapshots, enabled state and relationship cloning |
| [09 SIMD](09_SIMD/MathRuntimeExample.cs) | Length and normalization of large finite vectors |
| [10 Native Lookup](10_EntityNativeLookup/EntityLookupExample.cs) | `CreateNativeEntityLookup()`, `Locate[id]`, and `TryResolveValidated()` |
| [11 Enable Bitmap](11_EnableBitMapNative) | Enabled bitmaps and component writeback |
| [12 Hot Reload](12_HotReload) | Reference host and kernel for native module reloads |
| [13 AutoSIMD](13_AutoSimdChunkWriteback) | Component writeback |
| [15 Native Execution](15_NativeExecution/README.en.md) · [16 Relationship](16_Relationship/README.md) | References for native execution and relationship modeling |
| [17 Native job scheduling](17_NativeJobScheduling/README.md) | Run/Schedule, dependencies and managed fallback for `IJob`, `IJobFor`, `IJobParallelFor`, `IJobParallelForBatch`, `IJobChunk`, and `IJobEntity` |
| [18 Native text](18_NativeText/README.md) | `StringId`, display-side composition (`伤害 1234`), `FixedString64` |
| [19 Component lifecycle](19_ComponentLifecycle/README.md) | generated and registered Dispose / Copy / Snapshot through `[ECSComponentLifecycle]` |
| [20 AutoSIMD control flow](20_AutoSimdControlFlow/README.md) | Chinese-annotated source and output for early return in a varying loop, multi-statement masked branch effects, and general-generator fallback |
| [21 Native reference](21_NativeReference/README.md) | Direct Collections read/copy/snapshot; native scalar Job reads `.Value` only |
| [22 Native hash map](22_NativeHashMap/README.md) | Direct Collections CRUD/copy/snapshot; native scalar Job reads Count/Capacity/ContainsKey/TryGetValue |
| [23 Native hash set](23_NativeHashSet/README.md) | Direct Collections mutation/query/copy/snapshot; native scalar Job reads Count/Capacity/Contains |
| [24 Native queues](24_NativeQueues/README.md) | Collections FIFO growth and bounded rejection; native scalar Job reads status and TryPeek |
| [25 Required Components](25_RequiredComponents/README.md) | `[RequireComponent]` dependencies added with defaults while preserving explicit values |
| [26 Multi-component tuples and heterogeneous Query batches](26_MultiComponentBatch/README.md) | Multi-component Get/Set/TryGet, tuple input, heterogeneous Query read/write and missing-column projection |

See the [example index](../../docs/public/EntJoySample-Examples.md) for runnable entry points and source files. Other directories contain reference or benchmark source.

[Native Jobs guide](../../docs/public/Native-Jobs-Guide.md) · [Runtime contracts](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [Transpiler diagnostics](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
