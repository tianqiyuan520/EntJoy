# EntJoy.Collections

**中文** · [English](https://github.com/tianqiyuan520/EntJoy/blob/main/src/EntJoy.Collections/README.en.md)

原生容器、内存分配与 Job 并发访问检查。依赖 EntJoy.Mathematics。

## 安装

```powershell
dotnet add package EntJoy.Collections
```

目标框架 `net8.0`，启用 `AllowUnsafeBlocks`；本模块无需 C++ 工具链。使用 ECS 或 Jobs 时由依赖自动安装。

## 内容与约定

- `NativeArray<T>`：连续数组；`NativeList<T>`：可增长列表；`UnsafeList<T>`：无安全检查的列表。
- `Allocator`、`UnsafeUtility` 与分配器管理原生内存；`SharedBlob<T>` 保存引用计数共享数据。
- 完成访问容器的作业后调用 `Dispose()`。`NativeList.AsArray()` 借用当前缓冲区，扩容移动缓冲区或列表释放后须重新获取视图。
- 安全句柄按页分配并按代次验证。作业间用依赖安排读写顺序，同一作业内各并行分块的作业范围由调用方保证。
- 共享 Blob 复制引用使用 `Clone()`；外部指针的生命周期由其拥有者负责。

四个包版本同步，当前发布目标为 win-x64。[发布与安装](https://github.com/tianqiyuan520/EntJoy#发布与安装) · [容器样例](https://github.com/tianqiyuan520/EntJoy/tree/main/samples/EntJoySample/04_NativeCollections) · [安全检查契约](https://github.com/tianqiyuan520/EntJoy/blob/main/docs/public/Runtime-Contracts-and-Known-Limitations.md)
