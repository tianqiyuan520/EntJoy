# C++ 与 AutoSIMD 转译

C++ 后端按源语句生成标量代码。`AutoSIMD.Enabled` 是 C++ 作业与静态方法的唯一向量化请求：没有版本选择，入口按作业形态自动选择可用的 lowering 策略；不能证明语义等价时生成标量 C++。

所有成功向量化的生成物含 `// AutoSIMD: vectorized`；拒绝时写 `// AutoSIMD: scalar fallback: <原因>`；无候选循环的表达式体 helper 写 `// AutoSIMD: not applicable: <原因>`。覆盖统计区分“向量化 / 标量回退 / 不适用”，不区分内部 lowering 策略。

## 入口与自动选择

| 入口 | 自动尝试 | 拒绝后 |
|---|---|---|
| `IJobParallelFor` / `IJobFor` | 先试 straight-line 批 lowering，拒绝后试 control-flow 批 lowering（`while`/`do` 等） | 标量并写回退原因 |
| `IJob` 的整段数据并行循环或 Block/`if` 分支/外层 `for`、`while`、`do` 体内局部循环、普通 `IJobChunk` | control-flow / Chunk lowering | 标量并写回退原因 |
| `[NativeTranspile]` 静态方法 | 对候选循环子树检查标量数学门（含被调静态辅助方法），再尝试静态整数求和归约、straight-line 静态循环、control-flow 静态/局部循环 | 标量并写回退原因；无候选循环的表达式体 helper 标为 not applicable |

`IJobEntity` 的 AutoSIMD 请求和显式读取 `ChunkEnabledMask` 的 `IJobChunk` 组合报告 NT031，使用标量入口。内部策略包括 `src/NativeTranspiler/Analyzer/Simd/` 的结构化直线 lowering、控制流/循环 lowering、Chunk 适配与 `CppStaticSumGenerator` 静态整数归约；它们共用 AutoSIMD 入口与 provenance，不是版本。

## 执行与数值规则

