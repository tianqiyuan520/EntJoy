# 单值原生引用（参考）

[NativeReferenceSample.cs](NativeReferenceSample.cs) 是 `EntJoy.Collections.NativeReference<int>` 的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行。

## 参考内容

- `Value` 读写由 `NativeReference<int>` 拥有的单元素存储承载，初始值为 10，加 5 后为 15，原生调用前改为 20。
- `NativeReferenceSample.ReadNativeReference` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeReference(original, output)`，无需 Job 结构或 Schedule。
- 该静态函数只读取 `.Value`，C++/ISPC 都使用只读路径；`AutoSIMD.Enabled` 保留 C++ 后端。`Dispose` 后 `IsCreated` 为 false。

可运行的容器/转译验证见 [NativeTranspilerFixture](../../../tools/NativeTranspilerFixture) 与 `tests/NativeTranspiler.Tests`；专项用法见 [Native Jobs 指南](../../../docs/public/Native-Jobs-Guide.md)。
