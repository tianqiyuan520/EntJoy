# QueryCrossAssembly

跨程序集查询面检查：`App` 引用 `CoreConsumer`（后者引用 `EntJoy.ECS` 与 ECS 源生成器），验证 3 元 `QuerySelection<T0,T1,T2>` 与 16 元 `ChunkEnumerable<...>` 由 `EntJoy.ECS` 程序集提供，而不是在消费方程序集里再生成一份。

## 运行

无需原生库，任意平台可跑：

```powershell
./tests/QueryCrossAssembly/check.ps1 -Configuration Release
```

脚本会编译 [App/App.csproj](App/App.csproj)，运行生成的 `App.dll`，输出 `PASS QueryCrossAssembly` 且退出码为 0 才算通过。

CI 在 `framework-test` 作业（Windows/Linux、Debug/Release）中运行本检查（`.github/workflows/jobsystem-ci.yml`）。