- C++ job 的上下文 ABI 位于同目录私有 `<job>.abi.inl`：其中包含 `entjoy_generated::job_<Type>_<stableHash>` 命名空间、`Context` 结构体和布局 `static_assert`；主 `.cpp` 只 include 后用短别名引用。`.abi.inl` 带 `#pragma once`，由生成器自动清理，不是独立编译单元；ISPC wrapper 仍使用内联 context。
- 多数组运行时 guard 使用 `EntJoy::Simd::AutoSimd::ranges_disjoint(...)`；同元素类型且索引表达式完全相同（含相同偏移或跨步）的数组对使用 `ranges_disjoint_or_same_view(...)`，区间不相交或两个 view 完全相同时才进入向量循环，不同索引表达式和混合元素类型仍要求严格不相交；数据并行/control-flow 与静态 straight-line 多数组循环（含跨步循环）共享 `SimdIndexExpression.IsInjectiveCounterIndex` 判定，只读数组对不生成互斥 guard。helper 定义在 `NativeAutoSimdSupport.h`；数据并行/批回退循环的临时变量使用 `simdBegin`、`simdEnd`、`vectorEnd`、`arraysDisjoint`、`simdOffset`、`laneBase`、`simdIndex` 等语义名；straight-line 批/静态循环使用 `autosimdFullWidth`、`autosimdVectorEnd`、`autosimdLaneBase`、`autosimdOffset`。
- 普通 C++ 入口保留源循环顺序、值拷贝和字段回写。索引入口 `return` 结束当前索引；批适配器中的 `return` 只结束当前 Chunk。
- `IJob` 的 Execute 递归扫描 Block、`if`/`else`、`switch` section、`unchecked`/`unsafe` 块、`foreach` over `NativeArray` 以及未命中向量化的外层 `for`/`while`/`do` 体：逐个 `for` 独立做数据并行/别名/依赖判定，命中的循环单独向量化并包在独立作用域内，周围语句和未命中分支保持标量；循环前声明的 uniform 标量和外层标量 `for` 归纳变量可进入向量体。静态 `void` 方法同样递归扫描局部循环。`try`/`lock`/`using` 仍缺标量 C++ 翻译；`NativeList` 仍无枚举器；候选循环仍仅限 `for`。
- 候选循环的 fallible math（含同程序集静态辅助方法调用）按候选循环子树判定：标量兄弟语句的可抛出数学调用不阻止干净局部循环；候选循环内部有 fallible math 时保持标量且不生成不支持标记。直接 `Math.Sign(float/doubleArray[i])` 的静态 straight-line、批入口、IJob、Chunk 源使用 NaN 预扫描，发现 NaN 时整循环/整个入口回退标量，保持逐项写入与 `ArithmeticException` 顺序；直接 `Math.Abs` 的 sbyte/short/int32 数组元素（IJob/批字段及 Chunk 组件有符号整数叶字段）在批入口、IJob、Chunk 按各自 MinValue 预扫描，静态 straight-line 只接受 int32 数组元素，命中时回退标量并保持溢出异常与部分写入顺序；入口守卫计划按调用组合多个直接类型与 uniform 运行时检查，以独立标志和合取条件共同生效，间接调用仍按共享门禁回退标量，静态 straight-line 的窄数组元素及 long/decimal 保持标量。批入口、IJob、Chunk 与静态方法的 `Math.Clamp` 只读 uniform job 字段/静态值参数 min/max（或常量）先校验 min<=max，`MathF.Round(float,int)` 的只读 uniform digits（或有效常量）先校验 float 0..6 / double 0..15，失败时整入口回退标量；运行期 MidpointRounding mode 的只读 uniform 字段/静态值参数（含整数源显式枚举转换）先校验 0..4，并与 digits、Clamp 边界及直接预扫描同入口合取；varying/数组边界、单赋值只读局部别名归一到只读字段/静态参数；被改写局部别名、varying/数组边界及其它非常量别名保持标量。`IJobParallelFor`/`IJobFor` 批入口仍按整个方法体候选，整方法含其它 fallible math 时写 `AutoSIMD: scalar fallback: fallible math requires scalar execution`；ISPC 保留整方法门禁。
- Chunk 结构体副本在写回同一列前，对同一列的再次纯读取仍看到原始列值；根副本与别名使用独立字段槽位，别名在声明时快照，根/别名本地修改互不污染。普通词法块、多 declarator、别名链与同声明多个副本均按局部符号拆解；跨组件或别名写回按结构体符号物化并提交全部实例字段，字段类型不能编码时整体回退标量。索引局部可按顺序仿射改写（`idx = i + c`、`idx += c`、`idx++/--`），条件/内层循环中改写则回退。Chunk 嵌套结构体字段只读链（如 `links[i].Target.TargetId`）按叶字段和最外层结构体 stride 发射词 gather；链上写、整结构体读取或不支持的叶字段保持标量。通用 control-flow 的 struct-local 字段改写只在同一 NativeArray/索引、无提前退出与嵌套循环、单次最终写回的 copy 形态放行；其余形态保持标量。Chunk 与通用多 `return` 循环中出现多个独立 int/uint/float/double 整列写入时，各写入独立 staged 变量并延迟到最早返回 lane（含）前提交；写后读通过 staged 值 blend 支持（直接计数器索引），同列多个简单整列写入按源码顺序依次 staged 并在读取时顺序 blend；支持的复合赋值（int：`+=` `-=` `*=` `/=` `&=` `|=` `^=` `%=` `<<=` `>>=` `>>>=`；float：`+=` `-=` `*=` `/=` `%=`；double：`+=` `-=` `*=` `/=`；`<<=`/`>>=`/`>>>=` 均支持任意 RHS）同样 staged，语句形式 `++`/`--` 以及 staged Chunk 整列上作为值使用的 prefix/postfix 自增/自减同样 staged；其它非局部自增作为值仍按通用门禁回退，不支持的复合赋值、非 int/float 或 struct copy 写回保持标量。
- `float2` / `int2` / `uint2` 在 C++ 侧使用公有字段 `x`、`y`，与 C# 字段布局一致；标量与 SIMD 生成统一发射 `.x/.y`，读写、复合赋值和取引用遵循 C++ 公共字段左值语义。
- 字段、参数、局部变量按 Roslyn 符号绑定；同名局部变量保持局部含义，`this.Field` 访问 Job 字段。Chunk 改写节点通过 `SourceSyntax` 来源注解查询原树符号、类型和循环控制。
- C++ 上下文以类型化引用绑定；单 IJob、批处理与 Chunk 适配器的标量字段直接使用该引用，局部同名遮蔽下的 `this.Field` 也直接使用该引用，不再生成字段指针中转；编排按源码标识符选择无碰撞的上下文变量名，标量按值与引用快照规则保留，ISPC 后端仍使用原有指针绑定。
- C++ job context 的 NativeArray 槽位使用 `EntJoy::Collections::NativeArrayView<T>`（`Data` / `Length`），C# 写入侧仍按指针对与长度写入；静态断言核对 `Context` 偏移与 `Length` 偏移，ISPC context 保持原始双字段布局。
- C++ job 生成体用 `auto& <前缀><字段> = <上下文>.<字段>` 绑定数组视图，访问统一写 `.Data` / `.Length`；编排按编译单元源码标识符选择无碰撞的视图前缀。静态方法参数仍是 `T* ..._ptr, int ..._length` ABI。
- 标量 C++ 的算术、取负、自增自减和复合赋值按 C# 运算符直接转译；`long` 使用 `long long`，字面量使用 `LL/ULL`。生成目标启用 `-fwrapv`；混合 `int/uint` 运算显式提升到 C# 结果位宽。带副作用的赋值先确定左值并读取旧值，再求右值，各求值一次。
- AutoSIMD 的 float `%` 使用 `entjoy_simd_fmod`/标量 `std::fmod`；`uint` 右移按逻辑移位，标量左侧 `%`/移位先广播为向量；混合 `int/uint` 运算提升为 64 位时整体回退标量。屏蔽 gather 只读取活动 lane，非活动 lane 的除数在除法/取模前替换为安全非零值。
- 整数 `/`、`%` 的 C++ 标量翻译（含 AutoSIMD 标量回退、余量与 C++ 静态翻译）调用 `EntJoy::Arithmetic::Divide`/`Remainder`：除数为 0 抛 `DivideByZero`，有符号最小值除 -1 抛 `Overflow`，由作业错误通道在 `Complete()` 处映射为 `DivideByZeroException` / `OverflowException`。AutoSIMD 只对可证明安全的编译期常量除数保持向量化（非零，有符号且不为 -1）；其余整数除法形状整体退回带守卫的标量路径，不生成无检查的向量除法。`ISPC` 后端不在此守卫范围内，整数 `/`、`%` 仍按宿主算术语义执行。
- AutoSIMD 的 varying `bool` 存为 0/1 整数向量；条件使用 `simd_mask`，两种表示在消费位置转换。逻辑与条件不依赖生成文本中的某个名字。条件取反直接反转最终掩码；浮点条件保留比较与掩码选择，NaN、相等值和符号零按源分支选择。
- 每条数组写入使用所在语句的活动掩码；同一函数中的其它写入保留各自条件与顺序。标量余量复用 C++ 语句翻译。
- `AutoSIMD.Enabled` 的向量体按所选 `MathPrecision` 档及具体函数映射到 `EntJoy::Mathematics::Simd` 或运行时 helper；标量余量/回退保持同一数学规则。带失败边界的数学调用通过原生执行错误通道传回托管异常。有限 `float2` 的长度与归一化使用双精度中间量。
- 连续 `float2/int2/uint2` pair 支持局部/字段、gather/scatter、分量、转换、同类算术、与标量混合的已测运算及数学 helper；C# `Mathematics` 的 pair 运算符已有 C++ 镜像：`float2` 的 `%`/`%=`/`++`/`--`，`int2` 的 `/`、`%`、一元 `+`、`*=/=/%=(pair|scalar)`/`++`/`--`，`uint2` 的 `/`、`%`、`+=/-=/*=/*=(uint)/=/=/%`/`++`/`--`，以及 `math.asuint(float|float2)`（`NativeApiSurface` 已映射 `EntJoy.Mathematics.math.asuint`，C++ `NativeMath.h` 提供实现）。`math.hash(float2/int2)` 已映射到 `NativeMath.h` 的 C++ 镜像（含 `hashFloatToUint`），含 varying 实参调用按标量回退，不进入向量化。pair 与标量混合的其它未测形态仍按门禁回退标量。顶层 word-aligned 结构体数组元素局部按字段偏移拆成 int/uint/float 词 gather；顶层 `NativeArray.GetUnsafePtr()` 标量指针局部作为数组 gather 视图。
- 循环支持常量步长固定循环展开、uniform runtime-bound 循环、varying-bound mask loop、varying break/continue/return 的逐 lane 屏蔽、动态边界与活动 mask 重算；`?:`、`&&`、`||` 及 masked 分支的 RHS/index 使用活动 mask，masked gather 只读取活动 lane，整数除法/取模对非活跃 lane 使用安全除数，if/else 局部更新用嵌套 select 保持非活跃 lane 旧值。`unchecked(expr)` 透明降低；int/uint 向量 `~` 使用 xor -1。
- 静态方法支持字面量正步长 `i += c` 的仿射索引、`<`/`<=` int 参数界限、块体和固定内循环；多 NativeArray 在运行时按 `uint64_t` 区间检查两两不相交，重叠时执行原标量循环。静态整数数组求和走向量累加、`hsum` 横向归约与标量余量。
- overlap-tail 只对独立连续向量写入启用：满宽写完后重算最后一个满宽向量，并用已处理 lane 掩码避免重复写；读改写、含 mask/循环/分支/局部副作用的形态保留标量余数。

