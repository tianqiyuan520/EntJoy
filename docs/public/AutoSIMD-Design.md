# AutoSIMD 实现与设计

## 一个公开能力

AutoSIMD 是 NativeTranspiler 对 C++ 作业的可选向量化能力。对外只有 `[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]` 一个请求，没有版本、策略或实验开关。`AutoSIMD.Enabled` 是请求，不保证出现向量代码；没有可证明安全的向量形态时生成语义正确的标量 C++。

内部的 straight-line、control-flow 与静态整数归约是实现策略，不是 AutoSIMD 的版本。入口按作业形态自动选择可用策略；调用者不选择，也不暴露策略统计。所有向量化成功产物使用同一 provenance 标记 `// AutoSIMD: vectorized`，批入口拒绝说明使用 `// AutoSIMD: scalar fallback: <原因>`。

设计不变量：

- 语义优先：不能证明保持 C# 逐索引语义（循环携带依赖、别名、共享写入、复杂控制流、未验证数学近似）就不接管。
- 类型与 lane 在 lowering 时明确；mask、布尔值、pair 与标量广播不能靠输出文本猜。
- 失败必须整体回退，不把半截 IR 交给打印器，不通过放宽 validator 或删除别名/依赖检查来扩大覆盖。
- 每个受理形态有明确归属与自动选择规则，并同时有单测、真实 C++ 编译、原生数值对照与覆盖标记。

## 当前重构结果

实现由共享源级事实与能力表驱动，分为四个职责层：

1. **共享源级模型**：从 `SemanticModel` 为每个候选生成与 emitter 无关的循环/读写/依赖事实。`SimdLoopModel`、`SimdSourceFacts` 与 `SimdChunkModel` 描述循环边界、控制流/批入口归属、数组/Chunk 列/指针视图的稳定存储身份、uniform/varying 值与局部结构体副本版本、有序读写、调用副作用、索引仿射与 guard 义务；模型不以 C++ 名称、`.Data`/`_ptr` 或 guard 文本为键。
2. **共享语义准入**：候选是否向量化及 guard 义务由共享模型和合法性规则决定；`SimdStraightLine*` 是内部快速编码路径，其 typed IR 是 lane 决策后的 lowering IR；`SimdControlFlowGenerator` 是通用表达式后端。两者只编码已合法形态，不能编码时整体回退标量。
3. **Chunk 自动判断**：Chunk 列、字段路径、局部副本版本、索引流与能力事实均由模型/能力表提供；`CanVectorizeChunkEntityLoop` 与 `ChunkCopiesHaveIsolatedStorage` 已移除。普通词法块、多 declarator、别名链、独立槽位与全字段提交按源级事实处理；条件/内层循环内索引改写、整值逃逸、不可编码字段或未映射调用保守回退标量。
4. **数学能力与 emitter 收敛**：`SimdMathCapabilities` 集中数学映射、可向量化函数名、varying 参数类型、可抛性、精度核名与类型识别；straight-line、控制流、变量分析、向量化判定和 `SystemMathCall` 均按绑定符号/接收者类型调用共享表，不再维护冲突的文本名单。

各层在无法证明安全或无法编码时统一回退标量并保持 provenance；具体边界见 `AutoSIMD-Implementation-Handoff.md` 第 7 节。

`SimdLoopModel` 给出 AutoSIMD 数据并行循环的边界、存储读写、索引关系和别名 guard 义务；`SimdSourceFacts` 给出批入口的控制转移与 job 状态写入事实；`DataParallelLoop` 仅保留为 ISPC 兼容外壳。`SimdChunkModel` 接管 Chunk 列、字段路径、状态化索引改写与副本/别名事实，组件列按 `ILocalSymbol`、chunk 参数按 `IParameterSymbol` 绑定，范围由相对实体数量的常量偏移与比较关系归一化，支持带符号常量起点、缩短范围、只读混合固定偏移和写入统一偏移。普通嵌套块、同声明多 declarator、任意别名链均拆成独立字段槽位；跨组件/别名写回按结构体符号提交全部实例字段，源列同列根副本只物化访问字段。`SimdMathCapabilities` 集中数学映射、函数名、varying 参数、可抛性与精度核名；`SimdControlFlowGenerator` 是通用后端，`SimdStraightLine` 是共享规则下的内部快速路径。控制流/分支内索引改写、未映射调用、不可编码字段类型和整值逃逸仍按设计回退标量。

表达式与控制流发射直接生成目标代码，不解析生成文本做形态分类或替换：Chunk remainder/返回语义由 AST 翻译钩子按循环符号和返回上下文输出；mask 临时量、条件 broadcast hoist 与循环乘数 hoist 不做源码正则清理；字段分量 gather 由 AST 分量 helper 按结构体指针偏移构造；向量化调用按绑定方法符号分类；hoist/pair 接收者按 AST 与语义类型判断；内联逐 lane 循环由发射点显式标记格式化；数值字面量由 Roslyn token 值与 `FormatToken` 归一化。`SimdVariableAnalyzer` 与 straight-line 为参数/局部声明建立 `ISymbol → canonical name` 绑定，表达式与声明读取优先按绑定符号查找；Chunk 数组元素别名、根/副本声明、实体循环和 `chunk.Count` 重写按原符号或来源标注匹配；C++/ISPC Chunk 数组局部与 `Length` 别名、C++ 指针/值参数、NativeArray/NativeList 字段和实体引用参数以 `ISymbol` 分类；C++ uniform 候选集合直接以 `ISymbol` 为键。外部 .NET/EntJoy API 由 `NativeApiSurface` 按 Roslyn 属性/方法符号识别，源码局部命名不参与 API 分类；Analyzer 不再直接调用 `StartsWith/EndsWith/IndexOf/LastIndexOf`，仅处理文本协议/拼写的字符扫描集中在 `TextScan`，路径/哈希/命名空间格式化与最终输出诊断保留。

