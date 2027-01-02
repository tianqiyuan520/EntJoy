# EntJoy.Collections

[中文](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.Collections/README.md) · **English**

Native containers, allocation, lifecycle hooks, and Job access checks. Depends on EntJoy.Mathematics and does not reference EntJoy.ECS.

## Install

```powershell
dotnet add package EntJoy.Collections
```

Target `net8.0` and enable `AllowUnsafeBlocks`. No C++ toolchain is needed. ECS and Jobs install this dependency automatically.

## Contents and ownership

- `NativeArray<T>`: contiguous arrays; `NativeList<T>`: growable lists; `UnsafeList<T>`: unchecked lists.
- `NativeReference<T>` owns one unmanaged value. Read and write `Value` on one thread; `Length` and `GetUnsafePtr()` support views and native interop. `OnCopy` allocates independent storage and snapshots store only the logical value.
- `NativeHashMap<K,V>` requires unmanaged keys and values and hashes/compares raw bytes. Key equality is **bitwise**: `-0.0` and `+0.0`, different NaN payloads, and keys with different padding bytes are all unequal (Debug builds print one hint for keys containing floating-point fields). It provides `TryAdd`, `TryGetValue`, `ContainsKey`, `TrySetValue`, `Remove`, `Clear`, `Count`, and `Capacity`. `OnCopy` rebuilds independent storage (always `Persistent`); snapshots sort by key bytes and require stable padding bytes.
- `NativeHashSet<T>` reuses the open addressing, tombstones, growth, and lifecycle of `NativeHashMap<T,byte>` with the same bitwise key semantics. It provides `Add`, `Contains`, `Remove`, `Clear`, `Count`, and `Capacity`.
- `NativeQueue<T>` is a single-threaded growable FIFO. `NativeRingQueue<T>` is a bounded FIFO supporting one producer thread and one consumer thread. Both provide `Enqueue`, `TryDequeue`, `Dequeue`, `TryPeek`, and `Peek`; the ring queue also provides `TryEnqueue` and `IsFull`. `Clear`, snapshots, copies, and disposal require a quiescent queue. In safety builds the ring queue asserts a single producer/consumer thread per call; management calls and SPSC calls are mutually exclusive through one atomic state word, so management rejects an in-use queue and SPSC calls are rejected while a management call is running.
- The five resource-owning containers implement only `IDisposable` and expose `OnCopy`, `WriteSnapshot`, and `ReadSnapshot`. These Collections lifecycle APIs rebuild independent storage with `Persistent` on copy (independent of the source allocator, so Temp-hosted copies survive the frame reset) and on restore; snapshot decoding validates the header length against remaining payload bytes and `NativeSnapshotLimits.MaxAllocationBytes` (default 256 MiB) before allocating, and malformed input or allocation failure preserves the target. They do not implement ECS component interfaces; ECS `[ECSComponentLifecycle]` recognizes resource fields through these public hooks.
- `Allocator`, `UnsafeUtility`, and allocators manage native memory. `PersistentAllocator` provides generation-carrying `AllocTracked` / `FreeTracked`, the `PoolBudgetBytes` pool budget, `TrimPooledMemory()`, and a per-class pool cap enforced as a hard limit by atomic slot reservation. `SharedBlob<T>` returns `Value` by copy under lock, borrows a pointer via `GetUnsafePtr()`, and uses `Retain()` / `Clone()` for independent release quotas. Complete jobs before disposing their containers.
- `NativeList<T>` supports `Add`, `Insert`, `RemoveAt`, `RemoveAtSwapBack`, `Clear`, `Resize`, `EnsureCapacity`, `TrimExcess`, and indexed access with `Persistent` allocation only. `Clone()` / `OnCopy` create independent buffers. `WriteSnapshot` / `ReadSnapshot` preserve logical length using raw element bytes, so padding bytes must be stable. `AsArray()` borrows the current buffer; reacquire views after reallocation or disposal. `Length` / `Capacity` take part in job conflict checks; `GetListData()` / `GetUnsafePtr()` are raw scheduling-binding accessors exempt from those checks, so the host must complete relevant jobs before dereferencing.
- Safety handles use on-demand pages and generation checks. Order reads and writes with job dependencies; callers ensure parallel ranges within a job are safe. `NativeRingQueue` SPSC calls do not register job read/write declarations (they assert per-call thread roles instead); `NativeArray.Borrow(Read)` keeps read-only access through sub-views and reinterpretation. Use `Clone()` or `Retain()` when Blob copies need independent release. Owners of external pointers control their lifetime.

Source files are grouped as `Containers/` (arrays, lists, maps, reference, queues, shared blobs and snapshot codec), `Allocation/` (allocators, pools, alignment and native memory helpers), and `Safety/` (safety handles, leak sentinels and Job access metadata). Directories describe maintenance ownership; public types remain in the `EntJoy.Collections` namespace.

## Samples

- [NativeReference sample](../../samples/EntJoySample/21_NativeReference/README.md)
- [NativeHashMap sample](../../samples/EntJoySample/22_NativeHashMap/README.md)
- [NativeHashSet sample](../../samples/EntJoySample/23_NativeHashSet/README.md)
- [NativeQueue / NativeRingQueue sample](../../samples/EntJoySample/24_NativeQueues/README.md)
- [NativeList and allocation scopes](../../samples/EntJoySample/04_NativeCollections/CollectionsRuntimeExample.cs)

All four packages share a version; the current release target is win-x64. [Releases](https://github.com/tianqiyuan520/EntJoy/blob/main/README.en.md#releases-and-installation) · [Safety contracts](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md) (Chinese)
