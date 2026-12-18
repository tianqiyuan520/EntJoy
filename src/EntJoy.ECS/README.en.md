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
- `World.TakeSnapshot()` and `Restore()` preserve entities, blittable shared values, enabled state, relationships and the world string table. Components that own resources implement `IComponentSnapshot<T>`; source-generated hooks register automatically, and manual hooks can use `RegisterSnapshot<T>()`.
- Text: `World.Strings.Intern("IronGuard")` returns a 4-byte `StringId`, and `Resolve()` returns the text. Jobs compare `StringId` as an integer. `FixedString64` / `FixedString128` store UTF-8 inline text: overflow makes `TrySet()` return false without truncation, while `From()` throws. See the [native text sample](../../samples/EntJoySample/19_NativeText/README.md).
- Optional `[ECSComponentLifecycle]` generates and registers Dispose / Copy / Snapshot for a partial component. Resource fields must implement `IDisposable`, `ICopyable<T>` and `IComponentSnapshot<T>`. See the runtime contract for supported custom resource fields and limits.
- Ordinary C# usage needs no local native compiler. Transpilation needs CMake and MSVC or ClangCL; ISPC also requires Intel ISPC.
- Native assets currently target win-x64. All four packages share a version; see [releases and installation](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#releases-and-installation).

[Example](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#ecs-example) · [Samples](https://github.com/tianqiyuan520/EntJoy/tree/main/samples/EntJoySample/09_ECS) · [Runtime contracts](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md) (Chinese)