## 入口选择顺序

| 入口 | 自动尝试的 lowering 策略 | 拒绝后 |
|---|---|---|
| `IJobParallelFor` / `IJobFor` 批函数 | 先试 straight-line 批 lowering；拒绝后试 control-flow 批 lowering（`while`/`do` 等） | 标量，并写 `AutoSIMD: scalar fallback` 说明 |
| `IJob` | 逐循环 control-flow lowering：整段循环，或 Block/`if` 分支/外层 `for`、`while`、`do` 体内的数据并行循环 | 标量，并写 `AutoSIMD: scalar fallback` 说明 |
| `IJobChunk` | Chunk-aware control-flow lowering（含拷贝隔离、结构体字段链、early-return 前缀终止） | 标量，并写 `AutoSIMD: scalar fallback` 说明 |
| 静态方法 | 对候选循环检查 `SystemMathCall.RequiresScalar`（含被调静态辅助方法）；再依次尝试静态整数求和归约、straight-line 静态循环、control-flow 静态/局部循环 | 标量并写原因；无候选循环的表达式体 helper 标为 `AutoSIMD: not applicable` |

`AutoSIMD.Enabled` 的入口、状态与时标统一；`IJobEntity`、显式读取 `ChunkEnabledMask` 的 `IJobChunk` 等不支持组合仍通过 NT031 使用标量入口。

## 实现策略

### straight-line lowering

`src/NativeTranspiler/Analyzer/Simd/StraightLine/` 中的结构化 lowering 是内部策略实现；它负责批函数的逐元素直线体、结构化分支/循环与静态 NativeArray 循环：

- `SimdStraightLinePipeline` 串起 `SimdStraightLine`、`SimdStraightLineValidator` 与 `SimdStraightLineCppPrinter`；共享源级事实由 `SimdLoopModel` / `SimdChunkModel` / `SimdMathCapabilities` 提供。
- 静态入口接受字面量起点、`<`/`<=` int 参数界限、`i++` 或正常量 `i += step` 的升序循环；循环变量重写为 `index * step + start`，块体展平。
- 单数组静态循环要求纯填充；多数组按 `uint64_t` 区间做运行时两两不相交检查，重叠时执行原标量循环。
- 固定内循环展开后保留外层局部的向量提升类型；有循环携带依赖、共享写入或未证明内存安全时整体拒绝。
- `SimdStraightLineOuterGenerator` 包装满宽批循环与标量余量；对独立写入且无读取别名的直线向量写启用 overlap-tail，其它形态保留标量余量。

### control-flow lowering

`src/NativeTranspiler/Analyzer/Simd/` 的控制流/循环/内存策略负责 `IJob`、普通 `IJobChunk` 与静态入口的最后候选：

