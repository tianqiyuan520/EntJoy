# AutoSIMD 泛化必要性判定

判定标准：只移除限制能力、但并非语言或硬件语义要求的源码形状判断；按内存别名、调用作用域或副作用提交范围建立的边界保留。快路径可以拒绝形状，但拒绝后必须落到更通用的向量路径或完整标量回退，不能静默错解。

## 入口与判定

| 路径 / 判断 | 当前作用 | 泛化必要性 | 判定 |
|---|---|---|---|
| ISPC + `AutoSIMD.Enabled`（NT019） | 报错；ISPC 后端不读取该标志 | 不需要 | 后端语义不同，不是 Cpp SIMD 的形状限制 |
| `IJobParallelForBatch` AutoSIMD（NT025） | 只支持 Cpp 标量；显式报错 | 需要时另立能力目标 | Job 调用模型不是 per-index Execute；当前不会静默误向量化 |
| `IJobEntity` AutoSIMD（NT031） | 标量实体正文 | 需要时另立能力目标 | 实体级 lane 和组件布局尚未建模 |
| `IJobChunk` 显式 `ChunkEnabledMask`（NT031） | 标量路径 | 需要时另立能力目标 | 掩码属于 chunk 启用实体语义，不应套用普通 per-index lane |
| Cpp batch 主路径 StraightLine | 整方法结构化 IR、lane active/finished/skipped、统一返回值退出 | 已泛化的部分无需重复 | `return`、任意 guard 分支、多返回路径与嵌套控制不再按单条语句形状分流 |
| StraightLine 固定次数 unroll | ≤64 次的固定 int 循环展开 | 非必要快路径 | 超过或形状不匹配时继续走 runtime/masked 循环或标量回退 |
| StraightLine uniform runtime `for` | 共享标量循环次数，lane 副作用仍掩码 | 已覆盖 return | 循环可能返回时进入前即启用 `finished_lanes` 过滤 |
| StraightLine varying-bound masked `for` | 每 lane 独立计数与活动掩码 | 已覆盖 | 每轮入口过滤 finished，尾部按轮重置 skipped，支持嵌套与任意 break/continue |
| StraightLine lane-mask `if/else` 单表达式快路径 | 单 store / 同 local 更新使用 select/blend | 不需要强制移除 | 仅性能快路径 |
| StraightLine lane-mask `if/else` 复杂分支 | masked loop/laneGuard/entryMask 内部改用统一互补 guard 作用域 | 需要且已泛化 | 多语句写回、多个局部更新、else 副作用不再限于单表达式；masked/laneGuard 内单臂嵌套 `if`、局部声明等非单表达式 body 同样路由；顶层 entry-mask（含直接非 Block 单臂）保持 |
| StraightLine promotion hazard | 显式广播标量 RHS 后变量才晋升为向量时整体拒绝 | 不是形状偏好 | 继续允许会产生非法 `broadcast(simd_value)`；安全回退正确，未来可做快照重写提高覆盖 |
| StraightLine overlap tail | 仅纯直写且 store 数组不被 body 读取时合并尾部 | 不需要 | 条件来自别名安全，不满足时保留独立尾部 |
| 批入口直索引的跨 lane 读写依赖 | StraightLine IR 与 batch control-flow 源级读写检查 | 保留安全边界 | 同一存储的读写索引必须相同，或同为同一索引变量的同斜率仿射且余数不相交（如 `index * 2` 写、`index * 2 + 1` 读）；`Output[index - 1]` 读、`Output[index]` 写等递推整入口标量回退。 |
| StraightLine 类型/运算/数值转换拒绝 | 只支持有等价 C++/SIMD 表示的标量与 pair 操作 | 能力边界，非形状边界 | 不应靠“放开判断”解决；新增运算需要独立语义与测试 |
| Static StraightLine 单顶层 for 入口 | 把静态数组方法合成 per-index 结构体后复用 StraightLine | 非必要专用入口 | 不匹配时可由本地循环 wrapper 或标量路径接管；不构成语义缺口 |
| `Generate(Statement)` 本地迭代循环 | 独立处理单循环；任何 `return` 一律拒绝 | 不泛化 return | iteration lane 不是独立 invocation，C# return 是函数级退出；必须保留标量 |
| IJob 内嵌本地循环 | 在任意语句块深度寻找可向量化循环，其余保留标量 | 需要按实际用途扩展 | 当前仅直接形状循环进入 `TryAppendDataParallelLoop`；不匹配时原标量循环保持正确 |
| `SimdLoopModel.Analyze(requireSameIndex: true)` | 静态/本地循环要求精确同索引的缓冲区事实才自动向量化 | 不能直接移除 | 别名不清时向量化无法证明安全；扩展需要通用索引/别名模型，不应绕过 |
| 通用 `SimdControlFlowGenerator.Generate(Block)` | per-index batch 的统一 lane 控制生成器 | 已支持无值 return，按需加语句能力 | return 在 `returnedMask`、后续循环、unroll 退出及 after mask 中统一处理 |
| 通用生成器 varying `for` 内写入 | 保守提升为 varying | 已泛化 | 防止跨 lane 迭代的累加状态共享标量 |
| 通用生成器简单 varying `while/do` | 循环状态提升 varying，tracker 每轮过滤 returned，底部 per-lane 条件收敛 | 已泛化 | `uniform && varying` 仍走同步计数快路径；逻辑组合条件不经简单条件提升规则 |
| 通用生成器 `switch` | uniform switch 可生成；uniform selector 的 pattern switch 在 uniform guard 下生成标量 if/else 链，varying guard 下以 broadcast selector 生成掩码链；uniform selector 的一个或多个同类型/`_` 声明模式（也可在 `and` 链中与其它模式组合）用 C++ if-init 绑定选择子；varying int/uint/bool、底层为 int/uint 的 enum 及 byte/sbyte/short/ushort/char 窄整数 switch（非空 section、无 fallthrough；switch-local break 含顶层/嵌套/条件，非终态 break 后不可达语句不生成，含常量/关系/精确类型/`object` 类型模式/`and`/`or`/`not` 模式 case 与 `when` guard，以及一个或多个同类型/`_` 声明模式）按掩码 if/else 链生成，varying selector 的声明模式变量映射到 selector lane 值，写入的局部变量提升为 varying（含仅常量 RHS）；其余 varying/fallthrough/复杂模式 case 发 unsupported marker | 已泛化一部分 | selector 限于 int/uint/bool、底层为 int/uint 的 enum 或 byte/sbyte/short/ushort/char 窄整数；空 section、递归/其它复杂模式仍整体标量回退（C# 对 `not`/`or` 内变量声明报 CS8780） |
| 直接整数 `Math.Abs` 溢出边界 | 批入口、IJob、Chunk 的 sbyte/short/int32 数组元素及静态 straight-line 的 int32 数组元素通过各自 MinValue 预扫描进入向量路径 | 已泛化（可组合） | 入口扫描全部引用数组；命中 MinValue 时整入口走原标量路径并保持异常与部分写入顺序；入口守卫计划可组合多个直接类型与运行时检查并合取条件，各类型使用独立标志；未映射的 fallible math、间接调用、静态 straight-line 的窄数组元素及 long/decimal 保持标量 |
| 运行期 uniform 可抛数学参数 | 批入口、IJob、Chunk 与静态方法的 `Math.Clamp` 只读 uniform job 字段/静态值参数 min/max（或常量）、`MathF.Round(float,int)` 的只读 uniform digits 及 `MidpointRounding` mode（支持枚举字段/参数与整数源的显式转换） | 已泛化（可组合） | 入口先校验 min<=max、digits 0..6/15、mode 0..4，可与直接 Sign/Abs 预扫描共存并按合取条件决定向量路径；失败时整入口回退标量保持异常与部分写入顺序；只读校验要求字段/参数在入口内仅作为受检调用实参或只读别名初始化源。单赋值未改写局部别名归一到只读字段/静态参数；被改写局部、varying/数组边界仍回退 |
| `SimdSourceFacts` | 拒绝 throw/goto/yield 与 job 字段写入 | 保留边界 | 这些控制转移/共享写入没有统一 lane 事务语义，不能用形状门禁放宽 |
| `HasNonVectorizableCall` / `HasUnsupportedLoopControl` | 拒绝原子、不安全宽指针、非规范循环计数、不可证明 copy 语义的 struct-local 字段改写与调用 | 语义边界优先；其余按能力扩展 | 简单直线形态由 StraightLine 的结构化字段 lowering 处理；通用 control-flow 只放行同一 NativeArray/索引、无退出/嵌套循环、单次最终写回的简单形态，其余仍拒绝。数组元素字段和整结构体写回继续按各自路径处理 |
| 通用循环后的 full-width scalar remainder | 单独翻译，return 仅结束当前 index | 已修复 | 不能复用函数级 `return` 的标量正文 |
| `CppStaticSumGenerator` | 仅识别固定三语句 int sum 的专用快路径 | 不要求泛化 | 失败后仍由静态 StraightLine、本地循环或标量处理；只保留其快路径价值 |
| `CppStaticSumGenerator` / 归约模式识别 | 模式识别决定是否选择专用归约生成 | 非能力门禁 | 未识别时通用循环仍可处理或标量回退；不能把未命中误判为不支持 |
| IJobChunk SIMD 普通正文 | 支持安全的实体循环与 early-return 前缀终止 | 已泛化；事务边界保留 | `return` 停止整个 Chunk：最低返回 lane 起全部退出、结束当前向量批次并跳过余量；多个独立/同列 int/uint/float/double 整列写入时，各以 staged write 延迟到最早返回 lane（含）前提交（支持多个 void return，所有列/字段写入统一 staged），写后读通过顺序 staged 值 blend 支持。支持的复合赋值（`<<=`/`>>=`/`>>>=` 任意 RHS）和语句形式 `++`/`--` 同样 staged，staged Chunk 整列上作为值使用的 prefix/postfix 自增/自减同样 staged；同型 struct 整元素/字段 `=` copy 以 per-lane 暂存 staged（来源限同索引 chunk 列或同组件另一同型字段，目标无后续依赖）；其它非局部自增作为值仍按通用门禁回退，其余复合赋值、非 int/uint/float/double 或复杂 struct copy 写回仍回退标量 |
| 通用多返回数据并行循环（IJob / 静态 sole loop） | 与 Chunk 共用前缀终止与 staged 提交 | 已泛化 | 一个或多个 void `return;` 与循环体内 int/uint/窄整数/bool/float/double 列/字段写回（return 前后均可）按源码顺序 staged，写后读 blend、复合赋值/自增规则与 Chunk 一致（uint 位模式存储/逻辑右移/无符号除模；double `%=` 走 `std::fmod`；byte/sbyte/short/ushort/char 以窄截断归一化，读回与提交均用截断值；bool 以 0/1 存入 simd_value<int>，支持 =、|=、&=、^=；基础数值字段及独立语句 ++/-- 支持 = 与对应复合赋值，窄整数/bool 字段支持 =、复合赋值与独立语句 ++/--（entjoy_gather_field 宽化读取））；同型 struct 整元素/字段 `=` copy 支持 per-lane staged（目标同数组后续访问保守回退），同计数器字段写后读/多次写入按顺序 staged blend，不同索引与复杂 struct-local/字段依赖仍回退标量 |
| 数据并行循环 `continue`（通用 sole/局部向量循环与 Chunk 实体循环） | 与 uniform/varying switch 组合时共用每轮 skip mask | 已泛化 | 外围 `continue`（含 switch 内）进入 `__iteration_continue_lanes_*`，屏蔽本轮后续语句并保留后续迭代活动性；uniform C++ switch 按 case 独立作用域并从外层 mask 开始，switch 后按 continue/returned 收敛；IJob、静态方法、Chunk 与既有 IJobParallelFor 控制流均有原生对照 |
| IJobChunk 复杂字段更新（如 `value.Count++`） | Chunk 的延迟字段写回与 early-return 前缀终止组合；StraightLine 字段向量 lowering 处理批次形态 | 已泛化 | `SimdGeneralFieldIncrementReturnJob` 已向量化并通过 1010 项原生 return/writeback 对照；Chunk `ChunkLoopReturnJob` 通过前缀终止与延迟写回向量化。其它无法证明副本语义的复杂形态仍标量 |

