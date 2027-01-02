# NativeArray 索引安全检查：机制与并发契约

`NativeArray<T>` 和 `NativeList<T>` 的托管访问由 `SafetyHandleManager` 检查。使用边界见 [运行时契约](Runtime-Contracts-and-Known-Limitations.md#并行读写冲突检测)。

## 槽位与代次

- 每个句柄记录索引和代次。检查先找到索引对应的页，再确认槽位现役且代次匹配。
- 页宽由系统页大小和槽位大小推导。页按需分配，空闲索引通过槽内链表复用。代次达到上限后槽位退役。
- `Dispose()` 在同一同步边界内检查作业声明并领取释放权。容器副本同时释放时，只有持有释放权的一方归还内存。`TempAllocator` 按完整代次识别待回收分配。

## 作业声明

读写访问按作业执行上下文惰性登记。同一作业的分块共享上下文。声明保存完整句柄，作业结束时在完成信号发布前统一释放。已复用的槽位通过代次校验与旧声明隔离。

同一上下文反复访问同一容器可直接命中读写者记录。不同作业同时写同一容器会冲突。读取、释放和写入的调用顺序仍由作业依赖和 `Complete()` 保证，尤其是使用原生指针时。

## 借用列表缓冲区

`NativeList<T>.AsArray()` 带有缓冲区版本。列表移动缓冲区或释放后重新取得视图。Span 和原生指针由调用方在借用期间维护其生命周期。

可运行样例见 [CollectionsRuntimeExample.cs](../../samples/EntJoySample/04_NativeCollections/CollectionsRuntimeExample.cs)（CI 样例冒烟入口）；更完整的验证见 `tests/EntJoy.ECS.Tests`。