## 当前覆盖与标量边界

Release fixture（**修复前基线**，2026-12-31 16:59，`artifacts/autosimd-stats-20261231.log` / `autosimd-coverage-20261231.log`；最终树未重跑覆盖统计，最终树 Debug 全量 **860/860**，`verify-nt-full-5.log`）：206 个 `AutoSIMD.Enabled` 任务中 **196 个向量化、10 个标量回退**（包括故意验证跨索引递推的 `AutoSimdScalarFallbackJob`、别名/非单射写、混合 `int/uint` 64 位提升、`long`/`nint` 局部、数组或字段与 `NativeReference` 读回退形态）；44 个静态方法中 **43 个向量化、1 个 not applicable（`CheckedRound`）**。直接 `Math.Abs` 的 sbyte/short/int32 在批入口、IJob、Chunk 直接数组元素及 int32 静态 straight-line 上按各自 MinValue 预扫描向量化，命中时回退标量；批/IJob/Chunk 与静态方法的 uniform 运行时 Clamp 边界、Round digits 与 MidpointRounding mode 在入口校验通过时向量化，失败时整入口回退标量；同一入口的多个直接预扫描与运行时校验按合取条件共同生效，失败时整入口回退标量。覆盖按统一 provenance 统计，不区分内部策略；名单与回退原因由 `tools/NativeTranspilerFixture/simd-coverage.ps1` 与 `simd-ir-stats.ps1` 输出。通用 control-flow 向量循环体与 Chunk 向量体支持 uniform/varying `switch`（selector 包含 int/uint/bool、底层 int/uint 的 enum 与窄整数；常量/关系/类型/声明模式、guard、非空 section、无 fallthrough，uint 关系比较使用无符号掩码；switch-local `break` 含顶层/嵌套/条件与非终态 break 后不可达语句截断；Chunk 循环内的 varying 列/局部选择子同样向量化）与单个或多个 void `return;` 的 early-return 前缀终止；IJob、静态方法 sole loop 与 Chunk 共用 int/uint/float/double 列/字段及同型 struct 整元素/字段 `=` copy staged 写回（uint 以位模式存入 `simd_value<int>`，支持 `=`、`+=` `-=` `*=` `/=` `&=` `|=` `^=` `%=` `<<=` `>>=` `>>>=`（`>>=` 逻辑移位，`/=`/`%=` 用无符号除模 helper）与自增自减；byte/sbyte/short/ushort/char 以 `simd_trunc_u8/s8/u16/s16` 归一化 staged 值，`bool` 以 0/1 存入 `simd_value<int>` 并支持 `=`、`|=`、`&=`、`^=`；基础数值字段及独立语句 `++`/`--` 支持 `=` 与对应复合赋值（float `%=` 用 fmod，double `%=` 走 std::fmod，uint `>>=` 用逻辑右移、`/=`/`%=` 用无符号除模 helper），基础数值/窄整数/bool 字段支持 `=`、复合赋值与前缀/后缀 `++`/`--`（独立语句及作为值返回截断后的旧/新值；窄/bool 经 `entjoy_gather_field` 宽化读取）；同计数器字段写后读/多次写入按顺序 staged blend；纯数值 switch 表达式（int/uint/bool/enum/窄整数 selector，常量/关系/类型/discard 及 and/or/not/括号模式、可选 when，带无 guard discard 臂或 bool true/false（含 and/or/not/括号组合、and 链受约束声明/类型模式及三值短路覆盖全集）、整数型 selector（含 char）的关系/常量/and/or/not 及 and 链一个或多个声明模式区间并集覆盖完整值域（如 >c/<=c、多段区间或 int y and >=0 / <0）、同类型无约束 declaration/type 穷尽臂）生成掩码 blend 临时值，标量余量生成 if 链 lambda（支持 int/uint/窄整数/bool/float/double 结果与臂内映射系统 Math/MathF 纯调用及 EntJoy.Mathematics.math 已映射纯调用（uniform 标量参数随 varying 调用广播为对应 simd_value）；系统 Math.Min/Max/Clamp 混合 varying/uniform 参数广播为 SIMD 向量，并支持 uint 与 byte/sbyte/short/ushort 的 Min/Max/Clamp（uint 无符号比较，非 int 整数标量 Clamp 用校验 lambda 保持 ExecutionError 语义；Math.Sign 支持 sbyte/short 非抛整数重载（归一化 int 符号 blend），`MathF.Round` digits/mode/三参数与 `Floor/Ceiling/Truncate` 的 varying 输入按 lane 经 `map_simd_float` 映射）；支持与 selector 同类型的一个或多个声明模式（and 链内声明、discard、when 守卫与结果引用））；通用 IJob/静态方法支持循环前的显式指针局部前导（`T* p = (T*)array.GetUnsafePtr()`，含自定义结构体指针），前导保留在向量循环前，缓冲/别名守卫回溯到源 NativeArray，字段访问使用结构体 gather 与 staged 标量写入；多 return 下全部写入按最早返回 lane 提交）。其它 `switch` 与复杂 copy 形态保持标量；外围循环 `continue`（含 uniform/varying `switch` 内）按每轮 skip mask 向量化。

