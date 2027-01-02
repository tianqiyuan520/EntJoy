# Required Components

[RequiredComponentsSample.cs](RequiredComponentsSample.cs) 演示 `[RequireComponent]` 在创建实体、`EntityBuilder.Spawn().With(...)` 传显式值与运行时 `AddComponent` 时自动补齐缺失的依赖默认组件。

本示例通过 `-p:EntJoySampleEntry=EntJoySample.RequiredComponentsSample.RequiredComponentsSample` 选择入口；托管示例可追加 `-p:EnableNativeCompile=false`。

## 运行

从仓库根目录：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:EnableNativeCompile=false -p:EntJoySampleEntry=EntJoySample.RequiredComponentsSample.RequiredComponentsSample -o artifacts/entjoy-sample/required-components
dotnet artifacts/entjoy-sample/required-components/EntJoySample.dll
```

## 语义

- `Unit` 声明需要 `Position` 与 `Renderable`；创建或添加 `Unit` 时缺失的依赖会以零值加入。
- 显式传入的依赖值保留，不会被默认值覆盖；依赖已存在时不重复添加。
- 运行时添加只补缺失项；移除 `Unit` 不自动删除依赖。支持 `NewEntity`、`EntityBuilder`、`CreateEntities` 和 `AddComponent`。
- 循环依赖、自依赖、要求共享组件或关系组件会在添加/创建时抛 `InvalidOperationException`。依赖补齐不是事务性批量结构变更，中途失败可能保留已加入的前置依赖。

## 预期输出

```text
Auto: Position=(0,0) Renderable=0
Explicit: Position=(10,20) Team=3
RuntimeAdd: Position=(7,9) Renderable=0 Team=2
```
