# EntJoy.Collections

**中文** · [English](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.Collections/README.en.md)

原生容器、内存分配、生命周期钩子与 Job 并发访问检查。依赖 EntJoy.Mathematics，不依赖 EntJoy.ECS。

## 安装

```powershell
dotnet add package EntJoy.Collections
```

目标框架 `net8.0`，启用 `AllowUnsafeBlocks`；本模块无需 C++ 工具链。使用 ECS 或 Jobs 时由依赖自动安装。

## 内容与约定

- `NativeArray<T>`：连续数组；`NativeList<T>`：可增长列表；`UnsafeList<T>`：无安全检查的列表。
- `NativeReference<T>`：拥有单个 unmanaged 值的单元素存储。`Value` 单线程读写，`Length`、`GetUnsafePtr()` 供视图与原生互操作；`OnCopy` 分配独立值，快照只保存逻辑值。
- `NativeHashMap<K,V>`：键值均须 unmanaged，按原始字节哈希和比较；键相等是**按位**的：`-0.0` 与 `+0.0`、不同 NaN payload、padding 不同的键都不相等（Debug 构建对含浮点字段的键给一次提示）；支持 `TryAdd` / `TryGetValue` / `ContainsKey` / `TrySetValue` / `Remove` / `Clear` / `Count` / `Capacity`。复制经 `OnCopy` 独立重建（恒 `Persistent`）；快照按键字节排序，填充字节须稳定。
- `NativeHashSet<T>`：复用 `NativeHashMap<T,byte>` 的开放寻址、墓碑、扩容与生命周期；按位键语义与哈希表一致；支持 `Add` / `Contains` / `Remove` / `Clear` / `Count` / `Capacity`。
- `NativeQueue<T>`：单线程可增长 FIFO；`NativeRingQueue<T>`：固定容量有界 FIFO，支持一个生产者线程与一个消费者线程。分别提供 `Enqueue` / `TryDequeue` / `Dequeue` / `TryPeek` / `Peek`，环形队列还提供 `TryEnqueue` 与 `IsFull`。`Clear`、快照、复制与释放要求队列静止；安全构建下环形队列的 SPSC 调用按线程断言单生产者/单消费者，管理操作与 SPSC 调用通过同一原子状态字互斥：正在使用中的队列拒绝管理操作，管理操作执行期间也拒绝 SPSC 调用。
- 上述五个带资源容器只实现 `IDisposable`，并提供公开 `OnCopy`、`WriteSnapshot`、`ReadSnapshot`。这些是 Collections 生命周期 API：`OnCopy` 恒以 `Persistent` 重建独立存储（与源分配器无关，Temp 宿主的拷贝在帧末后仍存活）；快照只写逻辑状态，恢复重新申请存储；解码前按剩余载荷与 `NativeSnapshotLimits.MaxAllocationBytes`（默认 256 MiB）校验长度，格式或分配失败时保留目标。它们不实现 ECS 组件接口；ECS 的 `[ECSComponentLifecycle]` 按这些公开钩子识别资源字段。
- `Allocator`、`UnsafeUtility` 与分配器管理原生内存；`PersistentAllocator` 提供 `AllocTracked`/`FreeTracked` 代次凭据、`PoolBudgetBytes` 池预算、`TrimPooledMemory()` 与原子预留保证的每类池化块数硬上限。`SharedBlob<T>` 的 `Value` 在锁内拷贝，`GetUnsafePtr()` 借出指针，`Retain()`/`Clone()` 为副本增加独立释放凭据。完成访问容器的作业后调用 `Dispose()`。
- `NativeList<T>` 支持 `Add` / `Insert` / `RemoveAt` / `RemoveAtSwapBack` / `Clear` / `Resize` / `EnsureCapacity` / `TrimExcess` 与索引读写，只接受 `Persistent`。`Clone()` / `OnCopy` 创建独立缓冲区；`WriteSnapshot` / `ReadSnapshot` 按逻辑长度保存原始元素字节，填充字节须稳定。`AsArray()` 借用当前缓冲区，扩容移动缓冲区或列表释放后须重新获取视图。`Length` / `Capacity` 参与作业冲突检查；`GetListData()` / `GetUnsafePtr()` 是调度绑定用的裸访问豁免（不检查冲突），宿主解引用前须先完成相关作业。
- 安全句柄按页分配并按代次验证。作业间用依赖安排读写顺序，同一作业内各并行分块的作业范围由调用方保证。`NativeRingQueue` 的 SPSC 方法不登记作业读写声明（改为线程角色断言）；`NativeArray.Borrow(Read)` 的切片/重解释保持只读。共享 Blob 的副本需独立释放时使用 `Clone()` 或 `Retain()`；外部指针的生命周期由其拥有者负责。

源码按职责位于 `Containers/`（数组、列表、映射、引用、队列、共享 Blob 与快照编解码）、`Allocation/`（分配器、块池、对齐与原生内存工具）和 `Safety/`（安全句柄、泄漏哨兵与 Job 并发检查信息）。目录只表达维护归属，公共类型仍在 `EntJoy.Collections` 命名空间。

## 样例

- [NativeReference 样例](../../samples/EntJoySample/21_NativeReference/README.md)
- [NativeHashMap 样例](../../samples/EntJoySample/22_NativeHashMap/README.md)
- [NativeHashSet 样例](../../samples/EntJoySample/23_NativeHashSet/README.md)
- [NativeQueue / NativeRingQueue 样例](../../samples/EntJoySample/24_NativeQueues/README.md)
- [NativeList 与分配作用域](../../samples/EntJoySample/04_NativeCollections/CollectionsRuntimeExample.cs)

四个包版本同步，当前发布目标为 win-x64。[发布与安装](https://github.com/tianqiyuan520/EntJoy#发布与安装) · [安全检查契约](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md)