- `SimdControlFlowGenerator.*` 负责表达式、索引、局部量、内存读写、运算符、存储、分支与调用；`SimdLoopGenerator` / `SimdLoopReduction` 负责循环与归约；`SimdVariableAnalyzer` / `SimdVectorizability` 负责变量与向量化判定。
- `IJob` 的 Execute 递归扫描 Block、`if`/`else` 分支，以及未命中向量化的外层 `for`/`while`/`do` 体；命中的 `for` 按循环粒度向量化并包裹在独立作用域内，周围语句与未命中分支继续标量。局部循环前声明的 uniform 标量可以进入向量体；外层标量 `for` 的归纳变量在内部向量循环中保持 uniform，同名遮蔽时不递归向量化。
- 静态 `void` 方法同样递归扫描 Block/`if` 和外层循环体内的局部 `for`；整个方法不再要求只有一个顶层循环。
- 批函数 straight-line 拒绝后，`TryAppendBatchControlFlowAutoSimd` 用 control-flow lowering 生成满宽向量循环和标量余量；`return` 以 per-lane mask 保留，`throw`/`goto`、非法调用或不支持标记拒绝候选并回到标量。
- Chunk 结构体副本隔离：在写回同一列前，对同一列的再次纯读取仍看到原始列值（例如先修改局部副本、再读取 snapshot）；先写后读、写到列本身或跨列别名仍回退标量。
- Chunk 嵌套结构体字段只读链（如 `links[i].Target.TargetId`）按叶字段类型与最外层结构体 stride 发射词 gather；链上写、整结构体读取或不支持的叶字段回退标量。
- 通用 control-flow 的 struct-local 字段改写仅在“同一 NativeArray 同索引、无提前退出/嵌套循环、单次最终写回”的 copy 形态放行，直接 scatter 后把最终写回视为已提交；其它 copy/alias/早退形态继续回退标量。
- Chunk 与通用数据并行循环（IJob/静态方法 sole loop，一个或多个 void `return;`）中出现多个独立 int/uint/float/double 整列写入（含 return 前后的写回）时，各写入进入独立 staged 变量；同列多个简单整列写入按源码顺序依次 staged 并在读取时顺序 blend；支持的复合赋值（int：`+=` `-=` `*=` `/=` `&=` `|=` `^=` `%=` `<<=` `>>=` `>>>=`；float：`+=` `-=` `*=` `/=` `%=`；double：`+=` `-=` `*=` `/=` `%=`（`simd_value<double>` 的 `%` 走 std::fmod）；`<<=`/`>>=`/`>>>=` 均支持任意 RHS）同样 staged，语句形式 `++`/`--` 以及 staged Chunk 整列上作为值使用的 prefix/postfix 自增/自减同样 staged；其它非局部自增作为值仍按通用门禁回退。`byte`/`sbyte`/`short`/`ushort`/`char` 列 staged 值用 `simd_trunc_u8`/`s8`/`u16`/`s16` 归一化，支持赋值、复合赋值与自增自减，写后读返回归一化元素值；`bool` 列以 0/1 存入 `simd_value<int>`，支持 `=`、`|=`、`&=`、`^=`（条件 RHS 经 mask→0/1 归一化），写后读返回 0/1。基础数值字段（int/uint/float/double）在 Chunk/通用循环 staged 字段写回支持 `=` 与对应复合赋值（float `%=` 用 fmod，uint `>>=` 用逻辑右移、`/=`/`%=` 用无符号除模 helper），以及前缀/后缀 `++`/`--`（独立语句及作为值返回旧/新值）；窄整数/bool 字段支持 `=`、复合赋值与前缀/后缀 `++`/`--`（`entjoy_gather_field` 宽化读取并按类型截断/0-1 归一化，作为值时返回截断后的旧/新值）；同计数器索引的同字段后续读与多次写入按源码顺序 staged blend，不同索引、复杂来源与复杂 struct-local 字段依赖仍回退。数据并行循环内的纯数值 switch 表达式（int/uint/bool/enum/窄整数 selector；常量/关系/类型/discard 与 and/or/not/括号模式、可选 when，要求带无 guard discard 臂，或有可证明穷尽的 arm（`when` guard 语义常量为 `true` 视为无 guard；常量为 `false` 或未知的 arm 不计入覆盖证明）：bool selector 的无 guard 模式覆盖集合并集为全集（常量 true/false、and/or/not/括号组合、and 链内受约束声明/类型模式与三值短路），或整数型 selector（含 16 位无符号 char 值域）的无 guard 关系/常量/and/or/not/括号模式及 and 链内一个或多个声明模式的区间并集覆盖完整值域（如 >c 与 <=c，或多段 <a / >=a and <=b / >b，或 int y and >=0 / int y and <0），或同 selector 类型、无额外模式约束且无 when 的 declaration/type 臂）生成掩码 blend 临时值，标量余量生成立即调用 lambda 的 if 链；支持与 selector 同类型的声明模式变量（and 链内一个或多个同类型声明、discard；可选 when 守卫与结果表达式引用这些变量）；or 内声明、不匹配 selector 的声明、其它复杂模式以及含赋值/自增/未映射调用/嵌套 switch 的结果表达式回退标量；臂内与循环体内系统 Math/MathF 及 EntJoy.Mathematics.math 已映射纯调用支持，后者在存在 varying 参数时把 uniform 标量参数广播为对应 simd_value。通用 IJob/静态方法支持循环前的显式指针局部前导（`T* p = (T*)array.GetUnsafePtr()`，含自定义结构体指针）：前导原样输出在向量循环之前，循环缓冲与别名守卫回溯到源 NativeArray，指针字段经结构体 gather 与 staged 标量写入；非字段宽结构体解引用或非 NativeArray 来源不进入该路径。switch 表达式支持 int/uint/窄整数/bool/float/double 结果、bool/enum/窄整数 selector 与臂内映射系统 Math/MathF 纯调用及 EntJoy.Mathematics.math 已映射纯调用（uniform 标量参数随 varying 调用广播为对应 simd_value）；系统 Math.Min/Max/Clamp 混合 varying/uniform 参数统一广播为 SIMD 向量；Min/Max/Clamp 支持 uint 与 byte/sbyte/short/ushort 窄整数变体（uint 用无符号比较，Clamp 用 simd_lt_u32/simd_gt_u32 掩码，非 int 整数标量余量以校验 lambda 抛 ExecutionError 保持异常语义）；Math.Sign 支持 sbyte/short 非抛整数重载（按归一化 int 值生成 -1/0/1 blend，不再触发可抛性门禁），float/double Sign 仍按 NaN 预扫描。`uint` 列/字段以位模式存入 `simd_value<int>`，支持 `=`、`+=` `-=` `*=` `/=` `&=` `|=` `^=` `%=` `<<=` `>>=` `>>>=`（`>>=` 走逻辑移位，`/=`/`%=` 用无符号除模 helper）与前缀/后缀自增自减。返回掩码确定后只向最早返回 lane（含）之前提交。Chunk 与通用数据并行循环的同型 struct 整元素/字段 `=` copy 以 per-lane 暂存 staged（源为同索引 NativeArray 元素或同型字段，目标数组/字段后续无访问；Chunk 使用列/字段依赖校验，通用 collector 对目标同数组后续访问保守回退）；其余非 int/uint/float/double 或复杂 struct copy 写回仍回退标量；通用多返回循环已接入基本 per-lane struct copy，结构体局部 copy/字段改写与非零字段读依赖仍按各入口校验回退。
- 数据并行循环体内 `continue`（含 uniform/varying `switch` 内，未进入嵌套循环）在通用 IJob/静态 sole loop、局部向量循环与 Chunk 实体循环中按每轮 `__iteration_continue_lanes_*` 累计跳过 lane，屏蔽本轮后续语句但保留其在后续迭代中的活动性；uniform C++ switch 的每个 case section 独立作用域且从外层活动 mask 开始，switch 后恢复并按 continue/returned mask 收敛；标量余量保留原生 `continue`。嵌套循环内的 `continue` 由对应 LoopFrame 处理，通用循环模型仍拒绝把该形态提升到数据并行变换。
- `CppGenerator`、`CppPointerStatementTranslator`、`CppJobGenerator.Entries`、`CppJobGenerator.ChunkAdapters` 与 `CppJobGenerator.ChunkSimd` 是统一 AutoSIMD 入口的 C++ 适配与标量回退层。

### 静态整数求和归约

`CppStaticSumGenerator` 处理单整数数组求和循环（`int sum = 初始值; for (i = 0; i < count; i++) sum += values[i]; return ...`）：满宽度 `simd_value<int>` 向量累加、`hsum` 横向求和、标量余量与原返回表达式。它与其他策略同属 AutoSIMD，不是独立产品版本。

