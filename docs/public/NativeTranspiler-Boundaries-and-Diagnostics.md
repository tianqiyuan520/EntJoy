# NativeTranspiler：边界、诊断与回归防线

NativeTranspiler 把 `[NativeTranspile]` 标出的 C# 作业与静态方法按 Roslyn 符号绑定翻译成 C++ / ISPC。生成入口只产出确定的目标源码；不在支持子集内的语法由对应语句翻译器报告诊断或由 AutoSIMD lowering 拒绝，异常由 **NT026** 落盘到 `%TEMP%/entjoy-native-transpiler-crash.txt`。

## AutoSIMD 当前边界

AutoSIMD 只有一个对外请求 `AutoSIMD.Enabled`，内部按作业形态自动选择 lowering 策略，不区分版本。所有向量化成功产物带 `// AutoSIMD: vectorized`；拒绝时写 `// AutoSIMD: scalar fallback: <原因>`；无候选循环的表达式体 helper 写 `// AutoSIMD: not applicable: <原因>`。历史工程记录不在当前仓库分发范围内。

AutoSIMD 当前仍是模式匹配 + 合法性判定的 C# 子集向量化器，不等同于 ISPC 级通用数据并行编译器；fixture 的覆盖只代表已覆盖形态。递归局部循环发现目前覆盖 Block、`if`/`else`、`switch` section、`unchecked`/`unsafe` 块、`foreach` over `NativeArray` 和外层 `for`/`while`/`do` 体，不进入 `try`/`lock`/`using`/`NativeList` 的 foreach 语句体；候选目标为 `for`，不是任意 `while`/`foreach`。C++ `IJob` 和静态方法按候选循环子树判断 fallible math，标量兄弟语句不再阻止干净局部循环；Chunk lowering 仍用整方法数学门禁，并支持 uniform job-field `switch`。Chunk 白名单、别名/依赖未证明与两套 lowering 规则尚未统一等边界仍会回退标量。

