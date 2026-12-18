# EntJoySample

[中文](README.md) · **English**

The scheduling example covering every native-supported job shape is enabled by default. To switch examples, comment out the current `Main`, uncomment the target example's `Main`, and rebuild. Each example verifies its own result.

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
| [05 GridSearch](05_Algorithms/GridSearch) · [06 HotField](06_HotFieldHandle) · [08 Random Access](08_EntityRandomAccess) | Spatial queries and random access |
| [09 ECS](09_ECS) | Change queries, deferred mutations, frame events, snapshots, enabled state and relationship cloning |
| [10 SIMD](10_SIMD/MathRuntimeExample.cs) | Length and normalization of large finite vectors |
| [12 Native Lookup](12_EntityNativeLookup/EntityLookupExample.cs) | `CreateNativeEntityLookup()`, `Locate[id]`, and `TryResolveValidated()` |
| [13 Enable Bitmap](13_EnableBitMapNative) · [14 AutoSIMD](14_AutoSimdChunkWriteback) | Enabled bitmaps and component writeback |
| [13 Hot Reload](13_HotReload) | Reference host and kernel for native module reloads |
| [16 Native Execution](16_NativeExecution/README.en.md) · [17 Relationship](17_Relationship/README.md) | References for native execution and relationship modeling |
| [18 Native job scheduling](18_NativeJobScheduling/README.md) | Run/Schedule, dependencies and managed fallback for `IJob`, `IJobFor`, `IJobParallelFor`, `IJobParallelForBatch`, `IJobChunk`, and `IJobEntity` |
| [19 Native text](19_NativeText/README.md) | `StringId`, display-side formatting (`伤害 1,234`), `FixedString`, snapshots |
| [20 Component lifecycle](20_ComponentLifecycle/README.md) | generated and registered Dispose / Copy / Snapshot through `[ECSComponentLifecycle]` |
| [21 Text diagnostics](21_TextDiagnostics/README.md) | text resolution in debug JSON and `DumpEntity`, plus allocation-free query traversal |

See the [example index](../../docs/public/EntJoySample-Examples.md) for runnable entry points and source files. Other directories contain reference or benchmark source.

[Native Jobs guide](../../docs/public/Native-Jobs-Guide.md) · [Runtime contracts](../../docs/public/Runtime-Contracts-and-Known-Limitations.md) · [Transpiler diagnostics](../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
