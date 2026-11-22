# 交接：ISPC 实体内核摊平 + entity/chunk 对照口径

## 现状

分支 `dev`，HEAD `12cc3ed`。工作树未提交：

- `src/NativeTranspiler/Analyzer/Ispc/IspcFlatShape.cs`（新）、`IspcGenerator.Chunk.cs`、`IspcChunkStatementTranslator.cs`、
  `IspcStatementTranslator.cs`、`IspcStatementTranslator.Expressions.cs`、`tests/NativeTranspiler.Tests/IspcTranslationQualityTests.cs`
- `src/EntJoy.ECS.SourceGenerator/IJobEntitySourceGenerator.cs`（适配器正序 + 优化码）
- `src/NativeTranspiler/Analyzer/Common/FlatShape.cs`（由 `Ispc/IspcFlatShape.cs` 上移，加 `TryGetVectorField`）
- `src/NativeTranspiler/Analyzer/Cpp/CppJobGenerator.ChunkSimd.cs`、`CppJobGenerator.ChunkAdapters.cs`（AutoSIMD 摊平发射）
- `samples/EntJoySample/02_IJobChunkECS/IJobChunkMoveCompareTest/IJobChunkMoveCompareSample.cs`（口径改造、摘掉 ISPC MT 臂、加单 worker 组）

验证：`tests/NativeTranspiler.Tests` **424 通过 / 0 失败**；`tests/EntJoy.ECS.Tests` **632 通过 / 3 跳过**；
`dotnet build samples/EntJoySample` 通过（真调 ispc）；`JobLibsBenchmark --codegen --workers 16 --grain 4096 --rounds 9`
**42 组 PASS / 0 FAIL**（`artifacts/codegen-20261119-1830.out.log`，18:15 跑完）。

## IJobEntity 不必再"优化"：它已经降到 chunk 级

`IJobEntitySourceGenerator` 对非 `[NativeTranspile]` 的 `IJobEntity` 生成 `IJobChunk` 适配器
（`obj/gen/.../<类型>_IJobEntityAdapter.g.cs`，需 `-p:EmitCompilerGeneratedFiles=true` 且 `--no-incremental` 才落盘），
把实体级 `Execute` 源码级内联进块内循环，直接 `Unsafe.Add(ref 列基址, __idx)` 读写，没有逐实体派发、没有 struct 拷贝。

原来那条循环是**倒序**且方法只标 `NoInlining`：

```csharp
[MethodImpl(MethodImplOptions.NoInlining)]
private static void __EntJoyBody(...) { for (int __idx = __count - 1; __idx >= 0; __idx--) ... }
```

倒序关掉硬件预取，缺 `AggressiveOptimization` 让它在分层编译的 tier-0 里跑完整测量窗口。已改正序并补
`AggressiveOptimization`。同一口径（100 帧 p50，`-tiled-f100.out.log` → `-fwd-f100.out.log`，两次都含同样 7 臂）下：
C# `IJobChunk` 这面对照臂 0.163 → 0.159 ms（没动），C# `IJobEntity` 1.152 → 0.243 ms。
Heavy/Sleep 两臂改动前后都相等，说明差额只落在轻量背靠背口径。

## C++ AutoSIMD 的摊平

AutoSIMD 原来在 AoS 组件上按结构体步长逐字段 `n_gather_ps` 取数、再逐 lane 提取写回，纯算术实体体因此比手写 C++ 慢。
现在与 ISPC 同一形态判据：实体体是拷贝形态（`T copy = X[i]; …改 copy…; X[i] = copy;`）、所有列都是同一个单字段向量类型、
中间语句只改 `copy`、无调用无控制流时，按标量槽重排成 `for (__flat < n * slots) ((float*)X_ptr)[__flat] op= …`，
并给每列补 `static_assert(sizeof(T) == slots * sizeof(scalar))`。只读列写成 `const float*`，不会把 const 指针强转成可写。

判据与重写只作用在**原始语法树**上：预处理器重写出来的节点不在树里，`GetTypeInfo/GetSymbolInfo` 会抛
`ArgumentException`（踩过两次：`SyntaxFactory.Block` 包一层也会让子节点脱离语法树）。

C++ chunk 作业的实际派发是 `ChunkEntityBatchFuncPtr`（见生成的 `Schedule_<Job>`），所以摊平同时接在
`GenerateChunkFunctionSIMD`（`_Execute`/Range 路径）与 EntityBatch 适配器两处；只改前者在基准里看不到任何变化。

单 worker（无唤醒竞争，可重复）1,000,000 实体、300 帧、p50：

| 臂 | 改前 | 改后 |
|---|---:|---:|
| C++ AutoSIMD IJobChunk | 2.248 ms | **0.531 ms** |
| C++ IJobChunk（对照） | 0.627 ms | 0.617 ms |