以下形态生成语义正确的标量 C++，不应假设有向量收益：

- 未实现的数学函数或混合数值类型（例如部分 double 取整/舍入与部分未后缀 double 字面量混合）以及标量-only 数学调用；`Math.Sign` 的 int 向量已支持，float/double `Sign` 在静态 straight-line、批入口、IJob、Chunk 直接数组源上以 NaN 预扫描向量化，double/float `IEEERemainder` 已支持，直接 `Math.Abs` 的 sbyte/short/int32 经各自 MinValue 预扫描支持（静态 straight-line 限 int32），uniform 运行时 Clamp 边界与 Round digits 经入口校验支持（运行时 mode、varying/数组边界与实例局部别名参数仍标量）；
- 未接通的 pair 混合运算或组件写回；`math.hash(float2/int2)` 已有 C++ 镜像（含 `hashFloatToUint`），含 varying 实参调用按标量回退（未向量化）；
- 未覆盖的复合控制流（如 masked loop 内的多语句 `else`、嵌套 varying-bound 循环）或不能满足循环/别名/每次迭代依赖安全条件的形态；
- 含跨迭代依赖、共享元素副作用、标量索引但无法按数据并行循环规范化的循环；
- varying switch 的未支持形态：selector 不是 int/uint/bool、底层为 int/uint 的 enum 或 byte/sbyte/short/ushort/char 窄整数、空 section、fallthrough，或递归/其它复杂模式 case（C# 在 `not`/`or` 内声明变量报 CS8780）；窄整数 selector 按 int32 lane 处理；常量模式、关系模式（`<`、`<=`、`>`、`>=`）、精确 selector 类型或 `object` 的类型模式（`TypePatternSyntax`）、`and`/`or`/`not`/括号组合及 `when` guard 支持向量化；switch-local `break`（含嵌套/条件）按最近循环/`switch` 目标退出，非终态 `break` 后的不可达语句不生成；varying switch 内被写入的局部变量即使只赋常量也会提升为 varying；
- uniform selector 的 pattern switch 在 guard uniform 时以标量 if/else 链生成，guard varying 时以 broadcast selector 的掩码链生成；uniform selector 的一个或多个同类型/`_` 声明模式（也可在 `and` 链中与其它模式组合）通过 C++ if-init 绑定选择子，变量在 guard 与 section 共享；varying selector 的一个或多个同类型/`_` 声明模式（可带 varying `when`，也可在 `and` 链中组合）把模式变量映射到 selector lane 值并参与掩码链。
- 数据并行 early-return 循环中存在其它非 int/uint/byte/sbyte/short/ushort/char/float/double 列或复杂 bool 表达式、复杂来源、不同索引字段读写或有后续依赖的 struct copy 写回、其它非局部自增作为值等需要完整事务化的列写入形态；同型 struct 的整元素/字段 `=` copy 可由同索引 NativeArray 元素或同型字段作来源进入 staged 写回（Chunk 按列/字段依赖校验，通用循环对目标同数组后续访问保守回退）；复杂 switch 表达式（模式变量绑定、无 guard discard 且非可证明穷尽、赋值/自增/未映射调用/嵌套结果）与非字段宽指针解引用回退标量；静态 `CheckedRound` 是无数组、无循环的标量数学 helper（无数据并行维度，标为 not applicable）；
- `IJobEntity` 的 AutoSIMD 请求与 `IJobChunk` 显式 `ChunkEnabledMask` 组合（NT031）。

