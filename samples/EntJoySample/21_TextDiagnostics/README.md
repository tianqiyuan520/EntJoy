# 文本诊断

[TextDiagnosticsSample.cs](TextDiagnosticsSample.cs) 演示 `ExportDebugJson`、`DumpEntity` 如何显示 `StringId` 与 `FixedString64/128`，并检查缓存查询后的文本遍历不新增托管分配。按 [构建步骤](../README.md#构建与运行) 运行。

默认入口仍是 `18_NativeJobScheduling`。启用本示例时注释它的 `Main`，再取消 [TextDiagnosticsSample.cs](TextDiagnosticsSample.cs) 中 `Main` 行的注释，然后重新构建。只需托管路径时在构建命令追加 `-p:EnableNativeCompile=false`。

## 演示内容

- Debug JSON 将 `StringId Name` 输出为原文 `伤害`，把 `FixedString64 Tag` / `FixedString128 Description` 输出为可直接读取的字符串；数值 `Amount` 保持数字类型。
- `DumpEntity` 输出同样的可读字段。未解析的 `StringId` 会抛 `InvalidDataException`，不会静默显示为空串。
- 预热并复用已缓存 `EntityQuery` 后遍历 8 轮；`matches=8 allocatedBytes=0` 表示这些匹配遍历没有新增托管分配。`Intern`、快照和诊断导出不在该测量范围内。

## 预期输出

```text
JSON: Name=伤害 Tag=IronGuard Amount=1234
Dump: NamedDamage: Name=伤害 Tag=IronGuard Description=守卫北境的三级重装单位 Amount=1234
Query: matches=8 allocatedBytes=0
```
