# AutoSIMD 控制流示例

[AutoSimdControlFlowExample.cs](AutoSimdControlFlowExample.cs) 用三个 `IJobParallelFor` 展示 SIMD 提前退出与分支副作用：

| Job | 覆盖的语义 |
| --- | --- |
| `AutoSimdEarlyReturnJob` | varying 循环内按 lane 提前 `return`：返回的 index 保留此前写回并停止后续迭代，同组其他 lane 继续 |
| `AutoSimdMaskedBranchJob` | 多语句 `if/else` 各自写回并更新 `total`、`count`；偶数和奇数分支由互补 guard 掩码隔离 |
| `AutoSimdGeneralFallbackReturnJob` | 写回先读取标量 `sum`，随后 `sum += i` 触发 StraightLine 拒绝；通用生成器维护返回掩码并处理标量余数 |

源码含中文注释，输出使用中文逐项报告。本示例通过 `EntJoySampleEntry` 选择入口，托管侧按同样的 C# 控制流逐元素算出预期值；全部一致时退出码为 0，否则为 1。

## 输出

```text
[通过] varying 循环提前 return：0 处不一致
[通过] 多语句 if/else 分支副作用：0 处不一致
[通过] 标量累加器回退与提前 return：0 处不一致
通过：AutoSIMD 控制流示例与托管预期一致。
```

## 运行

从仓库根目录构建并运行：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1
dotnet bin/EntJoySample.dll
```

GridSearch 基准入口已停用，源码保留在 [TestGridSearch.cs](../05_Algorithms/GridSearch/TestGridSearch.cs) 的注释中。构建需要 CMake 与 Visual Studio C++ 工具链；原生构建要求及托管构建方式见 [EntJoySample](../README.md)。

[AutoSIMD 规则](../../../docs/public/Cpp-AutoSIMD-Translation.md) · [示例目录](../../../docs/public/EntJoySample-Examples.md)
