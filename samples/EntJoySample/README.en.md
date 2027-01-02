# EntJoySample

[中文](README.md) · **English**

The default entry is `MultiComponentBatchSample` from example 26. Select an entry with `EntJoySampleEntry`; for example, add `-p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample` when building the native text example.

## Currently runnable entries

| Status | Directory | Entry (`-p:EntJoySampleEntry=...`) | Contents |
| --- | --- | --- | --- |
| Runnable (default) | [26_MultiComponentBatch](26_MultiComponentBatch/README.md) | `EntJoySample.MultiComponentBatch.MultiComponentBatchSample` | Multi-component tuples and heterogeneous query batches |
| Runnable | [04_NativeCollections](04_NativeCollections/CollectionsRuntimeExample.cs) | `EntJoySample.Collections.CollectionsRuntimeExample` | `NativeList.AsArray()` view invalidation and Temp scope |
| Runnable | [18_NativeText](18_NativeText/README.md) | `EntJoySample.NativeText.NativeTextSample` | String table and `FixedString64` |
| Runnable | [19_ComponentLifecycle](19_ComponentLifecycle/README.md) | `EntJoySample.ComponentLifecycle.ComponentLifecycleSample` | `[ECSComponentLifecycle]` generated Dispose/Copy/Snapshot |
| Runnable | [25_RequiredComponents](25_RequiredComponents/README.md) | `EntJoySample.RequiredComponentsSample.RequiredComponentsSample` | `[RequireComponent]` auto-fill |

These entries only use the managed ECS and build/run with `-p:EnableNativeCompile=false`. The CI `framework-test` job builds and runs each of them.

All other numbered directories (`01`–`03`, `05`–`17`, `20`–`24`) currently contain fully commented-out C# source. They are not part of the `EntJoySample` build and do not run in CI; they are kept only as API/behavior reference, and some of them depend on native translation or older toolchains. Use the long-lived regression entries under `tools/` (such as [NativeTranspilerFixture](../../tools/NativeTranspilerFixture)) to verify translation/native paths; do not follow the historical commands in those directories' READMEs.

## Build and run

Run from the repository root. The project targets .NET 8; the build SDK is pinned to .NET 9 by the repository-root `global.json` (the analyzer package still references Roslyn 4.14).

```powershell
# Default entry (26)
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -o artifacts/entjoy-sample/tuple-batch
dotnet artifacts/entjoy-sample/tuple-batch/EntJoySample.dll

# Select another runnable entry (example: 18, native text)
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample -o artifacts/entjoy-sample/native-text
dotnet artifacts/entjoy-sample/native-text/EntJoySample.dll
```

Run the build-and-run smoke for all five entries with `./samples/EntJoySample/check-sample.ps1 -Configuration Release` (CI runs the same script on the Release legs).

## Navigation

| Directory | Status | Contents |
| --- | --- | --- |
| [01 JobSystem](01_JobSystem) | Reference (not compiled) | Scheduling overhead, read/write conflicts, profiler |
| [02 ECS Job](02_IJobChunkECS) | Reference (not compiled) | Chunk jobs and movement comparison |
| [03 NativeTranspiler](03_NativeTranspiler) | Reference (not compiled) | C++, ISPC, [AutoSIMD](03_NativeTranspiler/AutoSIMDTest/README.md) |
| [04 Collections](04_NativeCollections/CollectionsRuntimeExample.cs) | **Runnable** | `NativeList.AsArray()` lifetime and scoped Temp containers |
| [05 GridSearch](05_Algorithms/GridSearch) | Reference (not compiled) | Closest point and range queries |
| [06 HotField](06_HotFieldHandle) · [07 Random Access](07_EntityRandomAccess) | Reference (not compiled) | SoA and random access |
| [08 ECS](08_ECS) | Reference (not compiled) | `ChangedSince`, deferred structural changes, frame events, snapshot hooks, shared values, enabled bits, relationship clone |
| [09 SIMD](09_SIMD/MathRuntimeExample.cs) | Reference (not compiled) | Length and normalization of large finite vectors |
| [10 Native Lookup](10_EntityNativeLookup/EntityLookupExample.cs) | Reference (not compiled) | `CreateNativeEntityLookup()`, `Locate[id]`, `TryResolveValidated()` |
| [11 Enable Bitmap](11_EnableBitMapNative) | Reference (not compiled) | Enabled bitmap and column writeback |
| [12 Hot Reload](12_HotReload) | Reference (not compiled) | Native module hot-reload host and kernel source |
| [13 AutoSIMD](13_AutoSimdChunkWriteback) | Reference (not compiled) | Column writeback |
| [15 Native Execution](15_NativeExecution/README.md) · [16 Relationship](16_Relationship/README.md) | Reference (not compiled) | Native execution and relationship modeling reference |
| [17 Native Job Scheduling](17_NativeJobScheduling/README.md) | Reference (not compiled) | API reference for `IJob`, `IJobFor`, `IJobParallelFor`, `IJobParallelForBatch`, `IJobChunk`, `IJobEntity` |
| [18 Native Text](18_NativeText/README.md) | **Runnable** | `StringId`, display concatenation, `FixedString64` |
| [19 Component Lifecycle](19_ComponentLifecycle/README.md) | **Runnable** | `[ECSComponentLifecycle]` generated Dispose/Copy/Snapshot |
| [20 AutoSIMD Control Flow](20_AutoSimdControlFlow/README.md) | Reference (not compiled) | AutoSIMD control-flow sample source (commented out) |
| [21 Native Reference](21_NativeReference/README.md) | Reference (not compiled) | `NativeReference` and read-only native static function reference |
| [22 Native HashMap](22_NativeHashMap/README.md) | Reference (not compiled) | `NativeHashMap` and read-only native static function reference |
| [23 Native HashSet](23_NativeHashSet/README.md) | Reference (not compiled) | `NativeHashSet` and read-only native static function reference |
| [24 Native Queues](24_NativeQueues/README.md) | Reference (not compiled) | `NativeQueue`/`NativeRingQueue` and read-only native static function reference |
| [25 Required Components](25_RequiredComponents/README.md) | **Runnable** | `[RequireComponent]` dependency declaration and default fill |
| [26 Multi-Component Batch](26_MultiComponentBatch/README.md) | **Runnable (default)** | Multi-component Get/Set/TryGet, tuple input, heterogeneous query read/write, missing-column projection |

See [Sample directory](../../docs/public/EntJoySample-Examples.md) for the mapping of scenarios to source. Only the rows marked "Runnable" above are built and run.

[Guide](../../docs/public/Native-Jobs-Guide.md) · [Runtime contracts](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [Translation boundaries](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
