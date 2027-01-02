# AutoSIMD 控制流示例（参考）

[AutoSimdControlFlowExample.cs](AutoSimdControlFlowExample.cs) 用三个 `IJobParallelFor` 展示 SIMD 提前退出与分支副作用。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行；AutoSIMD 的可运行验收在 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 `tests/NativeTranspiler.Tests`。

| Job | 覆盖的语义 |
| --- | --- |
| `AutoSimdEarlyReturnJob` | varying 循环内按 lane 提前 `return`：返回的 index 保留此前写回并停止后续迭代，同组其他 lane 继续 |
| `AutoSimdMaskedBranchJob` | 多语句 `if/else` 各自写回并更新 `total`、`count`；偶数和奇数分支由互补 guard 掩码隔离 |
| `AutoSimdGeneralFallbackReturnJob` | 写回先读取标量 `sum`，随后 `sum += i` 触发 StraightLine 拒绝；通用生成器维护返回掩码并处理标量余数 |

AutoSIMD 规则见 [C++ / AutoSIMD 转译](../../../docs/public/Cpp-AutoSIMD-Translation.md)，示例状态见 [示例目录](../../../docs/public/EntJoySample-Examples.md)。
