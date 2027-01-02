# SoakGate

循环压力与句柄/内存守恒检查，用于生产准入前的短时稳定性门禁与长时间 soak 记录。

## 运行

```powershell
# 托管回退（输出目录没有 NativeDll.dll）
dotnet run -c Release --project tests/SoakGate/SoakGate.csproj -- --seconds 60 --max-growth-mb 128

# 原生后端：把与本次构建匹配的 NativeDll.dll 复制到输出目录后再运行
Copy-Item tools/NativeDllCore/build/Release/NativeDll.dll tests/SoakGate/bin/Release/net8.0/ -Force
dotnet tests/SoakGate/bin/Release/net8.0/SoakGate.dll --seconds 60 --max-growth-mb 128
```

- `--seconds N`：测量窗口秒数（默认 30；CI 的 `extended-stress` 跑 60 秒，生产资格可按 72 小时 = 259200 秒执行）。
- `--max-growth-mb N`：托管内存与进程私有字节的允许增长（默认 128 MiB）。

## 每轮做什么

1. 每轮创建并销毁独立的 `World`，创建实体与 `SoakPosition`/`SoakVelocity` 组件；
2. Query 批量写入、添加/移除 `SoakMarked` 触发结构变更；
3. `TakeSnapshot` 并在另一个 `World` 上 `Restore`；
4. 销毁实体并调度 `IJobParallelFor`（`NativeArray` + `Complete`）。
5. 每轮创建/释放 `NativeList`、`NativeHashMap`、`NativeQueue`、`NativeRingQueue`、`NativeReference`（`Persistent`），并触发扩容/删除/出队路径。

## 判据

- 原生后端：存活 `HandleState` 数不超过 warmup 基线 + 4（`JobRuntimeStatus.LiveNativeHandles`），且 `JobScheduler.Shutdown()` 后必须为 0；
- `PersistentAllocator.GetStats()` 的 `Foreign`、`Stale` 必须为 0；
- `PersistentAllocator` 的 `Allocs` 与 `Frees` 在测量结束时必须相等（本进程只做循环分配，差值即未释放的 Persistent 块）；`TrimPooledMemory()` 后 `PooledBytes` 应为 0；
- `ChunkMemoryPool.ReservedBytes` 在 `ChunkMemoryPool.Trim()` 后必须为 0（所有 ECS chunk slab 已归还 OS）；
- 托管 GC 堆与进程私有字节在测量窗口内的增长不超过 `--max-growth-mb`；
- 超时前完成并打印 `SOAK PASS` 与指标行（backend / cycles / handles / allocs / growth）。

> 任务完成后原生 HandleState 可能短暂比 warmup 基线多 1 个，随后在下一次调度或停机时归零；它不随轮次增长，因此门禁用固定容差而非逐轮要求 0。停机归零是硬判据。

## 生产资格记录

72 小时长稳属于发布前目标平台验收，不在 CI 自动门禁内。使用 `--report <path>` 写出 JSON 报告（result/reason、backend、elapsedSeconds、cycles、handleBaseline、liveNativeHandlesFinal/AfterShutdown、allocator 计数、pooledBytes、managed/private 增长）时，将命令、时间、平台与 `NativeDll.dll` 哈希一并归档；退出码非 0 视为阻断项。

```powershell
dotnet tests/SoakGate/bin/Release/net8.0/SoakGate.dll --seconds 259200 --max-growth-mb 128 --report artifacts/soak-72h.json
```