- `IJobParallelFor` / `IJobFor` 批函数先按 straight-line lowering 生成；拒绝后尝试 control-flow lowering（含 `while`/`do`），生成体含不支持标记或非向量化调用时再回退标量。
- `IJob` 与普通 `IJobChunk` 按 control-flow / Chunk lowering 的数据并行、别名与副作用条件自动向量化；C++ 静态方法先按候选循环子树检查标量数学门，再尝试静态整数求和归约、straight-line 静态循环与 control-flow 静态循环。不能安全向量化的形态保留逐元素顺序并生成标量 C++。`IJobEntity` 启用 AutoSIMD 报 NT031；`IJobChunk` 启用 AutoSIMD 且显式访问 `ChunkEnabledMask` 报 NT031。
- 当前 fixture（**修复前基线**，2026-12-31 16:59，`artifacts/autosimd-stats-20261231.log` / `autosimd-coverage-20261231.log`；最终树未重跑覆盖统计，最终树 Debug 全量 **860/860**，`verify-nt-full-5.log`）的 206 个 AutoSIMD 任务中 **196 个向量化、10 个标量回退**（含故意夹具 `AutoSimdScalarFallbackJob`、别名/非单射写、混合整数提升、`long`/`nint` 与 `NativeReference` 回退）；44 个静态方法中 43 个向量化、1 个 not applicable（`CheckedRound` 无数组无循环 helper）。`IJob` Execute 的 Block/`if`/`switch` section、`unchecked`/`unsafe` 块、`foreach` over `NativeArray` 及外层标量 `for`/`while`/`do` 体内局部循环可独立命中向量化，其余语句保持标量；静态 `void` 方法支持多语句局部循环，向量循环体内可使用 uniform 或 varying int/uint/bool、enum（底层 int/uint）与窄整数 `switch`（限于非空 section、无 fallthrough；uint 关系模式用无符号掩码；switch-local `break` 支持顶层/嵌套/条件及非终态 break 后不可达语句截断；Chunk 循环支持 varying 列/局部选择子）；Chunk、IJob 与静态方法 sole loop 的一个或多个 void `return;` 在安全的延迟写回形态下按前缀终止向量化，int/uint/float/double 列/字段写回（含多 return 下的全部写入）按最早返回 lane staged commit（uint 以位模式存入 `simd_value<int>`，支持 `=`、`+=` `-=` `*=` `/=` `&=` `|=` `^=` `%=` `<<=` `>>=` `>>>=`（`>>=` 逻辑移位，`/=`/`%=` 用无符号除模 helper）与自增自减；byte/sbyte/short/ushort/char 以 `simd_trunc_u8/s8/u16/s16` 归一化 staged 值；`bool` 以 0/1 存入 `simd_value<int>`，支持 `=`、`|=`、`&=`、`^=`；基础数值字段及独立语句 `++`/`--` 支持 `=` 与对应复合赋值（float `%=` 用 fmod，double `%=` 走 std::fmod，uint 除模/移位用无符号 helper），基础数值/窄整数/bool 字段支持 `=`、复合赋值与前缀/后缀 `++`/`--`（独立语句及作为值返回截断后的旧/新值；窄/bool 经 `entjoy_gather_field` 宽化读取）；同计数器字段写后读/多次写入按顺序 staged blend；纯数值 switch 表达式（int/uint/bool/enum/窄整数 selector；常量/关系/类型/discard 与 and/or/not/括号模式、可选 when（语义常量 true 视为无 guard；常量 false 或未知 guard 不计入覆盖证明），带无 guard discard 臂或 bool true/false（含 and/or/not/括号组合、and 链受约束声明/类型模式及三值短路覆盖全集）、整数型 selector（含 char）的关系/常量/and/or/not 及 and 链一个或多个声明模式区间并集覆盖完整值域（如 >c/<=c、多段区间或 int y and >=0 / <0）、同类型无约束 declaration/type 穷尽臂，及同 selector 类型的一个或多个声明模式/and 链声明/可选 when）生成掩码 blend 临时值，标量余量生成 if 链 lambda，支持 int/uint/窄整数/bool/float/double 结果与映射系统 Math/MathF 纯调用及 EntJoy.Mathematics.math 已映射纯调用（uniform 标量参数随 varying 调用广播为对应 simd_value）；系统 Math.Min/Max/Clamp 混合参数广播为 SIMD 向量，并支持 uint 与 byte/sbyte/short/ushort 的 Min/Max/Clamp（uint 无符号比较，非 int 整数标量 Clamp 用校验 lambda，Math.Sign 支持 sbyte/short 非抛整数重载，`MathF.Round` digits/mode/三参数与 `Floor/Ceiling/Truncate` 的 varying 输入按 lane 经 `map_simd_float` 映射）；通用 IJob/静态方法支持循环前显式指针局部前导（`T* p=(T*)array.GetUnsafePtr()`，含自定义结构体指针），前导在向量循环前输出，缓冲/别名守卫回溯源 NativeArray，字段访问用结构体 gather 与 staged 标量写入）；外围循环 `continue`（含 switch 内）按每轮 skip mask 向量化；复杂 copy、不同索引字段读写/复杂来源、复杂 per-lane struct 与未证明副本语义的字段依赖仍回退标量，多个独立 int/uint/float/double 整列写入（return 前后）可分别 staged 提交，写后读通过 staged 值 blend 支持（直接计数器索引），同列多个简单整列写入按源码顺序依次 staged/blend，支持的 int/uint/float/double 数值复合赋值（int 移位任意 RHS）、语句形式自增/自减以及 staged Chunk 整列上作为值使用的 prefix/postfix 自增/自减同样 staged；同型 struct 整元素/字段 `=` copy 可由同索引 NativeArray 元素/同型字段进入 per-lane staged 写回（Chunk 按列/字段依赖校验，通用循环对目标同数组后续访问保守回退）。直接 float/double `Math.Sign` 在静态、批、IJob、Chunk 源经 NaN 预扫描向量化，发现 NaN 时回退标量；直接 `Math.Abs` 的 sbyte/short/int32 数组元素在批入口、IJob、Chunk 及 int32 静态 straight-line 同入口经各自 MinValue 预扫描向量化，命中时整入口回退标量并保持溢出异常与部分写入顺序，入口守卫计划可组合多个直接预扫描类型与 uniform 运行时校验并以合取条件生效；间接调用或静态窄数组元素仍回退标量；批/IJob/Chunk 与静态方法的只读 uniform 标量 Clamp 边界（或常量）、Round digits（或有效常量）与 MidpointRounding mode（含整数源显式转换）经入口校验通过后向量化，失败时整入口回退标量，多个直接预扫描与运行时校验按合取条件共同生效；只读单赋值局部别名归一到只读字段/静态参数，被改写局部、varying/数组边界仍回退；通用 control-flow 只在同一 NativeArray/索引、无提前退出与嵌套循环、单次最终写回的 copy 形态放行 struct-local 字段改写。数学、pair、复杂控制流、别名/依赖未证明等边界仍回退标量，清单与原因由工具输出和 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md) 给出。
- 固定循环展开仅在安全条件满足时使用；写计数器、`ref/out` 传出、跨迭代依赖或可观察副作用使其保持标量语义。varying mask loop 保留 `continue` / `break` / `return` 的 lane 掩码与已完成 lane 传播。Chunk 拷贝隔离与嵌套结构体只读字段链按控制流/Chunk lowering 规则工作。

