# 原生哈希集合（参考）

[NativeHashSetSample.cs](NativeHashSetSample.cs) 是 `EntJoy.Collections.NativeHashSet<int>` 的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行。

## 参考内容

- 初始集合加入 1、2、3，删除 1，再加入 4；留下 2、3、4。
- `NativeHashSetSample.ReadNativeHashSet` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeHashSet(original, output)`，无需 Job 结构或 `Schedule`。读取 `Count`、`Capacity`、`Contains(2)`、`Contains(5)`、`Contains(3)`；样例实际容量为 8，输出计数 3、命中 2/3、未命中 5。
- 原生只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；`Count/Capacity/Contains(item)` 可用，写操作报 NT045。宿主在静态调用完成前保持集合存活且不写入。

可运行的容器/转译验证见 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 `tests/NativeTranspiler.Tests`；专项用法见 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md)。