## 生成物结构

- 每个 C++ job 的主 `.cpp` 只保留 include、入口、向量核、标量回退和 adapter；上下文镜像结构体及偏移 `static_assert` 写入同目录的 `<job>.abi.inl`，仅由该 job 的 `.cpp` include。
- context 定义在唯一命名空间 `entjoy_generated::job_<Type>_<stableHash>` 中；hash 由程序集身份 + 完整托管类型名生成。`.cpp` 使用短别名 `__Ctx_<Type>_<hash>` 引用 `::Context`，unity build 中不同 job 不会因同名类型冲突。
- `.abi.inl` 带 `#pragma once`，不是独立编译单元；生成器清理陈旧产物时把 `.inl` 纳入处理，切换 backend 或移除 job 会删除对应文件。ISPC wrapper 仍使用内联匿名 namespace context（名字同样带 hash），暂不拆出 `.abi.inl`。
- 数组别名 guard 统一调用 `EntJoy::Simd::AutoSimd::ranges_disjoint(...)`（定义在 `NativeAutoSimdSupport.h`）；生成体内不再展开 `uint64_t` 地址区间比较。同元素类型且索引表达式完全相同（含相同偏移或跨步）的数组对使用 `ranges_disjoint_or_same_view(...)`：区间不相交或两个 view 完全相同才进入向量循环；不同索引表达式、不同元素类型及其它潜在别名仍要求严格不相交。该判定由 `SimdIndexExpression.IsInjectiveCounterIndex` 共享给数据并行/control-flow 循环与静态 straight-line 多数组循环（含跨步循环）；只读数组对不生成互斥 guard。ISPC 后端仍使用其 `uniform uint64` 内联 guard。
- 数据并行与批回退向量循环使用语义临时名：`simdBegin`、`simdEnd`、`vectorEnd`、`arraysDisjoint`、`simdOffset`、`laneBase`、`simdIndex`、`fullWidth`；名称冲突时由 `Local()` 追加下划线。straight-line 批/静态路径使用 `autosimdFullWidth`、`autosimdVectorEnd`、`autosimdLaneBase`、`autosimdOffset`；Chunk SIMD 使用 `autosimdVectorEnd`、`autosimdLaneBase`、`autosimdOffset`、`autosimdIndex`。
- C++ 上下文绑定使用类型化引用：单 IJob、批处理与 Chunk 适配器的标量字段直接绑定为 `const T X = <ctx>.X`、`const T& X = <ctx>.X` 或 `T& X = <ctx>.X`，不再生成 `X_ptr = &<ctx>->X` 再到 `*X_ptr` 的中转；`this.Field` 在局部同名遮蔽时也直接读 `<ctx>.Field`。编排按编译单元源码标识符选择无碰撞的上下文变量名；标量按值与引用快照规则继续保留，ISPC 后端仍使用原有指针绑定。
- 原生生成 helper 使用 EntJoy 命名空间：原子操作在 `EntJoy::Atomics`，AutoSIMD 数组区间 guard 在 `EntJoy::Simd::AutoSimd`，SIMD 数学内核在 `EntJoy::Mathematics::Simd`；生成代码、测试和文档统一使用这些名称。ISPC 的 `entjoy_atomic_add` 是 ISPC 函数名，不是命名空间。
- 原生 helper 按职责分文件：`NativeAtomics.h`（原子）、`NativeAutoSimdSupport.h`（数组区间 guard）、`NativeInterlockedCompat.h`（跨编译器原子宏）、`NativeSIMD_math.h`（SIMD 数学内核）；`NativeGeneratedSupport.h` 只保留生成物公共前导与 Chunk 上下文 ABI，并 include 上述 helper。
- C++ job context 的 NativeArray 槽位使用 `EntJoy::Collections::NativeArrayView<T>`（`Data` / `Length`），C# 写入侧仍按指针对与长度写入；静态断言核对 Context 偏移与 `Length` 偏移，ISPC context 保持原始双字段布局。
- C++ job 生成体用 `auto& <前缀><字段> = <上下文>.<字段>` 绑定数组视图，数组读写统一使用 `.Data` / `.Length`，不再生成 `_ptr` / `_length` 中转；编排按编译单元源码标识符选择无碰撞的视图前缀与上下文变量名。静态方法参数仍保持 `T* ..._ptr, int ..._length` ABI，ISPC 不变。
- 生成物可读性继续收敛：Chunk 局部/副本临时名使用源码名和 `_2` 冲突后缀，并避开已有局部名，不再带 SpanStart 数字；`UnsafeUtility.ArrayElementAsRef` 对语义上已带类型的指针（NativeArray 字段指针与原始 `T*`）省略重复强转，复杂指针表达式保留括号。
- 数学门禁按候选循环子树判断（`SystemMathCall.RequiresScalar(SyntaxNode, SemanticModel)`，含同程序集静态辅助方法闭包）。C++ `IJob`/静态方法的标量兄弟语句含 fallible math 时，其它干净局部循环仍可向量化；候选循环内部含 fallible math 时该候选保持标量。直接 `Math.Sign(float/doubleArray[i])` 在静态 straight-line、批入口、IJob、Chunk 源使用 NaN 预扫描：发现 NaN 时整循环/整个入口走标量回退，保持逐项写入与 `ArithmeticException` 顺序。其它 fallible math 仍按共享门禁回退标量。`IJobParallelFor`/`IJobFor` 批入口仍以整个方法体为候选，整方法含其它 fallible math 时写 `// AutoSIMD: scalar fallback: fallible math requires scalar execution`。ISPC 目标仍保留整方法 `RequiresScalar` 门禁。

## 候选准入与回退