## 重构收口状态

- AutoSIMD 数据并行循环的边界、存储读写、索引关系、guard 义务、批入口控制转移与 job 状态写入由共享源级模型给出；`DataParallelLoop` 仅保留为 ISPC 兼容外壳，静态 straight-line 不独立扫描数组别名。
- Chunk 的列身份、字段路径、读写、副本/别名版本与索引事实由 `SimdChunkModel` 提供；列、参数、计数器和副本按符号绑定。支持带符号常量起点、缩短范围、只读组件混合固定偏移、写入组件统一偏移、顺序仿射索引改写、普通词法块循环、同声明多副本、任意别名链独立快照、全字段提交与跨组件/别名写回。
- `SimdMathCapabilities` 集中数学映射、可向量化函数名、varying 参数类型、可抛性与精度核名；`SystemMathCall`、`SimdVectorizability`、straight-line、变量分析和 control-flow 发射均按绑定符号/接收者类型和能力表分类，不再维护彼此矛盾的标识符名单。
- `SimdControlFlowGenerator` 是通用表达式后端，`SimdStraightLine` 是内部快速编码路径；两者共享源级合法性与数学能力规则，不能编码的形态通过不支持标记或显式拒绝整体回退标量。字段类型、switch、内层循环、分支内索引改写和未映射调用均保持完整回退，不生成半截向量代码。
- straight-line 只保留 typed IR、校验与 C++ 打印；共享事实由 `SimdLoopModel` / `SimdChunkModel` / `SimdMathCapabilities` 提供。
- 保留的安全边界：条件/内层循环内改写索引、非普通词法块的控制流位置、整值逃逸、不可编码字段类型或未映射调用继续走标量。直接 float/double `Sign` 的 NaN 预扫描、直接 sbyte/short/int32 `Abs` 的 MinValue 预扫描与 uniform 运行时 Clamp/Round 校验由可组合入口守卫计划共同管理，同一入口可同时使用多类检查并按合取条件进入向量路径；经辅助方法间接调用、静态 straight-line 窄数组 Abs、单赋值只读局部别名归一到只读字段/静态参数；被改写局部别名、varying/数组边界及其它非常量别名仍回退标量。
- 生成路径不在 C++/ISPC 文本上做形态匹配或替换：Chunk scalar remainder 通过结构化翻译参数指定循环变量、起点和计数变量；return 在翻译到目标语句时按 chunk/batch/lane 上下文输出 `goto`/`break`/拒绝标记；结构体字段 gather 分量由 AST 分量 helper 按指针偏移直接生成；向量化调用按绑定方法符号分类，hoist/pair 接收者按原始 AST 与语义类型判断，内联逐 lane 循环由发射点显式标记格式化。Chunk 摊平槽文本后处理、未使用 mask 文本清理、循环乘数/条件 broadcast 文本 hoist、生成表达式形态解析均已移除。
- AutoSIMD 变量分析与 straight-line 局部分析以 Roslyn 声明符号绑定规范名，表达式读取先按符号命中；Chunk 元素别名、根/副本声明、实体循环与 `chunk.Count` 重写、C++ uniform 候选和间接写检查按原符号或来源标注匹配。外部 .NET/EntJoy API 由 `NativeApiSurface` 按绑定方法/属性符号与元数据身份识别。源码变量可任意改名，不要求 `i`、`index`、`length` 等命名；固定 API 成员名（如 `NativeArray.Length`、`Span.Length`）属于外部符号契约。生成名映射仍保存规范字符串用于输出 C++，语义判断不依赖用户选择的名字。

