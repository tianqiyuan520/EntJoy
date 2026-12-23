# 单值原生引用

[NativeReferenceSample.cs](NativeReferenceSample.cs) 直接演示 `EntJoy.Collections.NativeReference<int>` 的托管读写、释放，以及直接调用原生静态函数；不创建 ECS World/Entity。

## 运行

按 [构建与运行](../README.md#构建与运行) 构建时显式选择本入口：

```powershell
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -m:1 -p:EntJoySampleEntry=EntJoySample.NativeReferenceSample.NativeReferenceSample -o artifacts/entjoy-sample/native-reference
dotnet artifacts/entjoy-sample/native-reference/EntJoySample.dll
```

## 演示内容

- `Value` 读写由 `NativeReference<int>` 拥有的单元素存储承载，初始值为 10，加 5 后为 15，原生调用前改为 20。
- `NativeReferenceSample.ReadNativeReference` 标注 `[NativeTranspile]`；托管侧直接调用 `NativeExports.ReadNativeReference(original, output)`，无需 Job 结构或 Schedule。
- 该静态函数只读取 `.Value`，C++/ISPC 都使用只读路径；`AutoSIMD.Enabled` 保留 C++ 后端。`Dispose` 后 `IsCreated` 为 false。

## 预期输出

```text
Value: 15
Native: value=20 outputs=21,40
Dispose: created=False
```