1. 按入口和顶层形态自动选择 lowering 策略；策略间不重复匹配同一形态。
2. 检查结构（方法/循环/数组/索引）；每个拒绝分支给出明确原因，批入口写入生成物供统计。
3. 类型、lane、mask、数学精度与循环事实必须由 lowering/facts 证明；无法证明时返回标量。
4. 别名或循环依赖无法证明时拒绝；允许的运行时不相交检查必须覆盖所有数组参数对，不满足时执行原始标量循环。
5. straight-line 节点打印前必须通过独立 validator；control-flow lowering 复用现有 legality/validator 路径。
6. 批入口先试 straight-line，再试 control-flow；仍拒绝才标量。静态入口继续下一个候选策略；最终都落到语义等价的标量 C++。

StraightLine 循环索引按“lane 基 + 单循环迭代基”的仿射形式建模：循环计数器表示为 `Start + Step * iteration`，符号身份按循环实例隔离；写索引须在全部 lane（`0..NSIMD_WIDTH-1`）与迭代范围内单射，并且与同存储的其它读/写地址不存在跨 lane 冲突；同一 lane 在不同迭代访问同一地址由顺序循环语义保证，允许重叠。迭代步长与 lane 步长满足 `|iterStep| / gcd(|laneStep|, |iterStep|) >= NSIMD_WIDTH` 时无需上界即可证明；否则必须由循环起点/终点/步长推导出精确常量 trip count 并满足冲突距离条件。无法推导或索引非仿射的循环写回退标量（多写/读写对要求完整证明）；批入口的源级 `SimdBatchDependencies` 尚未接入多基迭代模型，它只对“索引引用祖先循环控制变量（含只读局部别名展开）”的写要求 lane 单射仿射，不满足即回退；不引用循环控制变量的既有 general state 非仿射写按原门禁处理。

## 当前覆盖（Release fixture）

> **口径**：下列 206/196/10、44/43/0/1 为 2026-12-31 16:59 的**修复前基线**（`artifacts/autosimd-stats-20261231.log`、`artifacts/autosimd-coverage-20261231.log`）；当前树 Release 覆盖已重跑，见文末当前树条目。Debug 全量单测 **874/874**（`artifacts/fix-20261231/verify-iter-model-crosslane-full.log`）。StraightLine 的 mask/uniform 循环已接入上述多基迭代偏移与 trip-count 证明；批 control-flow 路径对引用循环控制变量的写要求 lane 单射仿射，否则保守回退。

- 任务 206 个：AutoSIMD **196**、标量 **10**（`AutoSimdScalarFallbackJob`、`AutoSimdAliasLocalJob`、`AutoSimdOverlapWriteJob`、`AutoSimdMixedCompareJob`、`AutoSimdMixedAddJob`、`AutoSimdMixedDivideJob`、`AutoSimdMixedRemainderJob`、`AutoSimdLongLocalJob`、`AutoSimdLongFieldJob`、`NativeReferenceAutoSimdReadJob`）。向量化任务包括批函数（含 straight-line→control-flow 回退）、整段/递归局部循环（含外层标量循环内的局部循环）`IJob`、Chunk（含 uniform job-field switch、varying int/uint switch、范围、别名快照、改写索引、early-return 前缀终止与多个独立/同列 int/uint/float/double 整列写入及支持复合赋值/自增自减值的 staged commit/staged read）、结构体字段链、copy/snapshot、简单 struct-local 字段改写、float/double `Math.Sign` 与直接 `Math.Abs`（int32 及 IJob/批/Chunk 的 sbyte/short 窄整数）路径。
- 静态方法 44 个：AutoSIMD **43**（`Fill`、`StridedFill`、`CopyAndAdd`、`StridedCopyAndAdd`、`RowMinimum`、`FillRange`、`SumWithOffset`、`AddScaledAfterSetup`、`FillWithScalarAbs`、`FillByForEach`、`FillBySwitch`、`FillSwitchInLoop`、`FillUnchecked`、`FillUnsafe`、`ApplySign`、`ApplyAbsI`、`RoundValues`、`RoundValuesWithMode`、`ClampValues`、`ApplySignF`、`StagedBeforeReturn`、`ContinueBeforeReturn`、`StructCopyBeforeReturn`、`UintBeforeReturn`、`NarrowBeforeReturn`、`BoolBeforeReturn`、`SwitchExprBeforeReturn`、`DoubleModBeforeReturn`、`TypedSwitchBeforeReturn`、`FieldIncrementValueBeforeReturn`、`SwitchPatternBeforeReturn`、`SwitchSelectorBeforeReturn`、`SwitchMathBeforeReturn`、`MixedMathBeforeReturn`、`ExhaustiveSwitchBeforeReturn`、`UnsignedMathBeforeReturn`、`NarrowSignedMathBeforeReturn`、`FloatRoundingBeforeReturn`、`NarrowBeforeReturn`、`BoolBeforeReturn`、`SwitchExprBeforeReturn`、`DoubleModBeforeReturn`、`TypedSwitchBeforeReturn`、`FieldIncrementValueBeforeReturn`、`SwitchPatternBeforeReturn`、`SwitchSelectorBeforeReturn`、`SwitchMathBeforeReturn`、`MixedMathBeforeReturn`、`ExhaustiveSwitchBeforeReturn`、`UnsignedMathBeforeReturn`、`NarrowSignedMathBeforeReturn`、`FloatRoundingBeforeReturn`、`SwitchExprBeforeReturn`、`DoubleModBeforeReturn`、`TypedSwitchBeforeReturn`、`FieldIncrementValueBeforeReturn`、`SwitchPatternBeforeReturn`、`SwitchSelectorBeforeReturn`、`SwitchMathBeforeReturn`、`MixedMathBeforeReturn`、`ExhaustiveSwitchBeforeReturn`、`UnsignedMathBeforeReturn`、`NarrowSignedMathBeforeReturn`、`FloatRoundingBeforeReturn`、`TypedSwitchBeforeReturn`、`ShiftedCopy`、`RemainderValues`、`RemainderValuesF`）、不适用 **1**（`CheckedRound`，无数组无循环的标量数学 helper）。
- 覆盖按生成物 `// AutoSIMD: vectorized`、`AutoSIMD: scalar fallback` 与 `AutoSIMD: not applicable` 计数，不再分版本。标量 job 包括故意验证回退的 `AutoSimdScalarFallbackJob`，以及局部别名、非单射重叠写、混合 `int/uint` 64 位提升、`long`/`nint` 局部、数组或字段与 `NativeReference` 读回退形态；同一存储的跨索引读写必须索引相同，或同为同一索引变量的同斜率仿射且余数不相交，否则整入口回退标量。Chunk 的 `return`（含多个 return）在安全的延迟写回形态下向量化，多个独立/同列 int/uint/float/double 整列写入时各自 staged 提交到最早返回 lane（含），写后读通过顺序 staged 值 blend 支持，支持的复合赋值和语句形式自增/自减同样 staged，staged Chunk 整列上作为值使用的 prefix/postfix 自增/自减同样 staged，同型 struct 整元素/字段 `=` copy 以 per-lane 暂存 staged（来源限同索引 chunk 列或同组件另一同型字段，目标无后续依赖），其它非局部自增作为值仍按通用门禁回退，其余非 int/float/struct copy 写回仍回退标量。
- `simd-coverage.ps1` 和 `simd-ir-stats.ps1` 给出总数、标量回退原因与 not applicable；2026-12-31 16:59 的**修复前基线**输出见 `artifacts/autosimd-stats-20261231.log` 与 `artifacts/autosimd-coverage-20261231.log`；当前树 Debug 全量单测 **874/874**（`artifacts/fix-20261231/verify-final3-nt-debug.log`）。
- **当前树 Release 重跑（2026-01-01）**：206 个 `AutoSIMD.Enabled` job 中 **vectorized 196（95.1%）、scalar 10**，回到修复前基线；44 个静态方法保持 **vectorized 43、scalar 0、not applicable 1**。10 个 scalar 均为基线中刻意或固有不向量化场景，回退原因分布为 7 个 control-flow 不支持标记、1 个重叠写、1 个跨索引读写、1 个无候选循环。General*Return/NestedMaskedReturn/ReadBeforePromotion 通过循环后写移到独立 `Final` 与可证明的 total/slot 索引恢复；GuardedSideEffect/GuardedNested/GenericLoopControl 通过编译期上限 + break；MaskedScatter/GuardedScatter 通过固定上限扫描、常量 lane stride 与 Final；FindWithin/ReturnFlow 通过固定槽位与常量上限的安全形状恢复。另修复展开固定循环 break 清空活动 lane 时跳转 `__simd_exit` 跳过循环后语句的问题，以及连续同名展开循环计数器的 C++ 作用域冲突（展开块使用独立作用域）。若标量 bool 条件读取的局部随后在同一向量区域被提升，StraightLine 命中先读后提升门禁并安全回退，不再生成非法 C++ 条件分支。日志：`artifacts/fix-20261231/verify-final3-stats.log`、`artifacts/fix-20261231/verify-final3-coverage.log`。CI 的 `native-transpiler-regression` Release 腿运行 `simd-ir-stats.ps1 -CheckBaseline`，要求 `vectorized >= 196` 且不出现新的非预期标量 job。