## 验证

```powershell
dotnet test tests/NativeTranspiler.Tests/NativeTranspiler.Tests.csproj -c Debug --no-restore
dotnet build tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Debug --no-restore --no-incremental -m:1 -p:UseSharedCompilation=false
dotnet run --project tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Debug --no-restore --no-build
powershell -NoProfile -File tools/NativeTranspilerFixture/simd-ir-stats.ps1 -Configuration Debug
powershell -NoProfile -File tools/NativeTranspilerFixture/simd-coverage.ps1 -Configuration Debug
dotnet build samples/EntJoySample/EntJoySample.csproj -c Release --no-restore -m:1
powershell -NoProfile -File tools/perf-guard/perf-guard.ps1
```

数值与特殊值语义由 `NativeSIMD_math.h` 的标量/向量共用实现及 fixture 的原生运行比对保证；新增向量化形态必须同时补单元测试、真实原生编译/运行对照和相应断言。`simd-ir-stats.ps1`、`simd-coverage.ps1` 只报告覆盖、标量回退与 not applicable，不代表数值正确性或性能。当前实现说明与交接见 [AutoSIMD 设计](AutoSIMD-Design.md) 与 [AutoSIMD 交接](AutoSIMD-Implementation-Handoff.md)；各 AutoSIMD 入口的泛化必要性、语义边界与优先级见 [AutoSIMD 泛化审计](AutoSIMD-Generalization-Audit.md)。