<a id="diagnostics"></a>

## 诊断（与 AutoSIMD 直接相关）

| ID | 级别 | 含义 |
|---|---|---|
| NT019 | error | ISPC 后端不读 `AutoSIMD`（ISPC 使用 foreach/gang 向量化） |
| NT020 | error | 非 C++ 后端设置 `MathPrecision` |
| NT024 | 已移除 | 早期 AutoSIMD 启用拦截已取消；由调用方按形态选择 |
| NT025 | error | `IJobParallelForBatch` 只支持 C++ 标量入口，不带 AutoSIMD |
| NT026 | error | 生成器自身异常；完整堆栈落盘到 `%TEMP%/entjoy-native-transpiler-crash.txt` |
| NT031 | error | `IJobEntity` 上启用 AutoSIMD，或 `IJobChunk` 上启用 AutoSIMD 且显式访问 `ChunkEnabledMask` |
| NT041 | error | Native Job 写入 `NativeReference<T>.Value`；C++、AutoSIMD.Enabled、ISPC 均拒绝，读取已支持 |
| NT042 | 已移除 | `NativeHashMap<K,V>` 字段的 Job 不再要求 `Target = Cpp`；C++、AutoSIMD.Enabled 与 ISPC 均可用 |
| NT043 | error | 原生 Job 使用不支持的 `NativeHashMap<K,V>` 操作；仅允许 `Count`、`Capacity`、`ContainsKey(key)` 和 `TryGetValue(key, out existingLocal)` |
| NT044 | 已移除 | `NativeHashSet<T>` 字段的 Job 不再要求 `Target = Cpp`；C++、AutoSIMD.Enabled 与 ISPC 均可用 |
| NT045 | error | 原生 Job 使用不支持的 `NativeHashSet<T>` 操作；仅允许 `Count`、`Capacity` 和 `Contains(item)` |
| NT046 | 已移除 | 队列字段的 Job 不再要求 `Target = Cpp`；C++、AutoSIMD.Enabled 与 ISPC 均可用 |
| NT047 | error | 原生队列只读视图使用了不支持的成员或操作；仅允许 `Count`、`Capacity`、`IsCreated`、`IsEmpty`、`NativeRingQueue.IsFull` 与 `TryPeek(out existingLocal)` |
| NT048 | error | `NativeList<T>` 使用了仅托管成员；仅允许 `Add`、`Insert`、`RemoveAt`、`RemoveAtSwapBack`、`Clear`、`Resize`、`EnsureCapacity`、`TrimExcess`、`GetUnsafePtr`、`Length`、`Capacity` 与索引器（`Dispose`、Span/Array 视图、`GetListData` 等为仅托管） |
| NT049 | error | 资源容器不能作为静态方法返回类型或 `ref`/`out` 参数；静态方法容器参数仅支持值或 `in` 传递 |
| NT050 | error | `SendEvent<T>` 只支持 `IJobChunk`；所有非 `IJobChunk` job（`IJob`、`IJobFor`、`IJobParallelFor`、`IJobParallelForBatch`、`IJobEntity`）与静态方法调用报错（Chunk 事件缓冲与 World 绑定只对 Chunk Job 生成） |
| NT051 | error | 原生 job 字段、参数或局部使用 `UnsafeList<T>`；`UnsafeList<T>` 没有原生写绑定，可写列表改用 `NativeList<T>`（只读数组用 `NativeArray<T>`） |

其余语言与 ABI 边界：引用类型、托管容器、`switch` 表达式、不支持的布局（`Explicit`/固定缓冲区）由 NT003/NT006/NT016 等诊断拒绝；`ref` 局部及其余语法按 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md) 的规则处理。诊断描述以 `src/NativeTranspiler/Analyzer/Common/Validation/NativeTranspileValidator.cs` 与各语句翻译器为准。

<a id="regression"></a>

## 回归验证