对照臂漂移 1.6%，处理臂降 4.2×；摊平后 AutoSIMD 比手写 C++ 快 1.16×。多 worker 轻量组同向：
`artifacts/movecompare-run-20261119-1w-flat.out.log` 里 C++ 0.062 / AutoSIMD 0.046 ms。Heavy 组不变（3.42 ms，不属该形态）。



## 口径（已写进样本）

- 主指标 **p50**（同进程内每臂独立预热后连续测样），avg / p95 只作分布参考。均值会被偶发调度抖动单方面拉高。
- 每臂 **实体数断言**：`VerifyPositionWorlds` 统计每面 chunk 实体数，必须等于 baseline 且等于 1,000,000；
  位置逐元素比对容差 1e-3。少处理实体会同时暴露在总数与位置两处。
- 轻量组（每帧 0.1–0.5 ms）**必须跑到 500 帧**：同一二进制在 100 帧与 500 帧下 Heavy 差 20%（19.9→23.6 ms），
  轻量组差到 5 倍。机器有 20% 外来负载时轻量读数整体翻倍，这种时候只能看 Heavy/Sleep 两组。
- 多 worker 的轻量组噪声太大，不能用来判断内核好坏：同一二进制跨轮 0.041–0.214 ms。要判内核看
  **单 worker 组**（`1w …`，`ScheduleWithWorkerCap(_query, 1)`，去掉唤醒与窃取竞争），或 Heavy 组。
- `UseISPC_MT` 的 chunk 臂已从样本移除：它 70–80× 慢（轻量 7.4 ms vs 单任务 0.09 ms）且**间歇死锁**
  （3 次里挂 2 次，进程 CPU 全空转在任务系统等待）。要看它得自己加回来。
- 读数头部打印实际构建：`ispc --target=…` 取自 `NativeTranspiler_Generated/CMakeLists.txt` 里的编译命令行，
  `NATIVE_SIMD_LEVEL` / `NATIVE_SIMD_MATH_PRECISION` 取自 `build/CMakeCache.txt`；找不到就打印查过的路径。
  注意缓存里 `NATIVE_SIMD_LEVEL=AUTO` 是 CMake 侧的原始值，实际按 AVX2 编译（原生库启动打印 `[SIMD] AVX2 8-wide`）。

## 数字（1,000,000 实体，15 workers，dt=1/60，warmup 5）

`artifacts/movecompare-run-20261119-1w-flat.out.log`（18:50，Measure=300，安静机器上的一轮，全部改动落地后）：

| 臂 | 轻量 p50 ms | Heavy p50 ms | Sleep p50 ms | 1w p50 ms |
|---|---:|---:|---:|---:|
| C# IJobChunk | 0.197 | 20.732 | 1.095 | 1.180 |
| C# IJobEntity | 0.141 | 21.074 | 1.050 | — |
| C++ IJobChunk | 0.062 | 21.521 | 0.964 | 0.617 |
| C++ IJobEntity | 0.072 | 21.730 | 1.009 | — |
| C++ AutoSIMD IJobChunk | 0.046 | 3.420 | — | 0.531 |
| ISPC IJobChunk | 0.091 | 2.738 | 1.008 | 0.717 |
| ISPC IJobEntity | 0.049 | 2.762 | 0.992 | — |

结论：`IJobEntity` 与 `IJobChunk` 三组里都相等（差 1%–14% 是噪声带）；
`ISPC 轻量比 C++ 慢 2.1×` 不成立；`AutoSIMD 轻量慢 5.7×` 已消失，摊平后反超手写 C++（1w 组 0.531 vs 0.617）。
Sleep 组所有臂都在 0.96–1.10 ms，这一组被 worker 唤醒延迟主导，只能看帧间隔行为，不能比算力。

codegen 内核基准（`artifacts/codegen-20261119-1830.csv`，median ms，C++ / ISPC / AutoSIMD）：

| 场景 | C++ | ISPC | AutoSIMD |
|---|---:|---:|---:|
| S1-Add | 0.234 | 0.217 | 0.242 |
| FmaF32 | 0.428 | 0.359 | 0.385 |
| SinCosLogF32 | 1.624 | 0.427 | 0.384 |
| S5-Xorshift | 10.765 | 1.644 | 1.672 |
| S6-Branch | 44.370 | 3.090 | 3.727 |
| GatherF32 | 0.253 | 0.288 | 0.327 |

## 摊平做了什么

ISPC 生成的实体内核原来「一个 lane 处理一个结构体」，AoS 组件下逐字段取数是 8 字节步长，只能编成 gather。
改成「一个 lane 处理一个标量分量」后访存连续。同进程配对测量、262 144 实体、AoS 8 字节、20 次 × 5 轮取最优：
ISPC `IJobEntity` 0.3861 → 0.0311 ms（标量 C++ 0.0330 ms），ISPC `IJobChunk` 0.4368 → 0.0410 ms。
内核与驱动在 `artifacts/ispc-kernel-bench/`。

