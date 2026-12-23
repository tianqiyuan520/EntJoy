# 原生哈希集合

[NativeHashSetSample.cs](NativeHashSetSample.cs) 直接演示 `EntJoy.Collections.NativeHashSet<int>` 的托管增删查、释放，以及直接调用原生静态函数；不创建 ECS World/Entity。

## 运行

按 [构建与运行](../README.md#构建与运行) 构建时选择本入口：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EntJoySampleEntry=EntJoySample.NativeHashSetSample.NativeHashSetSample -o artifacts/entjoy-sample/native-hash-set
dotnet artifacts/entjoy-sample/native-hash-set/EntJoySample.dll
```

## 演示内容

- 初始集合加入 1、2、3，删除 1，再加入 4；留下 2、3、4。
- `NativeHashSetSample.ReadNativeHashSet` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeHashSet(original, output)`，无需 Job 结构或 `Schedule`。读取 `Count`、`Capacity`、`Contains(2)`、`Contains(5)`、`Contains(3)`；样例实际容量为 8，输出计数 3、命中 2/3、未命中 5。
- 原生只读支持 C++ 与 ISPC 静态函数，`AutoSIMD.Enabled` 保留 C++ 后端；`Count/Capacity/Contains(item)` 可用，写操作报 NT045。宿主在静态调用完成前保持集合存活且不写入。

## 预期输出

```text
Set: count=3 has2=True has4=True
Native: count=3 capacity=8 has2=True has5=False has3=True
Dispose: created=False
```