## 已覆盖能力

- 数值：int/uint/float/double 算术与比较、广播、mask 链、select、向量数值转换（`SimdStraightLineConvert`）、uint 与 int 字面量、C# 数值提升、多声明符局部变量、浮点字面量、按 `SimdMathPrecision` 分档的 MathF/Math 映射、命名参数重排、`MathF.Round` digits/mode/三参数与 `Floor/Ceiling/Truncate` 的 varying lane 映射（`map_simd_float`）、`math.normalize/length/dot/distancesq`、`math.min/max`、`math.abs(int2)`、`math.clamp` int 向量；double 的 Sin/Cos/Tan/Exp/Log/Log10/Sqrt/Pow/Atan2/Abs/Clamp/IsNaN/IsInfinity；`Math.Max` 参数求值顺序、`MathF.Min/Max` signed-zero/NaN 语义；`IJobParallelFor` 批入口 `SimdBatchGeneralizedMathJob` 同样向量化区间/布尔穷尽 switch、受约束声明臂、char 有序范围、uint/窄整数 System.Math、float Round 与直接整数 `Math.Abs`（sbyte/short/int32，静态 straight-line 限 int32）；批入口/IJob/Chunk 与静态方法的 `Math.Clamp` uniform 只读边界和 `MathF.Round(float,int)` uniform digits 通过入口运行时校验后向量化。
- 控制流与循环：uniform bool if/else、lane-mask if/else、多语句 mask 条件体、条件 return 与 finished-lane 传播、局部提升与复合更新、masked store/scatter；常量步长固定循环展开（含 varying break/continue 屏蔽；因 break 使全部活动 lane 离开时只跳到展开循环自身出口，不跳过循环后的语句，后置语句按未返回 lane 掩码执行）、uniform runtime-bound for（含 masked continue 多语句块）、varying-bound mask loop（动态边界、continue/break/return、每轮 mask 重算）；`?:`、`&&`/`||` 及 masked 分支的 RHS/index 使用活动 mask，masked gather 只读取活动 lane，整数除法/取模对非活跃 lane 使用安全除数，if/else 局部更新用嵌套 select 保持非活跃 lane 旧值；`IJob` 与静态 `void` 方法递归扫描 Block、`if`/`else`、外层 `for`/`while`/`do` 体内的局部 `for`，逐个独立向量化。
- 归约与调用：float varying 归约、uniform-bound 最近点归约、`ClosestPointJobPointer` 与 `FindWithinJobPointer` 的搜索/回退路径；静态整数数组求和走向量累加 + `hsum` + 标量余量。
- 内存与 pair：连续向量 load/store 快路径与 RHS 物化、overlap-tail、空 mask 块跳过；`float2/int2/uint2` 局部/字段、gather/scatter、分量、转换、算术与 helper；C++ `NativeMath.h` 已补齐 C# `Mathematics` 的 pair 运算符镜像（`float2` 的 `%`/`%=`/`++`/`--`，`int2` 的 `/`、`%`、一元 `+`、`*=/=/%=(pair|scalar)`/`++`/`--`，`uint2` 的 `/`、`%`、`+=/-=/*=/*=(uint)/=/=/%`/`++`/`--`，以及 `math.asuint(float|float2)`；转译器已在 `NativeApiSurface` 映射 `EntJoy.Mathematics.math.asuint`）。`math.hash(float2/int2)` 已由 `NativeApiSurface` 映射并由 `NativeMath.h` 提供 C++ 镜像（含 `hashFloatToUint` 对齐 .NET x64 float→uint 转换）；含 varying 实参调用按标量回退，不进入向量化。顶层 word-aligned 结构体数组元素局部按字段偏移拆词 gather；`NativeArray.GetUnsafePtr()` 标量指针局部作为 gather 视图。
- 静态与 Chunk：静态 straight-line lowering 的字面量正步长 `i += c` 仿射索引、多数组块体/内层固定循环、运行时不相交守卫与标量回退；Chunk 拷贝隔离与嵌套字段只读链。