```powershell
dotnet test tests/NativeTranspiler.Tests/NativeTranspiler.Tests.csproj -c Debug --no-restore
dotnet build tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Debug --no-restore --no-incremental -m:1 -p:UseSharedCompilation=false
dotnet run --project tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Debug --no-restore --no-build
powershell -NoProfile -File tools/NativeTranspilerFixture/simd-ir-stats.ps1 -Configuration Debug
powershell -NoProfile -File tools/NativeTranspilerFixture/simd-coverage.ps1 -Configuration Debug
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release --no-restore -m:1
powershell -NoProfile -File tools/perf-guard/perf-guard.ps1
```

`tools/NativeTranspilerFixture` 对所有原生 fixture Job 做真实 C++ 编译与运行断言；`simd-ir-stats.ps1` 输出 AutoSIMD 向量化数、标量数与拒绝原因，`simd-coverage.ps1` 把 `AutoSIMD.Enabled` job 与静态方法分类为 vectorized、scalar 或 not applicable。分类只说明生成物是否向量化，不代表数值正确性或性能。`tools/perf-guard` 用固定基线和并发负载阈值守住调度与 ECS 回归。新增向量化形态必须补单元测试、fixture 原生对照和统一 AutoSIMD 覆盖统计。

`NativeReference<T>` 在 C++ 标量 Job 中占用与原结构相同的 32 字节槽，ABI 写入器用单元素 `GetUnsafePtr()` 与 `Length` 填充 `NativeArrayView<T>`；翻译器把 `.Value` 读访问映射为 `Data[0]`。ISPC Job 与静态方法同样通过元素指针只读 `.Value`，`NativeReference<int>` 与 `NativeReference<double>` 已由原生夹具覆盖。

`NativeHashMap<K,V>` 的 C++ 标量 Job 通过 32 字节 `NativeHashMapView<K,V>` 描述符（条目指针、容量、计数与对齐填充）读取同一份条目表；条目布局与 C# `Entry` 一致，哈希和线性探测跳过墓碑的规则与 C# 相同。生成绑定写条目指针、容量和计数；翻译器把 `TryGetValue` / `ContainsKey` 映射为只读视图方法，`Count` / `Capacity` 映射为描述符字段。ISPC Job 接收不透明 `uniform int32* uniform Map_handle`，wrapper 传入上下文中同一 `NativeHashMapView<K,V>` 的地址，并为具体 K/V 生成按 Job/字段唯一的 `extern "C" uniform` 只读 `count`、`capacity`、`contains_key`、`tryget_value`、`tryget_success` helper。uniform key 直接调用标量 helper；varying key 通过 ISPC 内联逐 lane `extract`/`insert` 标量化后调用标量 helper，保持只读查询可向量执行。`TryGetValue` 仅在命中时写入 out，未命中保留原值，与 C++ 原生视图一致。`TryAdd`、`TrySetValue`、`Remove`、`Clear` 及其他成员报 NT043；内联 `out var` 也报 NT043。ISPC 静态方法参数使用同规则句柄与 helper：wrapper 从托管参数控制块读取条目指针、容量和计数（控制块偏移 0/32/36）并构造局部只读视图。当前原生回归覆盖 `NativeHashMap<int,int>` 与 `NativeHashMap<long,double>`（uniform key 与 IJobFor 逐 lane varying key）：宿主写入并删除键后验证 `Count`、`Capacity`、命中、墓碑、缺失键与 out 保留；调度复制视图，不登记逐 Job 安全读，调用方须等任务完成后再写或释放。

`NativeHashSet<T>` 的 C++ 标量 Job 使用 32 字节 `NativeHashSetView<T>`（`NativeHashMapView<T,uint8_t>` 的别名）读取同一份条目表；生成绑定同样写条目指针、容量和计数。翻译器把 `Contains(item)` 映射为只读视图方法，`Count` / `Capacity` 映射为描述符字段。ISPC Job 接收不透明 `uniform int32* uniform Set_handle`，wrapper 传入上下文中同一 `NativeHashSetView<T>` 的地址，并生成 `extern "C" uniform` 只读 `count`、`capacity`、`contains` helper；varying item 通过 ISPC 内联逐 lane 标量化后调用标量 helper。ISPC 静态方法参数从托管参数控制块构造局部只读 `NativeHashSetView<T>` 后使用同一 helper。`Add`、`Remove`、`Clear` 及其他成员报 NT045；AutoSIMD.Enabled 保留 C++ 后端。当前原生回归覆盖 `NativeHashSet<int>` 与 `NativeHashSet<long>`（uniform item 与 IJobFor 逐 lane varying item）：宿主添加并删除带墓碑的元素后验证 `Count`、`Capacity`、命中、墓碑和缺失键；同样的存活与无写入约束适用。