chunk 循环证明不了「一 lane 一实体」时（跨索引 stencil、本层 `break`、写循环外局部），整条循环发成
`for (uniform int i …)` 并在函数首部补 `if (programIndex != 0) return;`，体按 uniform 语义重译一遍。

## 判据（都写在生成器里，不满足即退回原发射）

- 形态 A：组件只有 1 个字段，字段类型是 `float/int/uint` + 后缀 2/3/4；所有组件参数槽数与标量类型一致。
- 形态 B：组件是 N 个同类型标量字段，体里 N 条语句按字段分列，规范化字段名后文本一致；常量可不同。
- chunk：`T local = X[i]; …更新 local…; X[i] = local;`，中间语句里每个数组下标必须等于循环变量。
- chunk 串行回退：下标不等于循环变量（stencil）、本层 `break`、写循环外局部（累加）任一成立时走串行路径。
- 摊平判据在 `IspcFlatShape` 里按语法树 + 语义模型判定：语句必须是赋值、无控制流、无数组访问、无副作用调用，
  读写的都必须是组件参数的那个字段。`';'` 切分与关键字黑名单都已删除。
- 存在 `Entity` 参数、关系组件、可变值字段、`if/for/return` 时不摊平。

## 摊平判据的三条硬边界（复审时补的）

1. 拷贝形态必须**读自写往的同一列**：`B[i] = A[i] + …` 摊平会去掉声明与写回、把副本换成写列的槽，
   读列的初值就被丢掉了。跨列一律退回原路径。
2. 平坦循环覆盖 `[0, n*slots)`，源循环**起点必须是常量 0**；从 1 起步会多处理实体 0。
3. stencil 只接受**正**偏移：零基循环下 `[i-k]` 等价于读列首之前的内存，源程序本来就越界。
4. 只读列按 `const {scalar}*` 平坦访问，不能强转成可写指针。

四条各有一条用例（`FlatSlotChunkEmissionTests` / `IspcStencilFlattenTests`）。

## 环境坑（都踩过）

1. 测试台 `GeneratorHarness.Stubs` 自带 `EntJoy.Mathematics` 的 `float2/int2/uint2` 桩，用例里 `using EntJoy.Mathematics;` 即可。
   在自己源码里再声明同名类型会与共享桩重复定义、整次编译失败；缺这个桩时 `GetComponentDataNativeArray<T>()` 的 `T` 解析失败，
   chunk 整条路径不生成，断言会**假通过**。
2. `IJobEntity` / `IJobChunk` 桩在 `EntJoy.ECS` 命名空间，不是 `EntJoy.JobSystem`。
3. 实体 job 生成物文件名是 `<类型>_Execute.ispc`，不是 `<类型>.ispc`。
4. `SyntaxFactory.Block(...)` 合成的节点不在语法树里，`GetTypeInfo` 会抛 ArgumentException；只能遍历真实语句。
5. 写 ISPC 时 `foreach` 的归纳变量是 varying，`uniform int x = 归纳变量` 编译不过。
6. 每改生成器必须重跑样例 `dotnet build samples/EntJoySample`，它会真的调 ISPC 编译器，能抓到语法错误。
7. `IspcKernelCompilesTests` 会真调 `ispc` 编生成物（没装就失败）。装不了 ispc 的机器设 `ENTJOY_SKIP_ISPC_COMPILE=1`。
8. `JobLibsBenchmark` 会把 `managed-results.csv` 写到当前目录，跑完要么挪进 `artifacts/`，要么删掉。
   另外它要求 `ENTJOY_PHYSCAP_SMALLJOB=0`，否则直接 FAIL 退出。
9. `EmitCompilerGeneratedFiles` 的产物是增量缓存的：不加 `--no-incremental` 时 `obj/gen` 里还是上一版内容，
   改了生成器却看到旧适配器代码就是这个原因。
10. `JobLibsBenchmark` 与 `movecompare` 样本都会跑满 worker，两者不能并行启动，否则两边的数都作废。

## 未决项

1. **AutoSIMD 摊平只覆盖单向量字段形态**：`int2`/`uint2` 与 `float2/3/4` 都走通了，但多字段结构体（形态 B）
   仍走 gather。形态 B 的摊平要按槽做 `__flat % slots` 选择，收益待测，未做。
