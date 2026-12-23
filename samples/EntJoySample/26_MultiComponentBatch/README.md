# 多组件元组与异质 Query 批次

[MultiComponentBatchSample.cs](MultiComponentBatchSample.cs) 直接在真实 ECS World 上运行。无需原生构建，托管路径即可执行。

完整 API、生成位置和接口清单见[多组件元组与异质 Query 批次指南](../../../docs/public/MultiComponentTuples-and-QueryBatches.md)。

## 展示内容

- `Get<Position, Velocity, Health>` 返回三个组件值副本；`Set` 展示分离参数与值元组输入，`TryGet` 返回元组副本。
- 缺少一个组件的实体调用 `TryGet` 返回 false，输出为默认值。
- `EntityQuery.ToComponentTupleArray<Position, Velocity, Health>` 与 `WithDisabled<Flag>` 结合。
- `EntityQuery.SetComponents<Position, Velocity, Health>` 只修改满足查询的实体，其他实体保持不变。
- 另一查询投影包含缺少列实体的原型时跳过该实体，不输出半截元组。

## 运行

默认入口是 `MultiComponentBatchSample`，`Main()` 调用 `Run()`；直接构建并运行：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EnableNativeCompile=false -o artifacts/entjoy-sample/tuple-batch
dotnet artifacts/entjoy-sample/tuple-batch/EntJoySample.dll
```

## 预期输出

```text
Get: position=10 velocity=2 health=100
Set/TryGet: position=14 velocity=4 health=90
Missing: success=False default=0/0/0
Query read: rows=1 position=14 velocity=4 health=90
Query write: processed=1 actor=(30/6/70) other=(20/5/110)
Query projection: rows=2 skipped=1
```

## 边界

- 异质 Query 读取只输出所在原型拥有全部请求列的实体；缺少任一请求列的整个 Chunk 被跳过，因此投影行数可能小于匹配实体数。
- 异质 Query 写入只写已有列；值数量不符、重复/共享类型、任一目标缺列在库内普通写入前拒绝。普通无观察者写入共享结构作用域，关系/观察者路径可能留下已写前缀。
- 当前库内直接生成到 16 元；17 元及以上由消费方 SourceGenerator 按显式泛型调用点生成扩展，边界由 `HighArityTupleGeneratorRuntimeTests` 与生成器测试覆盖。
- 元组是值副本，不是可长期持有的列引用；Query 返回的 `NativeArray` 是独立快照，调用方负责释放。并发结构修改仍须遵守 ECS 既有约束。