## 标量回退边界（当前）

- 各 lowering 策略均未实现的数学函数/精度/类型组合（部分 double 取整/舍入、部分未后缀 double 混合等）；`Math.Sign` 的 int 向量已支持，float/double `Sign` 在静态 straight-line、批入口、IJob、Chunk 直接数组源上以 NaN 预扫描向量化，double/float `IEEERemainder` 已支持；直接 `Math.Abs` 的 sbyte/short/int32 在批入口、IJob、Chunk 直接数组元素上按各自 MinValue 预扫描向量化，静态 straight-line 的 int32 直接数组元素同样支持；命中时整入口回退标量并保持异常与部分写入顺序。入口守卫计划按调用收集多个直接预扫描与 uniform 运行时校验，以合取条件共同生效，任一失败整入口回退；经辅助方法间接调用、long/decimal 及静态 straight-line 的窄数组元素保持标量。批入口/IJob/Chunk 与静态方法的 `Math.Clamp` 在 min/max 为只读 uniform job 字段或静态值参数（或常量）且入口校验 `min <= max` 有效时向量化；`MathF.Round(float,int)` 在 digits 为只读 uniform 标量或有效常量且入口校验 float 0..6 / double 0..15 时向量化；校验失败整入口回退标量。运行期 `MidpointRounding` mode 的只读 uniform job 字段/静态值参数（含整数源的显式枚举转换）校验 0..4，可与 digits、Clamp 边界及直接预扫描同入口组合；单赋值且未改写的局部别名归一到只读字段/静态参数；被改写的局部别名、varying/数组边界及其它非常量别名仍标量。
- 未接通部分 pair 混合运算或组件写回；无法证明安全的复杂 masked else、嵌套 varying-bound 循环、跨迭代依赖、共享元素写入、读写别名或带副作用循环。`math.hash(float2/int2)` 已由 `NativeApiSurface` 映射并由 `NativeMath.h` 提供镜像；含 varying 实参的 `math.hash` 调用当前仍按标量回退处理（未向量化）。
- 同一存储的写-写对（含 guarded/masked 保护形态）统一要求双方索引可证明单射，且同索引或仿射地址不相交；无法证明即回退标量。带掩码不再豁免非仿射写对。
- StraightLine 与批入口 control-flow 的向量写索引统一要求可证明单射：运行期 lane 系数（如 `Output[index * stride + i]`）以及含 lane 的除/模/移位/位运算、条件选择、数学调用或其它非仿射变换无法证明时直接回退标量；常量 stride 与既有动态计数形态保持原门禁。
- Chunk early-return 之前存在其它非 int/uint/float/double 列、复杂来源或有后续依赖的 struct copy 写回、其它非局部自增作为值等需要完整事务化的列写入形态；无数组、无循环的表达式体静态 helper 标为 `AutoSIMD: not applicable`。
- varying switch 的未支持形态：selector 不是 int/uint/bool、底层为 int/uint 的 enum、byte/sbyte/short/ushort/char 窄整数、空 section、fallthrough，或递归/其它复杂模式 case（C# 在 `not`/`or` 内声明变量报 CS8780）；这些回退标量。窄整数 selector 按 int32 lane 处理。常量模式、关系模式（`<`、`<=`、`>`、`>=`）、精确 selector 类型或 `object` 的类型模式（`TypePatternSyntax`）、`and`/`or`/`not`/括号组合及 `when` guard 按掩码比较与逻辑运算生成；varying switch 内被写入的局部变量即使只赋常量也提升为 varying，避免统一标量写回；标量 C++ 对这类模式 switch 生成 if/else 链。switch-local `break` 按最近循环/`switch` 目标处理：顶层/嵌套/条件 `break` 均可退出当前 `switch`，非终态 `break` 后的不可达语句不生成；uniform selector 的 pattern switch 在 guard uniform 时生成标量 if/else 链，guard varying 时生成 broadcast selector 的掩码链；scalar chain 用 goto 退出标签，SIMD 掩码链用 switch break mask 剔除已退出 lane。uniform selector 的一个或多个同类型/`_` 声明模式（也可在 `and` 链中与其它模式组合）用 C++ if-init 绑定选择子，变量在 guard 与 section 共享；varying selector 的一个或多个同类型/`_` 声明模式（可带 varying `when`，也可在 `and` 链中组合）把模式变量映射到 selector lane 值并参与掩码链。
- NT031 组合。

