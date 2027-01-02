# 原生队列（参考）

[NativeQueuesSample.cs](NativeQueuesSample.cs) 是 `EntJoy.Collections.NativeQueue<T>` 与固定容量 `NativeRingQueue<T>` 的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行。

## 参考内容

- `NativeQueue<T>`：单线程可增长 FIFO，初始容量 2；入队 10、20、30 后扩容到 4，按顺序出队得到 10、20、30。
- `NativeRingQueue<T>`：固定容量 3 的有界 FIFO；入队 7、8、9 后已满。出队 7 后可入队 10，再次拒绝 11，剩余顺序为 8、9、10。
- `NativeQueuesSample.ReadNativeQueues` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeQueues(growable, ring, output)`，无需 Job/Schedule。两个队列入队后读取 Count/Capacity、TryPeek(out existingLocal)、IsEmpty 与 IsFull。
- 原生队列只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；`Count/Capacity/IsCreated/IsEmpty/NativeRingQueue.IsFull/TryPeek` 可用，`Enqueue/Dequeue/TryEnqueue/TryDequeue/Clear/Dispose/快照` 等操作报 NT047。宿主在静态调用完成后再执行出队和释放。
- 托管侧使用 `Allocator.Persistent`、安全句柄与 `Dispose`；独立复制和按逻辑 FIFO 顺序写出的快照是 Collections 生命周期 API。

可运行的容器/转译验证见 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 `tests/NativeTranspiler.Tests`；专项用法见 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md)。
