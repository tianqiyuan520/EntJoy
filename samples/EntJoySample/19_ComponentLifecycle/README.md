# 组件生命周期 SourceGen（参考）

[ComponentLifecycleSample.cs](ComponentLifecycleSample.cs) 是 `[ECSComponentLifecycle]` 的 API 参考。**本目录源码当前整体为注释状态**，不参与 `EntJoySample` 构建，也不在 CI 中运行。

## 参考内容

- `OwnedToken` 是一个模拟资源字段：实现 `IDisposable`、`ICopyable<T>` 与 `IComponentSnapshot<T>`。
- `GuardState` 只声明 `[ECSComponentLifecycle]` 和两个字段，不再手写生命周期钩子；SourceGen 生成并注册 Dispose / Copy / Snapshot。
- `CloneEntities` 触发复制的 `OnCopy`，`World.TakeSnapshot/Restore` 恢复普通字段与资源字段，`DestroyEntity` 调用 `Dispose`。
- 当前 M1 没有内置资源字段类型；实际项目应替换为自己的原生句柄/容器。完整契约见[运行时契约](../../../docs/public/Runtime-Contracts-and-Known-Limitations.md#原生文本数据)。

可运行的生命周期与快照验证由 `tests/EntJoy.ECS.Tests` 覆盖。
