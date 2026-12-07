# EntJoy.ECS

[中文](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.ECS/README.md) · **English**

Archetype/Chunk ECS with entities, components, queries, Systems, relationships, events, and ECS jobs.

## Install

```powershell
dotnet add package EntJoy.ECS
```

Target `net8.0` and enable `AllowUnsafeBlocks`. This package includes the ECS generator and depends on Jobs → Collections → Mathematics. ECS applications only need this package.

Build with a .NET SDK that includes Roslyn 4.14 or newer. The project can target `net8.0`.

## Usage notes

- `World` owns data lifetime. Complete jobs accessing affected data before structural changes.
- `IJobEntity` processes entities; `IJobChunk` accesses component columns. Scheduling extensions live in `EntJoy.ECS.JobSystem`.
- Use `WithChanged<T>()` for column writes in the current frame and `ChangedSince(int)` for chunks at or after a change generation. Use `World.BeginDeferred()` to record structural mutations and play them back after traversal.
- Native jobs can read `CreateNativeEntityLookup().Locate[id]`. Managed callers can use `TryGet()` and check `Entity.Version`; use `CreateNativeLookup<T>(archetype)` for random component access. Reacquire borrowed views after structural changes.
- `World.TakeSnapshot()` and `Restore()` preserve entities, blittable shared values, enabled state and relationships. Use `IComponentSnapshot<T>` and `RegisterSnapshot<T>()` to serialize a component's logical state.
- Ordinary C# usage needs no local native compiler. Transpilation needs CMake and MSVC or ClangCL; ISPC also requires Intel ISPC.
- Native assets currently target win-x64. All four packages share a version; see [releases and installation](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#releases-and-installation).

[Example](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#ecs-example) · [Samples](https://github.com/tianqiyuan520/EntJoy/tree/main/samples/EntJoySample/09_ECS) · [Runtime contracts](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md) (Chinese)