## 优先级

1. 已泛化并验证：per-index return、嵌套/多形态分支、任意 loop-control、varying 循环累加状态、while/do、多语句 mask `if/else`、Chunk 与通用多 return early-return 前缀终止及多个独立/同列 int/uint/byte/sbyte/short/ushort/char/float/double 整列写入、同型 struct 元素/字段 copy、支持元素/字段复合赋值与元素/字段前缀/后缀自增自减（独立语句及作为值返回旧/新值）的 staged commit/read、循环前 NativeArray 指针局部前导（含结构体指针）进入通用 IJob/静态向量循环并与源数组统一别名守卫、switch 表达式同类型多声明变量（and 链）/守卫/结果引用、模式 switch 语句同类型多声明 case/guard（uniform/varying 与 C++ 标量 if-init 合并绑定）、bool true/false/and/or/not 与声明约束/三值短路穷尽覆盖、整数型关系/常量/and/or/not 与 and 链一个或多个声明约束（含 char 值域）区间并集及无 discard 多声明穷尽覆盖与同型无约束、IJobParallelFor 批入口 `SimdBatchGeneralizedMathJob` 的通用数学、char 有序范围与穷尽分支原生对照（202 项） declaration/type 穷尽臂无 discard 支持、uint/窄整数 System.Math Min/Max/Clamp（无符号比较、归一化有符号比较与标量校验 lambda）、sbyte/short Math.Sign 非抛整数重载、循环体/switch 臂内 EntJoy 数学纯调用（含混合 varying/uniform 广播为对应 simd_value）与 enum/bool/窄整数 selector 原生对照、同计数器字段写后读/多次写入 blend、早退下 struct-local 字段延迟写回、通用 control-flow 的简单 struct-local 字段改写、全入口直接 float/double `Math.Sign` 的 NaN 预扫描、varying int/uint switch 掩码链、多类型数值/bool switch 表达式掩码 blend 临时值与标量余量 if 链 lambda（含映射 Math/MathF 纯调用、Math.Min/Max/Clamp 混合 varying/uniform 广播）、`MathF.Round` digits/mode/三参数与 `Floor/Ceiling/Truncate` 的 varying lane 映射（`map_simd_float`）、数据并行循环 `continue` 每轮 skip mask、直接整数 `Math.Abs` 的 MinValue 预扫描（批/IJob/Chunk 的 sbyte/short/int32 与静态 straight-line 的 int32，命中时整入口回退标量并保持异常写入顺序）、批/IJob/Chunk 与静态方法的 uniform 运行时 Clamp 边界与 Round digits 入口校验。
2. 仍属语义边界：未支持的 varying switch 形态、Chunk return 前其它非 int/uint/float/double 列/复杂或有后续依赖的 struct copy 写回/其它非局部自增作为值等需要完整事务化的列写入形态、通用路径中未证明 copy semantics 的 struct-local 字段改写。
3. 属产品覆盖决策而非修正现有形状判断：`IJobParallelForBatch`、`IJobEntity`、非规范索引循环的别名分析。
4. 保留专用快路径，不要求泛化：固定展开、单表达式 select/blend、静态求和、overlap tail、归约模式选择。

5. 修复后状态：A-6 已闭合——所有同一存储的写-写对（含 guarded/masked 保护形态）统一要求双方索引可证明单射，且同索引或仿射地址不相交；无法证明即回退标量，带掩码不再豁免非仿射写对。`math.hash(float2/int2)` 已映射到 `NativeMath.h` 的 C++ 镜像（含 `hashFloatToUint` 转换语义），含 varying 实参调用仍按标量回退处理，未向量化。A-9 已闭合——整数 `/`、`%` 的 C++ 标量路径（含 AutoSIMD 标量回退）检查除零与有符号溢出并映射托管 `DivideByZeroException`/`OverflowException`；AutoSIMD 只对可证明安全的编译期常量除数保持向量化，其余形状退回带守卫的标量路径。

## 验收口径

每项泛化必须同时具备：统一的 IR/状态语义、真实原生 fixture 逐元素对照、Debug 回归、覆盖率变化（如有新增向量化形态）、样例构建和文档同步。形状拒绝后走标量回退仍是合法结果；只有证明其拒绝理由不是必要语义边界时，才把“移除该判断”列为待办。
