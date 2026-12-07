# NativeArray 索引安全检查：机制与并发契约

`NativeArray<T>` / `NativeList<T>` 的索引器与 Span 转换都经过 `SafetyHandleManager`（`src/EntJoy.Collections/AtomicSafetyHandle.cs`）。本页写清检查做什么、声明表有多大、声明在哪个点释放，以及调用方必须遵守的顺序。面向使用方的并发保证见 `Runtime-Contracts-and-Known-Limitations.md` 的「并行读写冲突检测」一节。

## 一、检查点

- 读：`CheckReadAndThrow`。先校验句柄活跃且代际匹配（不匹配抛 `ObjectDisposedException`，`default` 句柄另给"未创建"提示），再按访问者分两路（见第二节）。
- 写：`CheckWriteAndThrow`。只读句柄先抛；随后走一次读检查，再登记写者。
- 释放：`CheckDeallocateAndThrow`。容器仍被活动 Job 持有（有写者或读者计数非零）时拒绝 `Dispose()`；读者计数残留（没有任何 ctx 的声明槽还持有该 index）会被就地清零后放行，否则容器永久无法释放。
- 转换：`AsSpan()` 按**写**登记（Span 可写），`AsReadOnlySpan()` 按**读**登记；`implicit operator Span<T>` / `implicit operator ReadOnlySpan<T>` 分别转调这两个方法，因此同样登记。

## 二、两路访问

Job 内（`JobIdentity.CurrentContext != 0`）：

- 读先走快路径：`_readMark[index]` 打包 (epoch, ctx)，命中即返回；未命中才 `RegisterRead`。
- 读者按 (ctx, 容器) 幂等计数，同一 Job 对同一容器至多 +1，保证与释放侧配平。

主线程（ctx == 0）：容器被任何 Job 持写或持读都抛异常，提示先 `Complete()`。

## 三、声明表容量

定长，初始化期一次性分配，登记路径不分配：

- `MaxCtxSlots = 256`：同时存活的 Job 上下文数。耗尽抛 `"Out of parallel job declaration slots."`。
- `MaxCtxDecls = 64`：单个上下文登记过的容器数，读、写各一张表、各自上限 64。超限抛 `"A parallel job touched too many NativeContainers."`。
- `MaxHandles = 1024 × 1024`：安全句柄槽位上限，耗尽抛 `"Out of safety handles"`。

## 四、释放点与顺序（必须）

**写声明与读声明都在 Job 完整结束点一次性释放，不得按 tile 释放。** 同一 Job 的所有 tile 共享一个 ctx；tile 级释放会让仍在运行的 tile 把声明登记进随后被回收的槽位，`_writerCtx` 残留 → 主线程此后的访问被永久拦截。Native 侧在 `NativeJobCore.Cleanup`，Managed 侧在 `ManagedJobHandle.Signal`。

发布顺序：`Signal` 先释放写/读声明，再置 `_declReleased`，最后 `_done.Set()`；`IsCompleted` 要求 `Remaining == 0 && _declReleased == 1`。`Remaining` 归零早于声明释放，只看计数会让主线程在「计数已归零、声明未释放」的窗口里通过 `Complete()`。

ctx 必须每次调度唯一：Native 侧来自 16 字节对齐的上下文池，Managed 侧为 `2^40 + 递增计数`（低 32 位在 `_readMark` 的打包下仍唯一）。ctx 复用会让幂等写登记与读标记快路径跨 Job 串味。

`ReleaseReadsForContext` 用原子自增推进 `_readMarkEpoch`，令全部读标记失效：ctx 来自会被复用的池，不失效会让后续 Job 误判"已登记"而不计数，削弱主线程保护；读-改-写会让并发结束的 Job 写回过时 epoch。

## 五、快路径的语义

`_readMark` 只省"重复登记"，不能漏"新登记"：epoch 在任何 Job 结束时全局失效，因此命中标记必然仍处于登记它的那个 Job 生命周期内。句柄代际不参与该标记，但容器 index 复用时 `Allocate` 必递增 version，索引器先校验代际，陈旧句柄在此之前就被挡下。

## 六、豁免句柄

`ExemptWriteTracking` 标记的句柄（ECS chunk view、`NativeArray.CreateView`）不登记持有者，Job 与主线程都可访问。`Allocate` 与索引复用路径会清掉该标志，避免回收后的槽位被新容器继承豁免。

`NativeArray.FromExternalPtr` 用 index=-1 的无效句柄，索引器不可用（抛 `"Invalid handle index."`），只能走 `GetUnsafePtr()`。

## 七、调用方建议

- 热循环里逐元素索引的 Job 在循环外取一次 Span：`AsSpan()` 或 `AsReadOnlySpan()`。一次检查，循环内零检查。只读用途必须用 `AsReadOnlySpan()`——`AsSpan()` 按写登记，两个只读方持有同一容器会互相报冲突。
- `IJobEntity` 生成的代码用 `GetComponentDataSpan`；`ArchetypeChunk.GetComponentDataNativeArray` 走豁免句柄。
- 主线程写容器前先 `Complete()`；容器仍被 Job 持有时 `Dispose()` 会被拒绝。

## 八、回归护栏

- `ParallelReadWriteContainmentTests`：主线程读/写与 Job 交错、Span 读的拦截。用例用显式握手把 Job 钉在拦截窗口内（Job 完成首次访问后置位并驻留），不以多次重试赌时序。
- `MultiTileWriteJob_AfterComplete_MainThreadNotBlocked`：多 tile 写 Job 完成后主线程可访问。
- `RepeatedParallelReadJobs_NoReaderCountLeak`：读者计数不泄漏。
