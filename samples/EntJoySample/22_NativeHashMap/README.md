# 原生哈希表

[NativeHashMapSample.cs](NativeHashMapSample.cs) 直接演示 `EntJoy.Collections.NativeHashMap<int,int>` 的托管增删改查、释放，以及直接调用原生静态函数；不创建 ECS World/Entity。

## 运行

按 [构建与运行](../README.md#构建与运行) 构建时选择本入口：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EntJoySampleEntry=EntJoySample.NativeHashMapSample.NativeHashMapSample -o artifacts/entjoy-sample/native-hash-map
dotnet artifacts/entjoy-sample/native-hash-map/EntJoySample.dll
```

## 演示内容

- 构造容量 4 的哈希表，`TryAdd(1,10)`、`TryAdd(2,20)`、`TrySetValue(2,25)`、`TryAdd(3,30)`、`Remove(1)`；随后留下键 2=25、3=30。
- `NativeHashMapSample.ReadNativeHashMap` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeHashMap(original, output)`，无需 Job 结构或 `Schedule`。读取 `Count`、`Capacity`、`TryGetValue`（out 变量预先声明）和 `ContainsKey`；从容量 4 增长到 8 后输出计数 2、键 2=25、键 3 存在、键 5 不存在。
- 原生只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；调用完成后才可写入或释放。`TryAdd/TrySetValue/Remove/Clear` 等写操作报 NT043。

## 预期输出

```text
Table: count=2 2=25 3=30
Native: count=2 capacity=8 value2=25 has3=True has5=False
Dispose: created=False
```
