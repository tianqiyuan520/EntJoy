# 原生哈希表（参考）

[NativeHashMapSample.cs](NativeHashMapSample.cs) 是 `EntJoy.Collections.NativeHashMap<int,int>` 的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行。

## 参考内容

- 构造容量 4 的哈希表：`TryAdd(1,10)`、`TryAdd(2,20)`、`TrySetValue(2,25)`、`TryAdd(3,30)`、`Remove(1)`；随后留下键 2=25、3=30，容量增长到 8。
- `NativeHashMapSample.ReadNativeHashMap` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeHashMap(original, output)`，无需 Job 结构或 `Schedule`。读取 `Count`、`Capacity`、`TryGetValue`（out 变量预先声明）和 `ContainsKey`。
- 原生只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；调用完成后才可写入或释放。`TryAdd/TrySetValue/Remove/Clear` 等写操作报 NT043。

可运行的容器/转译验证见 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 `tests/NativeTranspiler.Tests`；专项用法见 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md)。
