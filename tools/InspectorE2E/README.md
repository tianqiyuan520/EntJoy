# Inspector 浏览器端验证

用真实 Edge/Chromium 无头浏览器检查 `WorldDebugServer` 的只读页面。

```powershell
dotnet build tools\InspectorE2E\InspectorE2E.csproj -c Release -m:1
node tests\InspectorE2E\inspector-e2e.mjs
```

需要 .NET 8 与 Node 22+。默认使用 `C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe`，其他位置通过 `EDGE_PATH` 指定。脚本通过 DevTools 协议驱动页面；测试宿主启动未发布的服务器，由标准输入控制发布、修改、再发布与退出。测试宿主直接引用 ECS 源生成器，使 `InspectorProbe` 的 `ComponentMeta` 字段可用。

调试服务默认生成随机访问令牌；宿主通过 `WorldDebugServer.AccessToken` 读取，并在页面 URL 使用 `/inspector?token=<令牌>`（或请求头 `X-EntJoy-Token`）。脚本从测试宿主输出读取令牌。

覆盖：发布前 503 状态、手动刷新两个实体、只读查询台与组件组合计数、按字段值筛选、选择实体查看字段、设置基线后新增/移除/字段变更对比、启用自动刷新后无需点击即更新、调度依赖图显示两个分层、启用 `JobProfiler` 后 Job 时间线显示命名 `InspectorProbeJob` 样本。失败退出非零。