`NativeQueue<T>` 与 `NativeRingQueue<T>` 的 C++ 标量 Job 使用 32 字节只读视图（`NativeQueueReadOnlyView<T>` / `NativeRingQueueReadOnlyView<T>`），共享托管 `NativeArray` 头并直接读取控制块；`Count` / `Capacity` / `IsCreated` / `IsEmpty` / `NativeRingQueue.IsFull` 映射为视图方法，`TryPeek(out existingLocal)` 读取队首。ISPC Job 通过 wrapper 的 `extern "C"` 只读 helper 读取同一视图：ISPC 函数接收不透明视图句柄，成员与 `TryPeek` 逐 lane 调用 `count` / `capacity` / 状态 / `peek` helper；C++ wrapper 生成对应具体元素类型的 helper 并传入上下文中真实只读视图的地址。任何入队、出队、Clear、Dispose、Clone、快照、复制或其他实例调用报 NT047，内联 out 声明同样拒绝；AutoSIMD.Enabled 保留 C++ 后端。视图不提供写入或 SPSC 原生互操作，宿主须在对应 Job 期间停止修改队列。

C++ 与 ISPC 静态方法参数支持五类资源容器只读查询以及 `NativeList<T>` 的索引、`Length`、`Capacity`、`Resize`：`NativeReference<T>` 使用元素指针；`NativeHashMap` / `NativeHashSet` / `NativeQueue` / `NativeRingQueue` 的静态参数以托管容器地址传入（值或 `in`），分别由 `MakeNativeHashMapViewFromManaged`、`MakeNativeHashSetViewFromManaged`、`MakeNativeQueueViewFromManaged`、`MakeNativeRingQueueViewFromManaged` 构造局部只读视图，ISPC 额外生成按方法/字段唯一的只读 helper。`UseISPC_MT` 的 `void` 静态方法使用 `_mt` 后缀的 helper 定义，避免与同一方法的普通 wrapper 在原生链接时出现重复符号。资源容器返回类型和 `ref`/`out` 资源容器参数报 NT049。队列 helper 按 `NativeQueue<float>` 与 `NativeRingQueue<long>` 验证非 `int` 元素类型。

用户自定义静态 helper 调用的资源容器实参尚未提供跨函数传递 ABI；生成器输出 `__ENTJOY_UNSUPPORTED_EXPR__ContainerArgument`，由原生构建标记扫描拒绝，不生成错误指针或错误视图。受支持入口是托管侧直接调用导出静态函数，以及 Job 字段读取。

`NativeList<T>` 的托管方法在 C++ 中映射到共享 32 字节 `UnsafeList<T>` 控制块的 `Add` / `Insert` / `RemoveAt` / `RemoveAtSwapBack` / `Clear` / `Resize` / `EnsureCapacity` / `TrimExcess` / `GetUnsafePtr`；属性 `Length` / `Capacity` 与索引器可用，`Dispose` / `AsArray` / `AsSpan` / `AsReadOnlySpan` / `GetListData` / `IsCreated` 报 NT048。`UnsafeList<T>` 本身不能作为原生 job 字段、参数或局部（NT051），请改用 `NativeList<T>`。原生扩容按同一公式更新指针、容量与 BufferVersion，原地操作不改版本；扩容申请按 `alignof(T)` 对齐并保存分配器返回的 owner token（回调带 `alignment` 与 token，ABI 7），释放旧缓冲区时回传 token。非法索引、负长度、溢出、分配器回调缺失或分配失败的 C++ 路径 fail-fast 终止进程，不向托管传播异常，也不留下部分提交。原生写入绕过安全句柄，要求单一写者与显式 Job 依赖；它不表示任意并发写安全。

`[NativeTranspile]` 的 `IJobEntity` 可使用 `[QueryAll/Any/None/Changed/Added/Removed/Enabled/Disabled]`；无 `QueryBuilder` 的属性重载保留原生导出（包括 Added/Removed/Disabled），并继续生成显式 `ScheduleManaged` 作为托管适配入口。原生 raw chunk 与 entity-batch 都接受三类结构过滤：托管宿主在提交时把结构事件与启用位计算为完整实体位图，写入 `EntityFilterData.relationshipBits`，并令本次结构 payload 不读取实时启用位图；C++ `EntityMatchMask` 只消费该提交时快照。带结构过滤的原生 payload 为一次提交临时构建，不能跨事件世代缓存；非结构路径保持原有关系掩码与依赖完成后读取启用位的语义。