## 数值精度与误差

- 整数算术/比较/掩码/整数求和按原生 fixture 做逐位对照；浮点数学与归约按容差验证，不保证与标量逐位一致。整数 `/`、`%` 的异常语义是显式延后的契约（A-9）：原生路径按宿主 C++ 算术语义执行，不模拟托管 `DivideByZeroException` / `OverflowException`；需要异常语义时在托管侧先校验或不用 AutoSIMD/原生（详见 [C++ 与 AutoSIMD 转译](Cpp-AutoSIMD-Translation.md)）。
- `Fastest`/`High` 的向量数学使用平台近似内核；`IEEE` 使用逐 lane libm，但 FMA 融合、运算与归约顺序仍可能造成末位差异。现有 `MathematicsParityFixture` 的 IEEE 数学检查允许 float ≤2 ULP、double ≤4 ULP，这些是 fixture 容差，不是全局误差上界。
- 需要严格数学精度时显式设 `MathPrecision = SimdMathPrecision.IEEE`；要求与标量逐位一致时使用 `AutoSIMD.Disabled` 或对关键计算做 bitwise 验证。`perf-guard` PASS 是性能回归门禁，不是数值误差证明。

## 当前能力与保留边界

- AutoSIMD 是共享源级事实/能力表和 emitter 编码边界驱动的 C# 子集向量化器，不宣称任意 C# 都可向量化；fixture 全部通过证明当前覆盖形态，不构成 ISPC 级通用编译器的完备性声明。
- 已打通的通用化：单入口统一 provenance；`IJob`/静态 `void` 方法按循环粒度递归发现 Block、`if`/`else`、`switch` section、`unchecked`/`unsafe` 块、`foreach` over `NativeArray` 和外层 `for`/`while`/`do` 体内的局部 `for`；外层标量 `for` 归纳变量以 uniform 传入内层；批入口 straight-line→control-flow 自动回退；varying int/uint switch 以掩码 if/else 链生成；静态、批、IJob、Chunk 的直接 float/double `Math.Sign` 以 NaN 预扫描向量化，直接 `Math.Abs`（sbyte/short/int32，静态 straight-line 限 int32）以各自 MinValue 预扫描向量化，批/IJob/Chunk 与静态方法的 uniform 运行时 Clamp 边界与 Round digits 经入口参数校验向量化；同一入口可同时使用多类直接预扫描、uniform 运行时 Clamp 边界/ Round digits/ MidpointRounding mode 校验并按合取条件进入向量路径，无法证明安全时回退标量。
- 第 7 节重构已完成：`SimdLoopModel` / `SimdSourceFacts` / `SimdChunkModel` 提供共享循环、存储、字段路径、索引流与副本事实；`SimdMathCapabilities` 提供数学、可抛性、精度与 varying 参数规则；Chunk 支持符号绑定的仿射范围、顺序索引改写、普通词法块、多 declarator、别名链独立槽位、全字段物化与跨组件/别名写回。
- `SimdStraightLine` 作为内部快速编码路径、`SimdControlFlowGenerator` 作为通用后端共享同一合法性/能力表；共享事实由 `SimdLoopModel` / `SimdChunkModel` / `SimdMathCapabilities` 提供。控制流内索引改写、整值逃逸、不可编码字段类型和未映射调用继续安全回退标量。
- CI 的 `linux-generated-sanitizers` 作业把夹具生成的原生 C++ 内核以 clang ASan/UBSan 编译，并由 .NET 夹具的 `autosimd-sanitizer` 模式执行 AutoSIMD 生成内核对照，检查内存越界与未定义行为；原生包发布平台仍为 win-x64/win-arm64。
- 结构体/gather 性能矩阵是独立性能评估工作，不影响此次功能重构与正确性验收结论。

## 性能证据

`artifacts/autosimd-acceptance-20261226/paired-paths-20261226.md`（读取于 2026-12-26，Generated 2026-12-26 22:26:00 +08:00；Release fixture，15 轮交替直接调用导出内核，不含调度；逐轮配对中位数）：三输入乘加 StraightLine 对同型标量 3.00×（65k）、1.36×（1M），FullEngine 对同型标量 2.84×/1.07×；`Sin+Cos` Fastest 为 5.19×/7.25×（StraightLine 对比同型标量）、6.34×/6.99×（FullEngine IJob 对比同型标量）、0.86×/0.98×（StraightLine 对比 FullEngine）。这些名称只是测量臂标识，不是 AutoSIMD 版本；只有这两个微内核有配对数据，真实业务 Job 和其他形态还没有独立性能矩阵。`perf-guard` 的 PASS 是回归门禁，不是加速证明。最新性能日志见 `AutoSIMD-Implementation-Handoff.md`。

## 演进规则与下一步

- 新形态先写清自动选择归属、结构/语义/内存准入条件与失败回退，再实现；不增加对外版本或用户可选策略。
- 新策略或新路径必须发统一 provenance（`// AutoSIMD: vectorized`）并写入同一标量回退原因；同步 `simd-coverage.ps1`、`simd-ir-stats.ps1` 与矩阵。
- 每个新增受理形态补：单测断言真实向量发射（不仅是数值）、真实 C++ 编译、原生运行参考对照、长度/边界/回退覆盖；完整改动再跑 Debug、Release fixture、Release 样例和 `perf-guard`。
- 以接受条件和拒绝原因为索引维护能力矩阵；优先处理真实回退缺口，不放宽验证器或关闭别名/依赖检查。
- 现行实现保留 `SimdStraightLine` 快速编码路径与 `SimdControlFlowGenerator` 通用后端组合，合法性与数学规则统一到共享模型/能力表；其余形态按不支持标记和标量回退边界处理。
