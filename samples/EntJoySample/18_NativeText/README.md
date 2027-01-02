# 原生文本数据

[NativeTextSample.cs](NativeTextSample.cs) 是最小示例：不定义组件，直接使用 `World.Strings` 和 `FixedString64` 展示文本能力。按 [构建步骤](../README.md#构建与运行) 运行。

本示例通过 `-p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample` 选择入口；只需托管路径时追加 `-p:EnableNativeCompile=false`。

## 运行

从仓库根目录：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -p:EntJoySampleEntry=EntJoySample.NativeText.NativeTextSample -o artifacts/entjoy-sample/native-text
dotnet artifacts/entjoy-sample/native-text/EntJoySample.dll
```

## 演示内容

- `world.Strings.GetOrAdd("伤害")` 在 World 字符串表中保存文本身份并返回 `StringId`，`Get` 取回原文。
- 显示层用 C# 插值把原文和数值拼成 `伤害 1234`；不需要为这个示例创建组件或实体。
- 拼好的短文本用 `FixedString64.From` 保存；超出 64 字节时抛出异常，不会截断。`FixedString128` 用于更长但仍固定的 128 字节文本。

## 预期输出

```text
Display: 伤害 1234
FixedString64: 伤害 1234
```

Snapshot 字符串表恢复、Debug JSON、溢出边界等验证由 `tests/EntJoy.ECS.Tests/NativeTextTests.cs` 覆盖。生命周期 SourceGen 见 [19 组件生命周期](../19_ComponentLifecycle/README.md)。
