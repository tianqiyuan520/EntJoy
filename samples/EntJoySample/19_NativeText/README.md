# 原生文本数据

[NativeTextSample.cs](NativeTextSample.cs) 是最小示例：ECS 中保存 `StringId` 和数值，显示时拼成 `伤害 1,234`；需要把拼好的短文本放进组件时使用 `FixedString64`。按 [构建步骤](../README.md#构建与运行) 运行。

默认入口仍是 `18_NativeJobScheduling`。启用本示例时注释它的 `Main`，再取消 [NativeTextSample.cs](NativeTextSample.cs) 中 `Main` 行的注释，然后重新构建。只需托管路径时在构建命令追加 `-p:EnableNativeCompile=false`。

## 演示内容

- `world.Strings.Intern("伤害")` 保存可复用的文本身份，`Resolve` 取回原文；动态数值 `Amount` 留在组件里。
- 展示层用 C# 格式化（示例为千分位 `N0`，也可换成百分比或本地化格式）拼出 `伤害 1,234`。不要把每帧变化的数值不断 `Intern`，否则只增不减的字符串表会持续增长。
- 如果拼好的文本必须写回组件，用 `FixedString64.TrySet` 保存；超出 64 字节时返回 `false`，不会截断。`FixedString128` 用于更长但仍固定的 128 字节文本。
- Snapshot 恢复 `StringId`、数值和 `FixedString64`，并回滚快照之后新增的字符串表条目。

## 预期输出

```text
Display: 伤害 1,234
FixedString64: 伤害 1,234 bytes=12 StringTableEntries=1
```

生命周期 SourceGen 见 [20 组件生命周期](../20_ComponentLifecycle/README.md)，Debug JSON 与零托管分配查询见 [21 文本诊断](../21_TextDiagnostics/README.md)。超长边界等其余验证由 `tests/EntJoy.ECS.Tests/NativeTextTests.cs` 与 `ComponentLifecycleGeneratorTests.cs` 覆盖。
