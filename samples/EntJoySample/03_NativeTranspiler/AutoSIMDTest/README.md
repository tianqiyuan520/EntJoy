# AutoSIMD

**中文** · [English](README.en.md)

比较 C#、标量 C++、AutoSIMD 与 ISPC。包含算术、数学函数、归约、分支、Gather、移动、压力与边界八组案例，以及 Entity / Chunk 验证。

本目录的样例源码当前整体为注释状态，不参与 `EntJoySample` 构建；可执行的 AutoSIMD / ISPC 对照在 `tools/NativeTranspilerFixture` 中。

## 运行

本目录保留基准源码。执行当前标量 C++、AutoSIMD 和 ISPC 的数值与实体写回对照时，从仓库根目录运行：

```powershell
dotnet run --project tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Release -p:FixtureIspc=true
```

ISPC 验收需要 PATH 上的 `ispc` 和相应目标 CPU 指令集。仓库构建要求见 [EntJoySample](../../README.md#构建与运行)。

## 注意事项

- AutoSIMD 的属性组合与 Job 形态受生成器校验，向量化请求不保证生成 SIMD；以诊断和机器码为准。
- [gen_llvm_ir.bat](gen_llvm_ir.bat) 用于生成前五组 ISPC 的文本 IR，运行前将脚本内 ISPC 路径改为本机位置。

[C++ / AutoSIMD 规则](../../../../docs/public/Cpp-AutoSIMD-Translation.md) · [ISPC 规则](../../../../docs/public/ISPC-Translation.md) · [诊断](../../../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md)
