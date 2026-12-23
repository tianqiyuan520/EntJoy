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
- Managed queries add `WithAdded<T>()` / `WithRemoved<T>()`, `WithDisabled<T>()`, and `QuerySelection.Single()` / `TrySingle(out Entity)`. `ChunkResult.ReadOnlyOptional<T>()` returns `OptionalSpan<T>`; random access uses `EntityManager.Has<T>`, `TryGet<T>`, `TryGetReadOnly<T>`, and `GetOptional<T>`. Added/Removed track structural events since the last `ClearAllChangedBitMasks()`; all three structural filters work with managed queries, `EntityQuery` counts/arrays, managed `IJobChunk.Schedule`/`Run`, native raw chunks and entity batches. Scheduling precomputes each chunk's complete entity bitmap on the host and workers/C++ read only that snapshot; structural native payloads are single-use, and `[NativeTranspile]` attribute jobs retain native exports while explicit `ScheduleManaged` remains available.
- `InternalMultiComponentTupleSourceGenerator` emits widths 2–16 while compiling the ECS library, while `ExternalMultiComponentTupleSourceGenerator` handles consumer call sites: `EntityManager.Get` returns a tuple, `Set` accepts separate parameters or a tuple value, and `TryGet` has separate `out` parameters or a tuple `out`. Above 16 components, the external generator emits internal extension methods for explicit `Get/Set/TryGet/SetComponents/ToComponentTupleArray` call sites; consumer extensions have no fixed width constant (only compiler generic-arity limits). Library-width Set prevalidates duplicates/shared/missing columns and shares one structural scope for ordinary observer-free writes; consumer widths above 16 compose public single-component `Set` calls sequentially and may leave a prefix on failure. TryGet returns default outs and false when dead or missing any component; shared components throw `NotSupportedException`. `EntityQuery.ToComponentTupleArray<T0..Tn>(Allocator)` returns an independent tuple snapshot of matched entities whose archetype has every requested distinct, non-shared, unmanaged column. `EntityQuery.SetComponents<T0..Tn>(ReadOnlySpan<(T0…Tn)>)` writes all requested columns for the matched-entity snapshot and returns its count; library overloads validate length, duplicates, shared types, and missing columns before writing, share one structural scope for ordinary observer-free writes, and fall back per entity for relations/observers where failure may leave a prefix. Consumer extensions above 16 compose public APIs sequentially. `EntityQuery.ToEntityArray(Allocator)` remains the fully filtered entity snapshot; homogeneous `AddComponents<T>(in T)`, `RemoveComponents<T>`, and `SetComponents<T>(ReadOnlySpan<T>)` retain their single-type batch semantics. `World.SpawnBatch<T>(values, additionalTypes)` / `EntityManager.SpawnBatch<T>` create entities and write ordinary T values while other components use defaults; the composed create and Set batches do not guarantee a single structural commit or rollback. Public span `AddComponents<T>(ReadOnlySpan<Entity>, in T)`, `RemoveComponents<T>`, and `SetComponents<T>` remain available.
- `IJobEntity` supports repeatable `[QueryAll]`, `[QueryAny]`, `[QueryNone]`, `[QueryChanged]`, `[QueryAdded]`, `[QueryRemoved]`, `[QueryEnabled]`, and `[QueryDisabled]` type attributes taking `params Type[]`. With at least one query attribute, the generator adds Execute component parameters to All and emits `Schedule(World, dependsOn)`, `ScheduleWithWorkerCap(workerCap, World, dependsOn)`, and `Run(World)` overloads without a `QueryBuilder`; explicit builder overloads remain. On `[NativeTranspile]` jobs, attribute overloads keep native exports (including Added/Removed/Disabled), while explicit `ScheduleManaged` still selects the managed adapter. Invalid types, empty required groups, or requiring and excluding the same type report EJ2025.
- Native jobs can read `CreateNativeEntityLookup().Locate[id]`. Managed callers can use `TryGet()` and check `Entity.Version`; use `CreateNativeLookup<T>(archetype)` for random component access. Reacquire borrowed views after structural changes.
- `World.TakeSnapshot()` and `Restore()` preserve entities, blittable shared values, enabled state, relationships and the world string table. Components that own resources implement `IComponentSnapshot<T>`; source-generated hooks register automatically, and manual hooks can use `RegisterSnapshot<T>()`.
- Text: `World.Strings.GetOrAdd("IronGuard")` returns a 4-byte `StringId`, and `Get()` returns the text. Jobs compare `StringId` as an integer. `FixedString64` / `FixedString128` store UTF-8 inline text: overflow makes `TrySet()` return false without truncation, while `From()` throws. See the [native text sample](../../samples/EntJoySample/18_NativeText/README.md).
- Optional `[ECSComponentLifecycle]` generates and registers Dispose, Copy, and Snapshot for a partial component. A resource field needs `IDisposable` and public instance hooks `OnCopy(in T)`, `ReadSnapshot(BinaryReader)`, and `WriteSnapshot(BinaryWriter)`; custom types may also implement `ICopyable<T>` and `IComponentSnapshot<T>`. Invalid markers, field shapes, or incomplete hooks are reported by `EJ2031`–`EJ2035`.
- `EntJoy.Collections` owns `NativeReference<T>`, `NativeHashMap<K,V>`, `NativeHashSet<T>`, `NativeQueue<T>`, and `NativeRingQueue<T>`. ECS recognizes their public copy/snapshot hooks for resource fields without a reverse dependency. See the [Collections README](../EntJoy.Collections/README.en.md) for APIs, snapshot semantics, and standalone samples.
- Required Components: `[RequireComponent(typeof(...))]` declares component dependencies. `NewEntity`, `CreateEntities`, `EntityBuilder.Spawn().With(...)`, runtime `AddComponent` / `AddComponentRaw` and ECB playback add missing dependencies recursively with zero defaults; explicit dependency values are preserved and existing dependencies are not duplicated. Removing a dependent component leaves its dependencies in place. Cycles, self-dependencies, shared or relation dependencies throw explicitly; dependency insertion is not transactional. See the [Required Components sample](../../samples/EntJoySample/25_RequiredComponents/README.md).
- Read-only Web Inspector: `WorldDebugServer` serves an embedded viewer at `GET /` and `GET /inspector`; `GET /world` returns the entity snapshot, `GET /schedule` returns scheduler layers, read/write components and explicit ordering captured by `Publish(world, systemRunner)`, and `GET /jobs` returns the job timeline sampled at the latest publish (name, relative start, duration, thread and kind). The page provides a read-only query console with component-signature counts, a layered system dependency graph, a job timeline, component field inspection, baseline snapshot comparison, manual refresh and optional two-second refresh. It uses no external assets and exposes no write routes. With `JobProfiler` enabled, managed-fallback IJob and IJobParallelFor execution descriptors are sampled too.
- Ordinary C# usage needs no local native compiler. Transpilation needs CMake and MSVC or ClangCL; ISPC also requires Intel ISPC.
- Native assets currently target win-x64. All four packages share a version; see [releases and installation](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#releases-and-installation).

## Multi-component tuples and heterogeneous Query batches

The ECS library directly generates multi-component overloads through 16 components; above 16, consumers generate extensions at explicit generic call sites. See the [multi-component tuple and heterogeneous Query batch guide](../../docs/public/MultiComponentTuples-and-QueryBatches.md) (Chinese) for semantics and generation boundaries, and [sample 26](../../samples/EntJoySample/26_MultiComponentBatch/README.md) for a runnable example.

```csharp
var (pos, vel, hp) = em.Get<Position, Velocity, Health>(entity);
em.Set<Position, Velocity>(entity, (new Position { X = 1 }, new Velocity { X = 2 }));
if (em.TryGet<Position, Velocity, Health>(entity, out var values)) { /* ... */ }

EntityQuery query = world.CreateEntityQuery(new QueryBuilder().WithAll<Position, Velocity, Health>());
using var rows = query.ToComponentTupleArray<Position, Velocity, Health>(Allocator.Temp);
int processed = query.SetComponents<Position, Velocity, Health>(new[]
{
    (new Position { X = 10 }, new Velocity { X = 3 }, new Health { Value = 80 }),
});
```

[Example](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#ecs-example) · [Samples](https://github.com/tianqiyuan520/EntJoy/tree/main/samples/EntJoySample/08_ECS) · [Runtime contracts](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md) (Chinese)
