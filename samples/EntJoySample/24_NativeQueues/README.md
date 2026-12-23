# 原生队列

[NativeQueuesSample.cs](NativeQueuesSample.cs) 直接演示 `EntJoy.Collections.NativeQueue<T>` 与固定容量 `NativeRingQueue<T>` 的托管入队、出队、扩容、满队列拒绝，以及直接调用原生静态函数查询；不创建 ECS World/Entity。

## 运行

按 [构建与运行](../README.md#构建与运行) 构建时选择本入口：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EntJoySampleEntry=EntJoySample.NativeQueuesSample.NativeQueuesSample -o artifacts/entjoy-sample/native-queues
dotnet artifacts/entjoy-sample/native-queues/EntJoySample.dll
```

## 语义

- `NativeQueue<T>`：单线程可增长 FIFO，初始容量 2；入队 10、20、30 后扩容到 4，按顺序出队得到 10、20、30。
- `NativeRingQueue<T>`：固定容量 3 的有界 FIFO；入队 7、8、9 后已满。出队 7 后可入队 10，再次拒绝 11，剩余顺序为 8、9、10。
- `NativeQueuesSample.ReadNativeQueues` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeQueues(growable, ring, output)`，无需 Job/Schedule。两个队列入队后读取 Count/Capacity、TryPeek(out existingLocal)、IsEmpty 与 IsFull；输出确认队首 10 和 7、计数 3，且查询后仍能按 FIFO 出队。
- 原生队列只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；`Count/Capacity/IsCreated/IsEmpty/NativeRingQueue.IsFull/TryPeek` 可用，`Enqueue/Dequeue/TryEnqueue/TryDequeue/Clear/Dispose/快照` 等操作报 NT047。宿主在静态调用完成后再执行出队和释放。
- 托管侧使用 `Allocator.Persistent`、安全句柄与 `Dispose`；独立复制和按逻辑 FIFO 顺序写出的快照是 Collections 生命周期 API。

## 预期输出

```text
Native: queue=3/4 head=10 empty=False ring=3/3 head=7 empty=False full=True
Growable: first=10 count=2 capacity=4 remaining=20,30
Ring: rejected=True first=7 stillFull=True count=3 order=8,9,10
```
