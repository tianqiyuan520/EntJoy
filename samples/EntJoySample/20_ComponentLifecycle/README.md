# 组件生命周期 SourceGen

[ComponentLifecycleSample.cs](ComponentLifecycleSample.cs) 演示 `[ECSComponentLifecycle]` 为一个 partial 组件自动生成并注册 Dispose / Copy / Snapshot。按 [构建步骤](../README.md#构建与运行) 运行。

默认入口仍是 `18_NativeJobScheduling`。启用本示例时注释它的 `Main`，再取消 [ComponentLifecycleSample.cs](ComponentLifecycleSample.cs) 中 `Main` 行的注释，然后重新构建。只需托管路径时在构建命令追加 `-p:EnableNativeCompile=false`。

## 演示内容

- `OwnedToken` 是一个模拟资源字段：实现 `IDisposable`、`ICopyable<T>` 与 `IComponentSnapshot<T>`。
- `GuardState` 只声明 `[ECSComponentLifecycle]` 和两个字段，不再手写生命周期钩子；SourceGen 生成并注册 Dispose / Copy / Snapshot。
- `CloneEntities` 触发复制的 `OnCopy`，`World.TakeSnapshot/Restore` 恢复普通字段与资源字段，`DestroyEntity` 调用 `Dispose`。
- 当前 M1 没有内置资源字段类型；实际项目应替换为自己的原生句柄/容器。完整契约见[运行时契约](../../../docs/public/Runtime-Contracts-and-Known-Limitations.md#原生文本数据)。

## 预期输出

```text
Copy: Rank=3 Token=17 copies=1
Snapshot: Rank=3 Token=17
Dispose: disposals=2
PASS: [ECSComponentLifecycle] generated Dispose, Copy and Snapshot
```