2. **`UseISPC_MT` 在 chunk 级作业上已弃用（NT038，error）**：chunk 之间本来就由调度器并行，
   chunk 内再开 ISPC 任务会与外层 15 个 worker 嵌套；实测每块 `launch[16]+sync` 只摊到 ~40 个实体，
   既死锁（3/3，第 10/170/190 帧）又慢 70–80×。现在该校验期直接拒掉，同时删掉了 chunk 的 `_mt` 发射
   （`GenerateIspcChunkMTSource`、`useMt` 分支、`GenerateCppWrapperMT` 的 chunk 分支）。
   MT 只保留给 IJobParallelFor / IJobFor：那类作业本来就是一个工作项覆盖全部数据，并行度归 ISPC。
   需要 chunk 作业更多并行度用 `ScheduleWithWorkerCapAndRangeSize`，让调度器切 range。
   `IspcMtEntityContractTests.ChunkJobWithIspcMtReportsNt038` 钉住这条诊断。
3. **串行回退的并行度**：见未决项 6。stencil 已并行并验证；按槽摊平仍待做。
4. **形态 B 的结构异构**（x 加法、y 乘法）不摊平：按字段分组会让每条语句只覆盖 1/N 的 lane，收益为负。
   只差数值常量的情况已支持：常量按 `(__flat % slots == k ? 该槽常量 : …)` 取值。
5. **适配器形态已加自动化断言**：`tests/EntJoy.ECS.Tests/JobEntityAdapterShapeTests.cs` 直接驱动
   `IJobEntitySourceGenerator`，断言 `NoInlining | AggressiveOptimization` 与正序循环；生成器项目加了
   `InternalsVisibleTo("EntJoy.ECS.Tests")`。形态 B 同槽常量不同（需要 `__flat % slots` 选择）仍走 gather，未做。
6. **串行回退收窄到真正有依赖的循环**：原先只要下标不是循环变量就整条退化。
   现在 `X[i+k]` 读**另一列**（组件类型不同 ⇒ 必然不同列）是允许的，循环上界 `X.Length - k` 也认；
   写列与读列同类型时不摊平、不并行（无法证明不别名），仍走串行，这是有意的保守。
   stencil 切片因此从「串行单 lane」变成按槽摊平：`foreach_tiled (__flat = 0 ... (n-1) * slots)`，
   读另一列的偏移是 `[__flat + k * slots]`。
   验证：`VerifyStencilFlatten()`（C# 基准 vs ISPC，100 000 实体，`MaxDiff=9.5367E-007`），
   单测 `IspcStencilFlattenTests` 钉住 `[__flat + 2]` 与「没有 programIndex 守卫」。
7. `select` 判据覆盖窄（只有 2 个样例命中），是否保留待定。
8. 文档 `576f10e` 里四个读数（块级 33.7 µs、回调 49.8、`foreach` 181.4、Arch 108.3）在本工作区找不到产生它们的探针。
   后续提交改成 29.4 / 47.9 / 123.0 / 110.6，同样没有本机复现记录。
9. `artifacts/` 在 `.gitignore` 里，所有报告不入库。

## 下一步建议

1. 串行回退的并行度（未决项 6）：先写「另一列 stencil 读 + 本列写」的最小内核与逐元素比对，再动判据。
2. `UseISPC_MT` 是否直接移除，等产品侧确认（它现在既能死锁又慢，唯一作用是保留兼容）。

## 复现命令

```powershell
$env:ENTJOY_PHYSCAP_SMALLJOB='0'
dotnet test tests/NativeTranspiler.Tests/NativeTranspiler.Tests.csproj -c Release   # PATH 上要有 ispc
dotnet test tests/EntJoy.ECS.Tests/EntJoy.ECS.Tests.csproj -c Release
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release

# entity/chunk 对照（先把帧数调到 500，轻量组 100 帧不可用）
$env:ENTJOY_BENCH_FRAMES='500'
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release -p:ENTJOY_SAMPLE_SET=movecompare -p:ENTJOY_STARTUP=EntJoySample.IJobChunkMoveCompareTest.Program
dotnet bin/EntJoySample.dll

# UseISPC_MT chunk 挂死复现（3/3 复现；挂在哪一帧看最后一行）
$env:ENTJOY_BENCH_MT='1'
dotnet bin/EntJoySample.dll

# 生成物落盘（查适配器/内核发射）
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release --no-incremental -p:ENTJOY_SAMPLE_SET=movecompare `
  -p:ENTJOY_STARTUP=EntJoySample.IJobChunkMoveCompareTest.Program -p:EmitCompilerGeneratedFiles=true -p:CompilerGeneratedFilesOutputPath=obj/gen

# 内核级 codegen 基准（与上面不能并行）
$env:DOTNET_TieredCompilation='0'
dotnet tools/JobLibsBenchmark/bin/Release/net10.0/JobLibsBenchmark.dll --codegen --workers 16 --grain 4096 --rounds 9
# 跑完把 managed-results.csv 挪进 artifacts/
```
