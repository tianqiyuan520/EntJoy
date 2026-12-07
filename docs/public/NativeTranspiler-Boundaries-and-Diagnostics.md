# NativeTranspiler：边界、诊断与回归防线

> ✅ **已修复（2026-09-26）——AutoSIMD 向量化部分的复合赋值曾被当作覆盖写**
>
> 缺陷形态（修复前）：`m[i] |= 1UL << (i & 63)` 的向量化产物是
> `((unsigned long long*)(m_ptr))[n_extract_lane_epi32((v_i).v,__l)] = static_cast<unsigned long long>(...)`
> —— 运算符被丢弃、旧值未读（`+=`/`&=`/`<<=` 同族同样中招），**静默错值**。
>
> 修复：`SimdExpressionTranslator.EmitElementStore` 现在读取 `assign.OperatorToken`：复合赋值统一发射
> **逐 lane 标量 load-modify-store**（掩码感知），不再退化成普通 store；普通赋值与原有向量 store 路径不变。
> 回归用例：`tests/NativeTranspiler.Tests/NT12_NT13_SimdStoreAndLiteralTests.cs::CompoundAssignment_MustReadModifyWrite_NotOverwrite`
> （停用该守卫即红、启用即绿）。同批修复的还有 **NT-13**（SIMD 侧数值字面量后缀：`1UL`→`1ULL`，与标量路径共用
> `CppNumericLiteral.NormalizeSuffix`，避免"同一规则两处实现、只修一处"）。
>
> ⚠ **排查教训（写给后续维护者）**：本轮定位该缺陷时，我在生成的**不同层级**插入过抛异常探针，探针异常会被
> 生成器转成 **NT026** 并触发 fallback 发射 —— 于是"探针没打印"被误读成"这段代码没被执行"，导致一度错误
> 结论"缺陷不在 `EmitElementStore`"。**用探针定位生成器问题时，必须区分"探针未触发"与"探针触发但异常被上层吞掉/降级"**
> （`OuterSimdGenerator` 等位置有 `catch (Exception) { return ""; }`）。

> **回归网运行须知（2026-09-26）**：`tools/AutoSIMDVerify`（23 项）与 `tools/AutoSIMDEdgeCases`（140 项）
> 通过 `DllImport`/`NativeLibrary` 加载 `NativeDll.dll` / `NativeTranspiled.dll`，而加载器**优先
> `AppContext.BaseDirectory`**。因此运行前必须把仓库 `bin\` 下的这两个 DLL 复制到工具的输出目录
> （`tools/*/bin/Release/`），否则会**静默**测到构建目录里残留的旧 DLL
> （实测：工具目录里留着 9/08–9/13 的旧 DLL 时报 `EntryPointNotFoundException`；
> 刷新后 AutoSIMDVerify 26/26、AutoSIMDEdgeCases 143/143 全过）。两个工具现由 `CopyNativeArtifacts` 从仓库 `bin/` 拷贝 `Native*.dll`：工具输出目录此前没有原生产物，日志里 `fallback=none` 才说明跑的是原生）。

> **ISPC 后端"静默错值"面审计（2026-09-27，逐条读码而非信注释）**：
> - **`return` 语义**：foreach 内裸 `return;` → `continue;`（等价跳过当前 lane）；批索引循环内裸 `return;` → `continue;`（等价结束本 index）；**嵌套循环内** `return` → 写 `__ENTJOY_UNSUPPORTED_STMT__ISPC_ReturnInsideNestedLoopInBatch`（构建失败）；foreach 内**带值** `return` → 降级 base，让 ISPC 编译器**报错**（暴露语义问题而非错译）。
> - **`SendEvent` 参数形态**：字段值形态（`Target = entities[i]`）走 `TranslateIspcNestedFieldWrite`，**已正确处理**；整个实参非对象创建（`SendEvent(已有变量)`）原本**静默丢写**，现发标记 ⇒ 构建失败。
> - **事件类型含非 4B 字段**（double/bool/byte/short/long）：生成 `__ENTJOY_UNALIGNED_EVENT_TYPE_…` 这一**故意的编译错误**（ISPC uniform struct 的 stride 假设会错），不是静默错布局。
> - **未知语句/表达式**：ISPC 翻译器继承 `CppPointerStatementTranslator → StatementTranslator`，`default:` 分支写 `UnsupportedMarkers.Stmt/Expr`。
> - **`IsIspcExtractableScalar` 返回 false**：回落 `base.TranslateInvocation`（不是丢弃）；`[Hint]` 包装被剥离属于**语义中性**（剥离的是提示而非语义）。
> - 结论：除上述已修的那一处，**未再发现静默错值路径**。⚠ 方法提醒：源码注释可能描述的是**历史缺陷**（如 `IspcStatementTranslator` 里"静默丢掉剩余 index"的注释，其下方代码已用 `continue` 修好）——判断必须以代码为准。

> 适用：`src/NativeTranspiler`（源生成器）+ `src/NativeTranspiler.Tasks`（原生编译任务）
> 最后核对：2026-09-13（第五批：**整数字面量后缀**、`ref` 局部支持、job 头文件收集、IJobEntity 体翻译器；
> 前四批：静默降级标记、批内 `return;` 语义、`IJobParallelForBatch`、`MathPrecision.High` 诚实化、
> 生成器陈旧门控、CI 覆盖、回归夹具）
>
> 本文只写"容易踩、且踩了不报错"的部分。API 用法见 README。

## 1. 构建期防线：静默降级一律失败

生成器遇到**无法转译**的语句/表达式时，不得静默丢弃，必须写唯一标记：

| 标记 | 含义 |
|---|---|
| `__ENTJOY_UNSUPPORTED_STMT__<构造>` | 语句级：整条语句无法转译（历史上 `unchecked { }` 被丢成空函数体 = C++ UB） |
| `__ENTJOY_UNSUPPORTED_EXPR__<构造>` | 表达式级：该表达式被替换成占位符会算错（历史上 `histPtr[key]++` 被翻成 `0;`） |

- 单一来源：`Analyzer/Common/UnsupportedMarkers.cs`（新增"跳过某个构造"的分支时一律走它）。
- 拦截点：`NativeCompileTask.CheckGeneratedMarkers` **只认前缀 `__ENTJOY_UNSUPPORTED`**，
  扫描范围 `NativeTranspiler_Generated/*.cpp` + `*.ispc`，命中即 **error 让构建失败**，并打印文件名+行号+标记名。
- 该扫描**必须早于**增量哈希短路（否则"上一轮的坏产物 + 本轮跳过"会把坏内核当最新交付）。
- 负向自检：`tools/NativeTranspilerFixture/negative-check.ps1`（把含 `unchecked { }` 的夹具编进来，
  断言构建**失败**且报错含标记名）。

## 2. 批调度语义（`return;` 与循环）

三种"批调度" job 在 C++ 侧的形态完全不同：

| 接口 | C# 形态 | C++ 生成形态 | 体内 `return;` 的语义 |
|---|---|---|---|
| `IJobParallelFor` / `IJobFor` | `Execute(int index)` | `for (index = __startIndex; ...) { <体> }` | **只结束本次 index**；体内出现 `return` 时，循环体被包进立即调用 lambda `[&](){ ... }()`，使 `return` 不会穿出整个批 |
| `IJobParallelForBatch` | `Execute(int startIndex, int count)` | 直接 `<体>`（**不生成**循环），`startIndex→__startIndex`、`count→__count` | 退出本次区间调用（与 C# 一致，无需包装） |
| `IJob` | `Execute()` | 单次调用 | 退出整个 job（与 C# 一致） |

- ⚠ **`do { } while(false)` 不能修这个问题**：它只重定向 `break`，`return` 照样退出函数。
  实测：1024 元素单批、index 0 处 `return;` ⇒ 只有 index 0 被处理（其余 1023 个静默丢失）。
- 体内无 `return` 的 job **产物与改动前逐字相同**（不引入任何额外代码/性能变化）。
- ISPC 侧：批索引循环是 `for (uniform int ...)` 时，index 层级的 `return;` 降级为 `continue;`；  **嵌套循环里的 `return;` 无法表达** ⇒ 写 `__ENTJOY_UNSUPPORTED_STMT__ISPC_ReturnInsideNestedLoopInBatch`
  让构建失败（旧行为是静默跳过整批剩余 index）。

标量 C++ 的 `IJobParallelFor` / `IJobFor` 批内核会识别逐元素拷贝的一对
`NativeArray<T>`。数组句柄仅用于索引、读取 `Length` 或 `GetUnsafePtr()` 时，
生成器在批入口缓存这两个数据指针，减少循环中的句柄读取。
每个作业最多缓存一对；数组保留独立长度以及同址、分离、部分重叠时的数据访问语义。

### 2.1 适配器与任务粒度

- 每个 chunk 类 job 生成单块入口 `_Adapter` 与块区间入口 `_RangeAdapter`；`IJobEntity` 的单块入口只是转调区间入口的 4 行壳。实体内核生成顺序遍历 + 逐实体 `IsEnabled` 判定，掩码快路径不再在生成物里展开。
- 范围 job 在没有 bool 条件字段时不再生成同签名转发壳：绑定直接指向 `_Execute_Batch`；只有需要按 bool 值选变体时才保留 `_Adapter` 作为分发器。变体只在“循环体内条件”的 bool 上发射，最多 2 个；非 MT 时各组合包装是 TU 内 static，对外仍只有 `_Adapter` 一个入口。
- 托管回退的 `IJobEntity` 适配器是同一个顺序循环：取列、`for` 遍历、`if (!mask.IsEnabled(i)) continue;`、用户体各出现一次。原生路径直接传 `ref job`，不再为取指针构造适配器实例。
- 上下文镜像结构体在 chunk/entity 文件里只在文件作用域发一次，三个 adapter 共用；成员偏移合成一条 `static_assert`。

## 3. `IJobParallelForBatch` 的支持范围

- 支持：`Target = Cpp` + `AutoSIMD.Disabled`（默认）。调度走 `ScheduleParallelForBatchRaw`，
  绑定层与 `IJobParallelFor` 同一形态：`job.Schedule(arrayLength, innerBatchCount)`。
- 不支持：`Target = Ispc`、`AutoSIMD = Enabled`（这些路径只认逐 index 的 `Execute(int)` 形态）
  ⇒ 报 **NT025**（error），而不是静默按别的形态生成。
- 为什么值得用：调度粒度是这批 job 的性能主导项。逐 index 任务（`IJobParallelFor` + `batchSize=0`
  的自动分块）在 1M 元素上约 140ms 的调度开销；改成"少数任务各跑一段"后实测降到 ~11ms。

## 4. 诊断清单（生成器报出的）

| ID | 级别 | 内容 |
|---|---|---|
| NT008 | error | 未实现任何 Job 接口（消息列出全部允许的接口，含 `IJobParallelForBatch`） |
| NT003 / NT006 | error | 局部数组/托管类型、引用类型静态字段等**语言能力边界**，消息里给出替代写法（NativeArray/UnsafeList 传入、if/else 或静态查表代替 `switch` 表达式） |
| **NT016** | error | `[NativeTranspile]` 入口用到生成器不支持的布局，例如 `Explicit`、压缩对齐、显式大小或固定缓冲区。编译错误指明入口、类型和布局原因。Debug 与 Release 共用此检查。 |
| NT019 / NT020 / NT021 / NT022 | error | 属性与后端不匹配（ISPC 不读 AutoSIMD / MathPrecision / CppMathLib / UseISPC_MT） |
| ~~NT024~~ | 已移除 | 早期结论"AutoSIMD 在 IJobParallelFor/IJobFor/IJob 上慢 ~10%"未被复现：简单元素级算式与标量持平（±5%），整数/分支/超越函数上快 2~10 倍。是否启用由调用方按形态决定，不再要求声明 `EntJoyAutoSimdMeasured` |
| **NT031** | error | `AutoSIMD = Enabled`（Cpp 后端）但 body 命中发射侧"不可向量化"判据（`Interlocked.*` / `UnsafeUtility.ArrayElementAsRef` / 用户静态辅助函数被喂 varying 实参 / 裸指针 + varying 下标 + 宽元素 / `for` 循环控制不符合下述契约）⇒ 整个 body 退回 **per-lane 标量循环**（产物正确但**一点 SIMD 都没有**）。判据与发射侧共用同一份实现（`SimdVectorizability.HasNonVectorizableCall`），报错信息里指名具体构造。要么去掉该构造，要么显式 `AutoSIMD = Disabled` 说明"标量是有意为之"。`IJobEntity + AutoSIMD.Enabled` 当前生成标量实体体，直接报 NT031；`Disabled` 和 `Vectorize` 保持各自现有路径 |
| **NT025** | error | `IJobParallelForBatch` + 非 Cpp 后端或 AutoSIMD（见 §3） |
| **NT026** | error | 生成器**自身崩溃**（NRE 等）：把异常堆栈落盘到 `%TEMP%/entjoy-native-transpiler-crash.txt` 并报出，避免历史上"`CS8785` + 连坐 `CS0234 Bindings 缺失`"这种看不出原因的失败 |
| **NT027** | error | `ref` 局部的**元素类型无法解析**（如 `ref var` 且无法推断）：无法生成 `T& x = …`。显式写出元素类型即可；其余 `ref` 局部**已支持**（见 §8.2） |
| **NT029** | error | 编译里出现 `IJobChunk`/`IJobEntity`（ECS）job，却检测不到 `EntJoy.ECS` 引用。**正常不可能发生**（这两个接口的类型定义就在 EntJoy.ECS 内）⇒ 出现即说明"job 种类判定与类型可见性不一致"，必须修生成器 |
| **NT030** | warning | 编译未引用 `EntJoy.ECS`，但生成的 bindings 仍出现 ECS 符号（`EntJoy.ECS`/`World`/`QueryBuilder`/`ArchetypeChunk`/`EntityManager`/`ChunkJobScheduler`/`ChunkJobData`/`ChunkEnabledMask`）⇒ 某个 ECS 相关发射点漏了条件化。消息里列出具体符号；若这些名字是你自己的类型，改名即可（词边界匹配，`MyWorldJob` 不误报） |
| **NT028** | warning | 本批有 `[NativeTranspile]` job 未通过校验、已从绑定生成中排除：其余 job 照常产出，被排除的 job 不会生成 `Schedule` 绑定（调用点报 `CS0103`，而不是整包 `CS0234`）。消息里列出被排除的 job，按各自的 error 诊断逐个修即可 |
| **NT032** | warning | 本编译单元的**托管内核清单**：`{N}` 个 job 实现了接口但没有 `[NativeTranspile]`（会静默走托管内核，语义正确、性能量级不同），另有 `{M}` 个原生 job。本意原生却漏写属性的，补上属性即可 |
| **NT034** | error | 原生 Job 的 `Execute` 使用块函数体；表达式体 `Execute => ...` 在生成前报错。 |
| **NT035** | error | 已识别但不支持的 ISPC 语法，例如 `ref` 局部；不会因类型解析失败而崩溃。 |
| **NT036** | error | 关系列的可写访问：原生 IJobEntity 关系参数使用值或 in，IJobChunk 使用只读 Span/NativeArray getter；关系变更经主线程或托管 Job 记录 ECB 后提交。 |
| **NT037** | error | `IJobEntity` + `UseISPC_MT`：实体作业按 chunk 级调度只发一次实体循环，没有多任务变体。 |
| **NT038** | error | `IJobChunk` + `UseISPC_MT`：chunk 级并行度由调度器跨 chunk 提供，chunk 内再开 ISPC 任务会与外层线程池嵌套（实测死锁且慢 70–80×）。要更多并行度用 `ScheduleWithWorkerCapAndRangeSize` 切 range。 |

`NativeArray<T>.ReadOnly` 可作为 C++/ISPC 数组 Job 字段，按元素指针和长度绑定，保留元素只读属性；嵌套类型的元素参数取自 NativeArray 外层。关系列表通过 CopyRelationships/CopyRelationsOf 生成调用方拥有的原生快照后使用该路径。原始托管多目标列表不进入内核，WithRelationship 筛选在收集时生成原生位图。

AutoSIMD 的 `for` 控制使用单个已初始化的 `int` 计数器、`<` / `<=` / `>` / `>=` 条件及常量非零步长。支持前后置 `++` / `--`、`+=` / `-=` 常量、`counter = counter ± 常量` 和 `counter = 常量 + counter`；比较两侧可交换，可加括号。边界表达式独立于计数器；循环体保持计数器不变且不传出其引用或地址。不符合时报告 NT031，可使用 `AutoSIMD.Disabled` 保留标量循环。

循环控制分析由原生路径共用。ISPC 保留循环、比较及步长，按语义标注 `uniform/varying`，由 ISPC 编译器决定循环展开；该路径及其帮助函数不生成展开提示。AutoSIMD 最多展开 64 次，嵌套展开次数乘积也受此上限约束；标量 C++ 对最多 8 次且体积受限的最内层循环请求展开。这两种 C++ 路径的固定行程分析支持 Roslyn 可折叠的常量表达式，用 64 位数值核对每次计数及最后一次增量；超过次数上限或发生 `int` 溢出时保留循环。展开收益由实际负载测量确定。

运行时 uniform 边界共享标量计数器，按 32 位无检查语义递增或递减；varying 边界使用逐 lane 活动掩码，普通掩码循环逐轮重算边界。`break` 移除该 lane 后续迭代，`continue` 只跳过本轮剩余语句，循环结束后恢复外层掩码。带 `return` 的 varying 非归约循环保留逐 lane 返回路径。均匀上界的归约循环保留比较运算，并在每次迭代重新求值上界。

ISPC 的 `IJobParallelFor` / `IJobFor` 按调度器传入的起点和数量处理索引，数组字段的长度仅用于源表达式中的访问。普通批次使用外层 `foreach` 分配索引，内层 `for/while` 保留逐索引的执行顺序。常量、uniform 标量字段、类型转换和直接传入的 `NativeArray` 字段或形参的 `Length` 可作为 uniform 循环边界；读取逐索引数据的边界保持 varying。批索引层的裸 `return` 结束该索引；嵌套循环中的 `return` 产生明确的不支持标记。

方法顶层的单变量标量声明，在初始化表达式为常量或已知 uniform、后续无写入、取址、捕获或引用传参时标为 uniform。由这些局部变量组成的边界及长度别名保留 uniform 信息。分支和循环内声明、多变量声明、逐索引数据及累加器保持原有存储类型。ISPC 编译使用 `--wrap-signed-int` 保留无检查的有符号整数回绕语义，包含溢出的否定、加减和乘法。

lane 可调用的 ISPC 帮助函数保留完整的循环迭代。固定或 uniform 边界使用共享计数器，varying 形参边界保留逐 lane 计数器。ISPC 编译步骤声明源文件及其递归 include 为依赖，帮助函数或类型定义修改后重新编译引用它们的对象文件。

ISPC 的入口执行模型、模块职责、Chunk 支持条件及扩展流程见 [ISPC 转译](ISPC-Translation.md)。

`IJobFor` 的单索引入口通过批适配器执行一个元素，共用上下文 ABI 和布尔变体选择。

普通批入口与 bool 特化入口共用签名、区间和循环发射；稳定数组与 SIMD bool 常量表保留各自的适用条件。布局计算和字段写入使用既有公共路径。

标量逐元素批次保留 Execute 体内条件及前后语句。整个体仅为一个无 else 的 if、首个合取项为 `index < 稳定 int 字段` 时，循环终点可取该字段与原终点的较小值；边界字段被修改、取地址或通过未知 Job 实例操作逃逸时保持完整区间。生成器保留原始 if 条件，由 C++ 编译器处理重复比较。

C++ 后端按具体类型实参为用户泛型结构体和泛型静态助手生成独立名称，结构定义、头文件和调用符号保持对应。消费方可以用普通非托管结构体保存分段地址，并通过同程序集静态助手进行字段读取和指针运算，无需注册为框架容器。该路径的实例方法、索引器和其他语法仍遵循各自现有边界；原生运行验证见 `tools/NativeTranspilerFixture/UserColumnFixture.cs`。

Job 字段本体或其嵌套值成员被写入、或通过 `ref` / `out` 传出时，C++ 字段绑定保留可写引用；只读字段用 const 引用。数组元素和指针指向的数据写入与字段本体写入分别判断。


> warning 不阻断生成：`NativeTranspilerGenerator` 只在存在 **error** 时终止（否则会把"事实告知"变成全员停工）。
> 反过来说，**已经实测负收益/不生效的模式一律用 error**、不用 warning：
> NT031（AutoSIMD 整段退回 per-lane、等于没开）都属于这一类 —— warning 的后果是"用户照样能开一个
> 慢 10%（或干脆没向量化）的模式，只是构建日志里多一行"。
>
> 样例项目（`samples/EntJoySample`）的 AutoSIMD job **就是**被测对象，并由 `tools/AutoSIMDVerify`（26/26）
> + `tools/AutoSIMDEdgeCases`（143/143）逐值对照过 C# 标量基线。
## 5. 已知边界（当前不打算改）

1. **AutoSIMD（`AutoSIMD.Enabled`，IJobParallelFor 路径）**：能编译、语义正确，但**无收益**
   （实测整步 +10.3%；16/18 个 job 因体内含原子/取引用/静态辅助函数而整体退回 per-lane 标量循环）。
   真向量路径仍有阻塞项（`cfgPtr[<varying>]` 的标量包装形状），未修完 —— 因期望收益为负而暂停。
   **2026-09-27（B3）后不再是"静默可开"**：这两种形态都改成 error（NT031 禁止
   per-lane 退回），见 §4；要把某个 job 的 AutoSIMD 留下来，得在项目里显式声明已量过。
2. **ISPC 的 uniform 标量循环边界**：`Target = Ispc` 的 job 里，走 uniform 串行路径（体内有自修改
   `NativeArray` 或使用 `Interlocked` 返回值）的 job 会在"uniform 调用点 vs varying 签名的 helper"处失败。
   当前实测（以 CPU 百万同屏工程的 19 个 job 为例）：**全部可编译（19/19）**。
   ISPC 相对 Cpp 实测无收益（步均 +6.8ms；uniform 路径的 job 接入后整步再 +13ms、约 129-133ms vs Cpp 113-119ms）
   —— **能编 ≠ 值得用**，该工程交付态仍是 Cpp。
   - 已修 ①：**标量返回值桥接** —— uniform 模式下调用同程序集的用户 helper，返回值（ISPC 侧是 varying）
     自动包 `extract(<call>, 0)`。语义依据：uniform 路径一次只处理一个 index，各 lane 值相同，取 lane 0 等价标量。
     实测：`SpawnJob`（`float lockR = killRange * (0.85f + 0.3f * HashUnit(uid))`）。
   - 已修 ②：**指针形参转型** —— 裸指针形参在 helper 侧是 `uniform T * varying`，uniform 实参是
     `uniform T * uniform` ⇒ 插显式转型。**只动指针级，绝不动 pointee 的 uniform/varying**。
   - 已修 ③：**`ref`/`out` 形参物化槽** —— helper 侧是 `varying T * uniform`，而 uniform 上下文里的
     `&局部量` 是 `uniform T * uniform`，两者**不能**靠类型转换糊过去。生成器改为：
     ```ispc
     {                                  // 自带宽括号：C# 的 `if (c) Helper(ref x);` 是无括号单语句
         varying T __ej_uref0[1];       // 物化槽（结构体逐字段广播）
         __ej_uref0[0].f = (varying F)x.f;
         Helper(&__ej_uref0[0], ...);   // 其余实参按上面两条转型
         x.f = extract(__ej_uref0[0].f, 0);
     }
     ```
     实测：`IntegrateJob` 调 `CpuObstacle.ProjectOutOfWalls(ref pos, ref vel, …)` 现在可编，
     且整局 `[AliveCurve]` 与 Cpp 基线在相同仿真时刻一致（t≈17.4s：993,665 vs 993,664）。
     桥接范围：ref/out 仅支持**标量或仅含标量字段的结构体**；形参含 NativeArray/NativeList（一个 C# 形参
     对应两个 ISPC 形参）或结构体按值传参时**不做桥接**，仍走原路径（会报普通的 ISPC 重载错误）。
   - 两条 ISPC 硬约束（探针实测，别再试）：`*(varying T * uniform)p` 是 **gang 宽连续（SOA）**布局
     （lane i 读 p[i]，实测 `100 101 102 … 107`）⇒ 把 `&uniformLocal` 强转成 varying pointee 会读到
     **该局部量之后的栈内存**；`extract()` **只支持标量**（struct 报 `Unable to find any matching overload`）。
3. **语言能力**（见 NT003/NT006）：局部数组、`static readonly` 引用类型、`switch` 表达式、
   白名单外的 `MathF.*`（如 `MathF.Sign`，且 .NET 语义对 NaN 抛异常）都不支持；
   生成器现在会**失败并指出替代写法**，而不是猜。
4. **`SimdMathPrecision` 三档都有实现**：`Fastest`（float 域多项式，≈3.5 ULP）、`High`（double lane，≈1 ULP；
   SSE4.1 无 FMA 时退回 float 域 1–3 ULP）、`IEEE`（逐 lane libm）。档位写成每个翻译单元的
   `#define SIMD_MATH_PRECISION 1|2|3`，向量段与标量段共用同一套 `N_*` 分派，因此不存在"设了但不生效"的形态。
5. **生成的调度绑定直接打原生导出，没有托管回退分支**：`NativeExports.Schedule_*` / `Run_*` 调
   `ChunkJobScheduler.ScheduleChunk*Raw`，而手写入口 `ScheduleChunk` 在 `NativeJobScheduler.UseFallback`
   下走 managed 回退。原生库缺失时同一 job 用生成入口会失败、用手写入口能跑；回退场景请走手写入口。

## 6. 生成器陈旧门控（"改了生成器但产物没重生成"）

Roslyn 的 `CoreCompile` 内容哈希门控会让"只改生成器、不改 C# 源"的构建**整轮不跑源生成器**，
而 `NativeCompileTask` 的哈希门控又跳过 CMake —— 结果是"跑的仍是上一版产物"且**没有任何提示**（多次踩过）。

现在有两道显式防线：

1. **内容哈希版本戳**：生成器每次运行写 `NativeTranspiler_Generated/generator.stamp`
   （生成器程序集 MD5 + 版本 + 时间）。任务比对"戳里的哈希 vs 当前生成器哈希"，
   不一致即报 **warning**（用内容而不是时间戳，重编但内容未变不会误报）。
   注意：该文件**不进** native 依赖哈希（内容含时间戳会让每次构建都重编 CMake）。
2. **生成器程序集进 native 依赖**：`CollectDependencies` 把 `src/NativeTranspiler/bin/<Cfg>/netstandard2.0/NativeTranspiler.dll`
   计入内容哈希 ⇒ 生成器一变，至少不会"跳过编译却以为最新"。

强制重生成配方（warning 里也会打印）：删 `<项目>/.godot/mono/temp/obj/<Cfg>`（非 Godot 项目是 `obj/<Cfg>`）
+ `NativeTranspiler_Generated/build` + `NativeTranspiler_Generated/native_compile.hash`，再重新构建。

## 7. CI 与回归夹具

- **CI job `native-transpiler-regression`**（`.github/workflows/jobsystem-ci.yml`）：
  `dotnet run --project tools/NativeTranspilerFixture -c Release -p:FixtureIspc=true`（生成 → 标记扫描 → CMake/ClangCL(或 MSVC 回退)
  → 原生编译 → 运行时语义断言），并执行 `copy`、`alloc` 契约与 `negative-check.ps1` 负向门禁自检。
  此 job 是 `release-gate` 的必需检查；缺少 ClangCL 时回退 MSVC。
- **触发与汇总**：`dev`、`main` 的 push/PR 和手动运行执行常规门禁；`release-gate` 要求全部必需检查成功，失败与意外跳过均阻断。
- **框架配置**：`framework-test` 分别执行 Debug、Release 构建和转译器、热重载、ECS 测试；ECS Managed 每档两轮，Native 每档覆盖 assist 关/开。TRX 与挂起诊断保留 14 天，单测试挂起 90 秒中止。
- **ECS 参考模型**：固定种子在容量 17、128、192 下混合增删组件、写入、ECB、Run/Schedule、压缩与快照恢复；每步检查组件值、缓存查询和 slab 不变式。
- **原生测试清单**：`tests/NativeDll.Tests/CMakeLists.txt` 自动注册当前目录全部可执行测试，Windows Release、Linux GCC Debug、Clang ASAN/UBSAN/TSAN 与真实 ARM64 共用清单；单项超时 180 秒，空清单视为失败。公开仓库的 ARM64 检查为必需项，另重复唤醒检查 20 次；发行包仍为 win-x64。
  队列测试的断言在 Debug、Release 均求值，不受 `NDEBUG` 影响；满队列先拒绝入队，消费释放槽位后再验证剩余批次的 FIFO 顺序。
- **调度组合**：C# JobSystem 每次运行完整压力用例，再以 `--contracts-only` 在 1、2、4、8 worker 与 assist 关/开下验证依赖、并发、异常、扇入扇出和批次边界；Native 后端必须实际加载，关闭后原生句柄计数必须归零。单项超时 180 秒。生成码夹具以 1、4 worker 和 assist 关/开运行。复制、句柄代次、依赖释放、公共入口重启与零分配有独立契约断言。
- **ISPC 生成码**：除宽度测试外，夹具实际编译并执行 ISPC 数组和实体 Job；Run、Schedule 对照标量参考，覆盖 SIMD 尾部、跨 Chunk 与末块实体。
- **ISPC 宽度检查**：SSE4 与 AVX2 测试失败会阻断门禁；AVX512 SKX 先检查 CPU 和操作系统支持，支持时测试失败同样阻断门禁。
- **CI job `nuget-consumer-test`**（2026-09-17 新增，**已进 release-gate**）：跑
  `tests/NuGetConsumer/run.ps1` —— stage 预编译原生制品 → `dotnet pack` 四包 → 清 NuGet 缓存 →
  两个 `PackageReference`-only 消费者 build+run，并 publish 到仓库外的临时目录后运行（`tests/NuGetConsumer` ECS 侧、`tests/NuGetJobsConsumer` Jobs-only 侧）。生成的原生 DLL 和布局清单进入发布文件列表。包版本读取当前 `EntJoyVersion`，原生制品从当前源码增量构建。
  这是 CI 里唯一覆盖"**消费者从包消费**"的 job；不依赖 ISPC / clang-cl（只编 Cpp 后端，缺 ClangCL 回退 MSVC）。
- **发布 workflow `Publish NuGet`**（`.github/workflows/publish-nuget.yml`，2026-09-17 新增）：**仅由 `push v* tag` 触发**，
  没有手动入口（失败的 tag run 可在页面上 Re-run jobs）。顺序 = 调用同一提交的完整 Release Gate（含长压测），通过后校验 tag 等于 `v$(EntJoyVersion)`，再跑 `tests/NuGetConsumer/run.ps1` →
  推 GitHub Packages（`GITHUB_TOKEN` + `packages: write`，带 `--skip-duplicate`，作为镜像源）→ `NuGet/login@v1`
  用 OIDC 换一次性临时 API key → 推 nuget.org（**不带** `--skip-duplicate`：版本号忘提时必须让 workflow 失败，
  该开关会静默跳过并返回 0）。nuget.org 侧依赖仓库外的 Trusted Publishing 策略（Repository Owner / Repository /
  Workflow File = `tianqiyuan520` / `EntJoy` / `publish-nuget.yml`，Glob `EntJoy.*`，Scope "Push new packages and package versions"）。
  发版流程：改 `src/Directory.Build.props` 的 `EntJoyVersion`（四包 lockstep）→ 提交推分支 → 打并推 `v*` tag。
  ⚠ **`dotnet nuget push` 的通配符在 Windows 下只认反斜杠**：`"artifacts/packages/*.nupkg"`（正斜杠）会直接报
  `error: File does not exist (…)` 而**不推送任何包**（v1.0.0 首次发布即因此失败：门禁绿、GH Packages 步骤红、
  OIDC 与 nuget.org 步骤被跳过）。必须写 `"artifacts\packages\*.nupkg"`（本机对照实测确认，与绝对/相对路径无关）。
- **CI 步骤 `Jobs-only transpiler guard`**（在必检 `framework-test` 内）：跑 `tests/JobsOnlyTranspilerCheck/check.ps1`，
  断言"无 ECS 引用的工程能用 `[NativeTranspile]` 数组 job"（4 条断言 + 含 NT029/NT030 不得出现），
  并做过负向自证（耦合回退 → `FAIL[1]`；加 ECS 引用绕过 → `FAIL[3]`）。
- **长压测**：手动运行设 `extended=true`，或每周定期运行，启用 C++、Managed、Native bridge 压测各 5 轮及每轮 30 秒并发稳定性段。每个元素都有结果断言，Native bridge 同时经历关闭/重启。长压测失败阻断该次汇总与发布；日志保留 14 天。GitHub 定期任务从默认分支执行，配置合入默认分支后生效。
- **边界**：这些检查覆盖支持范围内的代表组合；热重载原生卸载端到端、真实引擎长时间运行和任意用户算法仍需对应项目验收。长压测为有限时长测试，不代替持续数小时的业务运行。
- 背景：`framework-test` 用 `-p:EnableNativeCompile=false` 构建，`NativeCompileTask` 被条件跳过
  ⇒ **生成的 C++/ISPC 从不被编译、静默降级标记也从不被扫描**（由上面两个 job 补齐）。
- 夹具 `tools/NativeTranspilerFixture`（带原生编译目标，可直接 `dotnet run`）当前断言：
  1. `IJobParallelForBatch` 单批：每个 index 恰好处理一次、`count` 形参可用；
  2. `IJobParallelForBatch` 多批（64）：批边界长度正确；
  3. `IJobParallelFor` 批内 `return;` **只跳过本次 index**；
  4. `return;` 前后语句的可见性（前面执行、后面跳过）。
- 相关既有工具：`tools/AutoSIMDVerify`（AutoSIMD 与 C# 基线的逐值对照，26/26）——改 SIMD 生成器后**必跑**。

**后续验收（暂缓执行）**

以下事项仅记录，当前暂缓执行，恢复后按顺序推进：

1. **原生热重载端到端验收**：检查活动 Job 完成后再卸载旧 DLL、重新加载后执行正确、组件布局不兼容时明确拒绝，以及重载失败后当前实例仍可继续运行。验收关注旧代码回调的生命周期、资源回收与失败后的状态一致性。
2. **Godot 真实业务长稳验收**：保持游戏算法不变，持续数小时运行，并反复创建、销毁实体和 Job；观察预热后的内存、原生句柄和线程是否持续增长，核对回收、死锁与计算结果。通过标准是资源使用有界、任务可完成和回收、业务结果正确。
3. **合入默认分支与发布准备**：前两项通过后再合入 `main`，使定期 CI 生效；按已验证的支持范围整理发布说明，并通过现有 tag 发布门禁。

## 7.1 Jobs-only 解耦与包分发（2026-09-17）

**能力**：只引用 `EntJoy.Collections` / `EntJoy.Jobs`（**不引用 ECS**）的项目也能用 `[NativeTranspile]` 把
数组类 job（`IJob`/`IJobFor`/`IJobParallelFor`/`IJobParallelForBatch`）转译为 native 并运行。
`IJobChunk`/`IJobEntity`/`SendEvent` 仍属 ECS 能力（类型定义在 `EntJoy.ECS` 内，无引用时无法表达）。

**实现**：生成的 bindings 里三处 ECS 相关发射改为**按 job 种类条件化**——
`using EntJoy.ECS` / `using EntJoy.ECS.JobSystem`、`ChunkJobFuncDelegate`（形参含 `ChunkJobData*`）、
以及数组 job 的 `Schedule_*` 签名里那个**从未被使用**的 `World world = null`（数组 job 跑在裸 JobSystem 上，
没有 World 概念；ECS 类 job 的 `World` 参数与多 World 支持**保持不变**）。

**自校验不变量**：见 §4 的 **NT029/NT030** —— 解耦不再只靠"仓库内守卫项目跑一遍"来保证，
生成器自身会在每次生成后核对"是否引用 ECS"与"生成物是否含 ECS 符号"是否一致。

**包分发（prebuilt-native 模式）**：`EntJoy.Jobs` 包内含预编译 `NativeDll.dll` + 链接套件
（`NativeDll.lib` + 头 + `tasksys.cpp`）+ 分析器 + MSBuild 任务；包 props 会设
`EntJoyPrebuiltNativeDir`，生成器据此产出**只编 `NativeTranspiled`、链接包内 `.lib`** 的 CMakeLists
（不再 `add_library(NativeDll …)`、不编 imgui）⇒ 消费者**不需要** NativeDll 源码、也不需要 imgui 子模块。
写法与配置细节见 [Native Job：怎么写、怎么配](Native-Jobs-Guide.md)。

## 8. 第五批修复（2026-09-13）：三处"语法对、语义错"的转译缺陷

> 共同点：都不是编译错误，而是**生成的 C++ 语义与 C# 不一致**（前两个静默错值、第三个只在 unity build 分组变化时才报错）。
> 三者都是"框架侧通解修复"，消费方代码已还原成直白写法。

### 8.1 整数字面量后缀：C# 的 `long`/`ulong` 是 64 位，C++ 的不是

| 项 | 内容 |
|---|---|
| 现象 | 原生内核算出的位图/掩码**静默错值**：50,000 实体 enable 位图 782 个字里 781 个字错；体内探针 `(int)((1UL << 40) >> 32)` 实测 **-4**（C# 语义应为 **256**） |
| 根因 | 数值字面量 token 原样输出 ⇒ C# `1UL`（`ulong`，64 位）→ C++ `1UL`（`unsigned long`，**Windows/LLP64 下 32 位**）。`1UL << b`（b 可达 63）触发 `shift count >= width of type`（UB，clang 按 `& 31` 折叠）。`1L` 同理（C++ `long` 32 位） |
| 独立复现 | 把生成的循环抄成独立 clang-cl 程序（`/O2`）：`word0=0x00000000FFFFFFFF popcount=25006` + 警告 `shift count >= width of type`，与消费方输出逐位一致 |
| 修法 | `StatementTranslator.NormalizeNumericLiteral(text)` 钩子（默认恒等 ⇒ ISPC 不受影响）；C++ 后端覆盖：`UL`/`LU` → `ULL`、`L` → `LL`（`U`/`u` 两语言同为 32 位，保留）。十六进制分支同样过钩子（`0x1UL` → `0x1ULL`） |
| 自检 | 生成产物里出现 `1ULL` / `0ULL`；消费方体内探针回到 256，位图 782 字全对 |

**写代码时的建议**：64 位掩码/移位一律用 `1UL << b` 这类**C# 语义**写法即可（转译器负责后缀），
不要再为了"稳妥"手写 `(ulong)(1)` 之类的绕法。

### 8.2 `ref` 局部已支持（此前在 `Nullable=enable` 下打崩生成器）

- 形态：`ref EntityLocateB e = ref Lookup.Locate[id];` → C++ `EntJoy::ECS::EntityLocateB& e = Lookup.Locate[neighborId];`
  （`StatementTranslator.TranslateLocalDeclaration`：`RefTypeSyntax` ⇒ 输出 `T&`，并把初始化器的 `ref` 前缀剥掉）。
  引用即引用 ⇒ 体内后续赋值天然写回，**不需要**退出时回写。
- 为什么以前必须绕：`Nullable=enable` 下 `GetTypeInfo(Type).Type` 对 `ref T` 返回 null
  ⇒ 旧代码把它直接喂给 `MapCSharpTypeToCpp`（NRE）⇒ 生成器整体崩溃（`CS8785`）⇒ bindings 不生成 ⇒
  消费方连坐 `CS0234: 命名空间 "NativeTranspiler" 中不存在 "Bindings"`。
- 现在的防线：类型解析回退到**声明符号类型**（`ILocalSymbol.Type`）；真解析不到才报 **NT027**（error）；
  生成器任何未捕获异常报 **NT026** 并把堆栈落盘。
- ISPC/其它后端同样走基类的这条路径（本轮未改 ISPC 的字面量行为）。

### 8.3 生成的 job 头文件必须包含"体内用到的"用户结构体

- 现象：`no member named 'X' in namespace 'Y'` —— 体内 `LPos* p = …` 会写出**全限定 C++ 名**，
  但 job 的 `.h` 没 include `Y_X.h`。
- 为什么长期没暴露：unity build 把该类型头文件从**别的 TU** 带了进来 ⇒ 依赖编译顺序"偶然可见"，
  本轮新增文件改变 unity 分组后才显形。
- 根因：`CppJobGenerator.CollectJobStructIncludes` 只从**字段类型**收集，且泛型只在"EntJoy 容器类型"时递归
  ⇒ `NativeComponentLookup<T>`（非容器）的实参、以及体内局部类型都不收集。
- 修法：泛型**一律先递归实参**（EntJoy 容器类型仍提前返回；EntJoy 自身的泛型继续走原"结构体头文件"分支）。

### 8.4 IJobEntity 原生体改用 `CppEntityStatementTranslator`

- 现象：原生 `IJobEntity` 体内写 `Out[i] = …`（`Out` 是 `NativeArray<int>` 字段）报
  `use of undeclared identifier 'Out'` —— 生成函数的形参其实叫 `Out_ptr`。
- 根因：IJobEntity 的 Execute 体用了**基类 `StatementTranslator`**（它不认识"job 字段 → 生成函数形参"的映射），
  只靠字符串替换处理组件参数。
- 修法：新增 `CppEntityStatementTranslator : CppPointerStatementTranslator`（容器字段 → `_ptr`/`_length`、
  `GetUnsafePtr()` → `_ptr`、指针字段 → `_ptr`），并**关闭 wrap-safe int 算术**
  （IJobChunk 路径本来就带 wrap-safe；IJobEntity 既有产物是裸算术，保持原形态避免无谓回归）。
  Standard / EntityChunk 两处生成点统一换用。
- 验收：原生 IJobEntity + `NativeArray` 辅助表 + `Entity` 参数逐实体不一致=0
  （样例 `samples/EntJoySample/13_EnableBitMapNative` 第 [8] 段）。

---

## 9. 代码生成开关的实测边界（2026-09-16，来自一个 1M 单位真实内核的配对实验）

> 来源：Godot/EntJoy 项目 `CPUBattle`（100 万单位、8Hz、15 worker、同一冻结状态）对 `MeleeSimJob` 的成对实验。
> 方法：**同会话 + 逐轮交替臂序 + n≥6–8**，两臂只差一个变量（除注明外两臂同一 `NativeDll`）；判据为 Melee 段中位比值（A/B）。

### 9.1 唯一有效的方向：让同 TU 代码能内联

| 做法 | 实测 | 说明 |
|---|---|---|
| **unity-build 批大小阈值**（`≤96 拆批`）→ 169 个生成文件被拆成 **13 个 TU** | Melee **−10.0% / −9.6%**（两次独立验收） | 生成内核调用的静态辅助函数落在**别的 TU** ⇒ 无 LTO ⇒ 无法内联。阈值已由 `96` 改为 `512`（本仓提交 `426c048`）⇒ 发射件变为 `CMAKE_UNITY_BUILD_BATCH_SIZE 0`（单 TU） |

### 9.2 其余"代码生成侧"开关：本工程实测为中性或负（**别再重复试**）

| 开关 / 做法 | Melee 中位比值 | 判读 |
|---|---|---|
| `-O3 -funroll-loops`（只加在 NativeTranspiled） | 1.0009 | 中性 |
| 值绑定 `const T& X = *X_ptr;` → `const T X = *X_ptr;` | 1.0287（5/6 轮更差） | 负 |
| 指针别名声明单点下沉 / 按使用块复制下沉 | 1.0402（4/6 轮更差） | 负 |
| 形参打包（96 → 65 形参，`ENTJOY_PACK_SCALARS=1`） | 1.0005 | 中性 |
| ~~NT024~~ | 已移除 | 早期结论"AutoSIMD 在 IJobParallelFor/IJobFor/IJob 上慢 ~10%"未被复现：简单元素级算式与标量持平（±5%），整数/分支/超越函数上快 2~10 倍。是否启用由调用方按形态决定，不再要求声明 `EntJoyAutoSimdMeasured` |
| **`-mllvm -inline-threshold=2000`**（把剩余 4 处外呼也内联） | **1.1132（8/8 更差）** | 负，且很重 |
| **PGO**（`-fprofile-instr-generate` 训练 + `-fprofile-instr-use`） | **1.2224（8/8 更差）** | 负，且很重 |

**规律**：只有"**减少外呼**"为正；任何"**往内核里再加代码**"（更激进内联、PGO 引导的更激进内联/展开）都明显为负 —— 该内核已贴在**寄存器/栈流量极限**上（其栈引用密度 ~26%，元素循环里同时存活约 22 个值 vs ~14 个 GP 寄存器）。

参考对照：同算法在 Unity Burst（AOT/AVX2）下为 **1465 条指令**，本框架为 **1891 条（多 29%）**；但**外呼数（8 vs 7）、栈引用密度（26.8% vs 26.2%）、浮点算术（141 vs 142）三项都与对手持平**——多出来的 ~425 条集中在**整数搬移（+146 `mov`）、地址计算（+54 `lea`/`movsxd`）、条件判断（+62）与分支（+84）**。⇒ 差距在"搬数 / 算地址 / 再判一次"这一层，不在数学、不在调用、不在溢出。生成内核的**静态普查**（指令数 / 栈引用比 / 外呼数 / **按类别的指令构成** / 函数体字节）在本项目中是发现这类结构性缺陷最快的手段，建议纳入回归夹具。
⚠ 统计口径：**分词后按操作码字段**归类，不要用行首/行内正则猜指令 —— 曾用 `-match '^call'` 匹配以地址开头的行，把外呼数恒算成 0，从而写出"对手 0 外呼/完全内联"的错误结论。

### 9.2b 接管复核（2026-09-26）：`+29% 数据搬运` 能否用生成器局部改动解决 → **不能**（有证据）

一审结论"补对齐/非负/无别名事实"这句**不能照做**，逐条复核如下（工具 `tools/CodegenAsmProbe`，MSVC `/O2 /arch:AVX2`）：

| 设想的事实 | 复核结果 |
|---|---|
| **无别名**（给分量指针加 `__restrict`） | 铺开后 15 内核合计仅 **−2.1% 指令**（`mov` −6.7%，但 `lea/movsxd` **+2.0% 反升**），且 `snap_autosimd_chunk` **回归 +56.5%**；别名判定本身也不完整（同一 `NativeArray` 二次绑定、带副作用索引时都不该加）⇒ 已把 `RESTRICT` 宏定义为空（见 `src/NativeDll/NativeGeneratedSupport.h`，保留宏名便于后续逐处收窄再启用） |
| **对齐**（`__assume(ptr % 64 == 0)`） | **不成立**：分量指针来自 `componentArrays[]`，框架**没有** 64B 对齐保证 ⇒ 该 `__assume` 是 UB 提示（编译期可据此丢弃边界处理）。没有可安全补的对齐事实，生成器不发射任何对齐提示 |
| **非负**（`__assume(idx >= 0)`） | 同样无契约保证（调用方可传负 `__startIndex/__count`）⇒ 不可加 |
| **减少整数搬移**（值绑定 / 别名声明作用域收窄） | §9.2 已实测为负（1.0287 / 1.0402） |

**普查可复现性（同一次复核内验证）**：同样的生成物 + 同样的 flags 连跑两次，9 个非 `@emit` 内核**逐项完全一致**（例：`melee_pack` 310 / mov 85 / lea 32 / cmp 31 / branch 40 —— 两次相同）⇒ 该仪器可用于 before/after 决策。
⚠ 但**两臂必须都刷新 `@emit` 语料**：`-SkipSnapshot` 那一臂会静默丢掉 6 个 `@emit` 内核（TOTAL 1548 vs 1955），TOTAL 直接不可比（实测踩到）。

**本仓当前（提交 `62d892d`）Melee 形状内核的定格数据**（fixture `BenchMeleeScanPackJob`，MSVC `/O2 /arch:AVX2`）：
`total 310`、`scaffold 188（60.6%：mov 85 / lea+movsxd 32 / cmp+test 31 / j* 40）`、`fpArith 10`、`fpMove 42`、`call 0`、栈引用 24.2%、函数体 929 B。

**判读（可执行结论）**：多出来的 425 条**集中在标量脚手架**，机制是"元素循环里同时存活约 22 个值 > ~14 个 GP 寄存器"⇒ 溢出/重载/地址重算，属**后端寄存器分配与活跃区间**问题，**不是**生成器少写了几条语句。所有已试的生成器局部改动（restrict / 值绑定 / 别名作用域 / `-O3 -funroll-loops` / 内联阈值 / PGO / 形参打包）实测**中性或为负**；因此：
1. **不要再尝试**"在生成代码里补舍入/对齐/非负假设"这类局部补丁 —— 无安全事实可补，且历史尝试全为负；
2. 想真正收敛这 29%，只剩两条路：**（a）改内核源码以缩短活跃区间**（属内核/样例工作，非生成器）；**（b）宽 SIMD 形状改走 ISPC 后端**（`Target = Ispc`，框架已支持，见 §7/§8）；
3. 任何后续尝试**必须**用同会话交错 A/B 的**墙钟**判定，不能只看普查指令数 —— `__restrict` 正是反例：指令 −2.1% 却无墙钟收益、还带来单内核 +56.5% 回归。

### 9.2c B2 内核结构实验（2026-09-27）：逐格元数据预计算 → 静态指令 −4.8%，**墙钟无收益**

路线（a）"改内核源码以缩短活跃区间"在本仓的唯一可测载体是 Melee 形状的**夹具内核**（外部工程那个
内核源码不在本仓）。本轮把 §9.2b 判读指向的方向做成一支实验臂并量到底：

- **实验臂**：`tools/NativeTranspilerFixture/BenchOffsetsJob.cs` 的 `BenchMeleeScanOffsetsJob` ——
  与 `BenchMeleeScanPackJob`（= 普查里的 `melee_pack`）**逐行相同**，只改一处：把热循环里逐格计算的
  `j % 9 - 4` / `4 - j / 9` / `oy * cellsW` 换成调用方预计算的 `CellDelta[jj] = ox - oy * cellsW`
  ⇒ 循环体少一次 `ScanOrder[jj]` 载入、两处"除以 9"的魔数乘序列、一次乘法。
- **语义等价**：bench 模式用同一输入 + 每臂前置状态清零（该内核会读回自己写下的 `KD2` 槽位，清零是
  公平 A/B 的前提）对拍 `KD2` 与 `KPeer` 校验和，**逐位相同**（`Report(...)` 计入夹具断言门）。

**普查（MSVC `/O2 /arch:AVX2`，`tools/CodegenAsmProbe`，`-KernelFilter melee`）**

| kernel | total | mov | lea* | cmp | branch | scaffold | stack% | bytes |
|---|---|---|---|---|---|---|---|---|
| `melee_pack`（基线，**与 `e1-base.json` 逐项相同**） | 310 | 85 | 32 | 31 | 40 | 188 | 24.2 | 929 |
| `melee_offsets`（本变体） | **295** | 83 | **29** | 30 | 40 | **182** | **21.0** | **890** |

⇒ total **−15（−4.8%）**、scaffold **−6（−3.2%）**、函数体 −39 B、栈引用 24.2% → 21.0%。
（`melee_pack` 与 `e1-base.json` 完全一致 ⇒ 该仪器与本轮的生成物/标志可复现。）

**墙钟（同会话交错 A/B：8 对、臂序逐对交替、每臂 6 次重复 × 1e6 元素）**

| 臂 | median | p95 |
|---|---|---|
| `melee_pack` | 164.9 ns/elem | 178.8 |
| `melee_offsets` | 162.6 ns/elem | 181.8 |

对级比值 `off/pack` 落在 **0.93–1.11**、中位 ≈ **0.99** ⇒ **测不出收益**（该夹具自身噪声地板 ~±10%，
见 `CodegenAsmProbe/README.md`）。

**判读**：静态指令砍掉 ~5% 却不改变墙钟 ⇒ 本形状是**内存/延迟受限**（~165 ns/元素由
`CellStart[hash]` / `SortedIndex[s]` / `Positions[i]` 的随机访问主导），与 §9.2b 的结论一致：
多出来的脚手架**不是墙钟瓶颈**（属后端寄存器分配与访问模式问题），也再次证明 §9.2 的规则——
**不能用静态指令数替代墙钟判定**。

**复现**：
`dotnet run --project tools\NativeTranspilerFixture\NativeTranspilerFixture.csproj -c Release -- bench`
（打印 8 对交错 A/B + 中位/p95 + 两条等价性断言；已并入本轮门禁 `fixture-bench`）；
普查用 `tools\CodegenAsmProbe\probe.ps1 -KernelFilter melee`（`kernels.txt` 已追加 `melee_offsets` 条目；
⚠ 普查工具与基线不在版本库，见未决清单 #3）。

**剩余（仍未收敛的 29%）**：真正要收敛的是**外部工程那个内核**（1M 单位真实内核，源码不在本仓），
本轮只能证明"这类可静态消掉的逐格整数运算不是瓶颈"；另一条路 ISPC 后端在该外部工程上的实测是
**负收益**（§5：Cpp 113–119 ms vs ISPC 129–133 ms），故本仓 **B2 到此为止**：生成器侧杠杆（§9.2 的
"不要再试"清单）与内核结构侧的可静态消项均已量到底，剩下的只有"在真实内核上做数据布局/访问模式
重构"这一件仓外工作。


**换工具链版本已验证无用（2026-09-16 实测）**：VS 自带 clang **19.1.5** 与官方 **LLVM 23.1.1**（独立解压、`-DCMAKE_CXX_COMPILER` 指定）编译同一份生成物 ⇒ **整个 DLL 的指令流逐条相同**（18,073 条；Melee 内核 1891 条/9360 B/栈引用/外呼数/类别计数全等）。
⇒ **不要靠升级 LLVM 版本来改善内核代码质量**；差距在**喂给 LLVM 的 IR 与选项**（Burst 从 IL 生成 IR 时带别名/对齐/假设元数据，而生成代码目前只给了 `__restrict` 形参）。~~下一步应做的是在生成代码里补对齐/非负/无别名事实~~ ⚠ **这句已被 §9.2b 的复核推翻**（对齐/非负无契约可依、`__restrict` 实测为负）——请以 §9.2b 的结论为准。
⚠ 换工具链或被跳过时的两个陷阱：`NativeCompileTask` 有"输入哈希未变即跳过"的早退门；CMake 缓存会沿用已记录的编译器路径（工具集名不变就不 reconfigure）⇒ 换工具链**必须先删 `build\`**。

**采样佐证（WPR CPU profile，同一次运行，需管理员）**：进程级 168,168 个采样点中，**生成内核（NativeTranspiled.dll）占 76.3%**、托管宿主 8.3%、**框架运行期（NativeDll.dll：JobSystem/Collections/调度）只占 8.2%**、其它 ~7%。
内核内 **MeleeSimJob 占生成内核的 64.3%**，而其内部 **67% 的采样落在候选内循环**；该循环里 **20.7% 的采样点落在带栈操作数的指令上**（形参/基址重载、循环状态溢出），最热单指令则是 d² 计算链与门控（`vsubps` 5.3% / `vucomiss` 5.1% / `vmovshdup` 4.5%）。
⇒ 结论：**"优化框架运行期"的量级上限≈8%；生成代码那 76% 属后端代码生成质量**，与上面的开关结论一致。

**框架运行期再拆一层（同 trace，`NativeDll.dll` 13,777 采样点）**：**87.8%（占进程 7.19%）落在同一条 worker"等活"自旋循环**（`ChaseLevScheduler::WorkerLoop` park 段，`pause; dec eax; jne` + 双队列 head/tail 检查），在 15 个 worker 上均匀分布（每线程约 3.6% 的时间）≈ **1 个核当量**；`JobSystem_Complete` ≈3.9%、其余内部函数/调试钩子 ≈8.3% ⇒ **框架真正的簿记工作只占进程 1.0%**。
⚠ 但这条自旋**不该动**：`ENTJOY_SPIN_BUSY` 8192→256 的配对 A/B 是 1.0115 / 1.0067 / 1.0004（无收益），机制是 Zen 4 的 `_mm_pause` 会让出 SMT 执行槽、不吃内存带宽 ⇒ **"烧掉的 CPU"不等于墙钟成本**；本采样只把它量化为 ~1 core 并再次确认它不是成本。

### 9.3 量测这类改动时的四个坑（本项目实际踩过）

1. **构建期开关必须强制重编**：`dotnet build` 增量命中时**生成器根本不跑**（实测 4.4 s 空跑、发射件未变）⇒ 加 `--no-incremental`；且环境变量会被 **MSBuild 复用节点粘住** ⇒ 设/清变量前 `dotnet build-server shutdown`。
2. **改 job 字段列表 = 改原生 ABI**：此时 A/B **不能只换原生 DLL**，必须同时换托管程序集（绑定签名来自生成代码），否则两臂当场全废（实测 8/8 轮 INCOMPLETE）。
3. **栈流量统计必须 `[rsp]` + `[rbp]` 一起数**：clang-cl 默认省略帧指针、Burst 保留 rbp 帧；只数 `[rsp]` 会得出"对侧少 6 倍"的假象（真实两侧相同）。
4. **不要拿二进制哈希当"是否同一版本"的判据**（PE 时间戳/常量地址会变）；等价性用同会话配对性能 + 生成物比对。
5. **普查工具的两臂必须对称刷新语料**：`probe.ps1 -SkipSnapshot` 会静默丢掉 6 个 `@emit` 内核（TOTAL 从 1955 掉到 1548）⇒ TOTAL 不可比；只有 `-KernelFilter` 收窄时必须确认两臂过滤一致。

## 10. 生成物清理（D1）的契约：**只删自己写出的文件**（2026-10-07 修）

`PruneStaleGeneratedFiles` 的作用是"删掉本次没生成、但上次遗留的产物"，口径是
`SharpNative_*` + 扩展名 `.cpp/.h/.ispc`，判据是"**在不在本次写出集合里**"。
这个口径曾经吃掉**别人的产物**，代价是每次重新生成都重编一次全部 ISPC：

- `SharpNative_<X>_ispc.h`（含 `_mt` 多目标变体 `<X>_mt_ispc.h`）是 **`ispc.exe -h` 的输出**，
  在生成的 CMake 里声明为 `add_custom_command(OUTPUT …)`；**生成器从不写它** ⇒ 它永远不在写出集合里
  ⇒ 每次生成都被删 ⇒ CMake 判定 ISPC 步骤输出缺失 ⇒ **31 个 `ispc.exe` 全部串行重跑**（每次 ~0.4 s）。
- 实测（`EntJoySample`，改一个 job 体的一个常量）：生成后 `*_ispc.h` 数量 **0**，
  直接 `cmake --build … --target NativeTranspiled` **15.9 s / ISPC 31 次**，端到端 `dotnet build` **19.8–22.8 s**。

**修后的规则**：`<X>.ispc` 仍是本次期望产物 ⇒ 保留 `<X>_ispc.h`；`.ispc` 真没了（job 被删）才连头一起删。
同一处改动实测：头数 **31**、原生 **2.80 s / ISPC 0 次**、端到端 **9.5 s**；
D1 原目的未削弱（用伪造的 `.ispc` + 同名头验证过：两个都被清掉）。

**对消费者的含义**：`SharpNative_*_ispc.h` 归 **ISPC 编译步骤**所有，不是生成器的产物 ——
任何"按前缀清理生成目录"的工具/脚本都必须把它们排除；删它们不会报错，只会让下一次原生编译整份重做。
另：交付档的 UNITY 批大小保持 `0`（单 TU）。曾为此加过一个 `EntJoyNativeUnityBatch` 开关，
同日撤销 —— 拆批实测反而更慢（同一处改动：单 TU 2.70 s / 18 个小批 4.89 s），
见 [Gates-and-Flags.md](Gates-and-Flags.md) E 节与 §9.1 的内联结论。

## 11. 产物发布的契约：一次事务、原子落盘、发布前自检

生成期间的全部写入与删除都只入账（`CodeGenIo.BeginTransaction` → `CommitTransaction`），
生成中途抛异常或被取消时 `AbortTransaction` 丢弃全部入账内容，磁盘保持生成前的状态。
因此不会出现"一部分 job 文件是新的、一部分还是旧的、`CMakeLists.txt` 没更新"的半套产物；
这类故障与具体哪个 job 无关，只能由整份产物的判据兜住。

不变量：

- **单文件原子**：写同目录 `<name>.nt-tmp` 再 `File.Replace`/`Move`。进程在写入中途被杀时，目标文件只会是旧内容或新内容，不会是半截。
- **内容未变不写**：与磁盘一致的文件跳过（时间戳不更新 ⇒ 不触发无关重编）。
- **发布前自检**：CMake 会消费的每个生成单元（`cppFiles` + `ispcFiles`）必须存在且非空，否则整体放弃，缺失/空文件列进 NT026 消息。
- **事务内读回自己的产物**：必须走 `CodeGenIo.TryReadGeneratedText`（入账内容优先于磁盘）。当前唯一的这类读点是 `CmakeGenerator.GetIspcDependencies` 解析 ISPC include 图；新增读点若直接 `File.ReadAllText`，读到的是上一轮的旧文件，表现为 CMake `DEPENDS` 静默缺项。
- **发射顺序确定**：静态方法按生成名排序后发射，`HashSet` 迭代顺序不进入产物。同一输入重复生成，原生源逐字节相同。
- **取消**：`SourceProductionContext.CancellationToken` 在方法与 job 循环入口检查，`OperationCanceledException` 原样抛出，不折算成 NT026。
- **并发**：事务是锁保护的 `GenerationScope`（入账表 + 产物登记），Job 翻译在 `Parallel.For` 里跑，worker 通过 `CodeGenIo.AttachScope` 挂到同一个 scope。`Parallel.For` 会用调用线程执行迭代，所以每次迭代必须**恢复**进入前的 scope —— 无条件置空会把父线程的事务一起抹掉，后续自检与提交就看不见已入账内容（表现为 NT026 报「产物缺失」）。

回归防线在 `tests/NativeTranspiler.Tests/EmitPublishContractTests.cs`：清单完整性、无 `.nt-tmp` 残留、重复生成逐字节一致。

## 12. 用户结构体合并成单文件

全部用户结构体定义合并在 `EntJoyGeneratedComponents.h` 与 `EntJoyGeneratedComponents.ispc`，
不再每个结构体一对文件。定义顺序由 `NativeTranspiler.OrderStructsForDefinition` 给出：
被字段引用的类型排在前面（合并后没有 per-file include 兜底），同层按结构体基名排序以保证发射确定。
C++ 侧每个结构体仍带 `static_assert(sizeof(...) == <C# 计算大小>)`，布局错了在编译期失败。

生成器把生成目录顶层里、带本生成器结构体标记（C++ 侧 `Size mismatch for`、ISPC 侧 `__ENTJOY_ISPC_` 守卫）、
且不在本次期望集合里的 `.h`/`.ispc` 一并删除，因此布局变更或样例集切换遗留的旧文件不会堆积。
`*_ispc.h` 归 ispc.exe 所有，去留只看对应 `.ispc` 在不在。

## 13. 生成耗时分布，以及"按 struct 增量输出"为什么不作为方向

`EntJoySample` 全量重生成（117 个 job、247 个产物文件）的生成器回调实测 **3.4 s**：

| 段 | ms | 内容 |
|---|---|---|
| 校验 + 依赖收集 + 合并组件头 + ISPC helper | 1010 | `ValidateJobStruct` / `CollectMethodDependencies` / 结构体定义 |
| 静态方法发射 | 104 | |
| Job 发射 | 1637 | C++ 与 ISPC 的 117 个翻译单元 |
| CMake / bat / stamp | 10 | |
| 收尾 | 664 | 发布前自检 + 提交 247 个文件 + bindings |

端到端同一台机器：`dotnet build` 空跑 2.45 s；改动一个 C# 文件（生成器强制重跑）8.4–9.2 s。

"按 struct 增量输出"不作为优化方向：§12 已把结构体文件合并到 2 个，输出层没有 struct 粒度；
48% 的时间在 Job 翻译，而翻译必须算出文本才能判断内容变没变；
Roslyn 的 per-item 缓存又被 `CompilationProvider` 整体失效（任何 `.cs` 改动都产生新的 Compilation），
按内容哈希跨轮缓存则在"被调用的静态 helper 体变化 / 组件布局变化"时给出陈旧产物。

**Job 翻译与校验都已并行**（16 逻辑核，产物逐字节不变）。上表是并行前的分相数据。

当前一次完整回调的分相（插桩，16 逻辑核）：依赖收集 **6–25 ms**（原 85–170 ms）、校验 **55 ms**（串行时 385 ms）、
用户结构体收集 **65 ms**（原 206 ms）、结构体与 ISPC helper 发射 5–20 ms、静态方法约 100 ms、
Job 翻译 270–470 ms（已并行）、bindings **130 ms**（原 616 ms）。
合计 **0.55–1.0 s**，区间来自机器负载差异；同一份数据跨轮不可相减，只能看量级。

依赖收集的并行只加锁去重集合与诊断列表这两个共享结构，递归本身按根并发；
每个方法仍然只分析一次，诊断集合与串行时相同（顺序可能不同）。

三处并行都按**索引顺序**合并结果，诊断顺序与发射顺序与串行时逐项一致。

Job 翻译的 CPU 分布（117 个 job，累加）：实现体 1565 ms、adapter 663 ms、ISPC 源 224 ms、wrapper 46 ms，
合计约 2.5 s CPU；16 逻辑核上墙钟 270–470 ms，≈8× 并行效率（SMT 与字符串分配所致）。
再往下压要合并三套 translator 的公共分析，属于明确不做的范围。

收尾的开销不在 I/O 也不在 Roslyn 解析，而在**生成 bindings 文本本身**。
`__NativeExportSlot` 把这套"按代次刷新的函数指针缓存"从每个入口 14 行收到 2 行，
产物从 875 KB / 11013 行降到 728 KB / 7991 行（−17%），生成段 659 → 616 ms。
要再往下压，得看 `BindingsGenerator` 里逐 job 的符号分析，而不是继续删文本。

`GenerateBindingsClass` 里三段与 job 无关的输出（静态委托字段、静态构造函数、Schedule/DllImport/字段写入器）
都按 job 并行发射到各自缓冲，再按索引顺序拼接，产物与串行版**逐字节相同**（728 KB，sha256 一致）。
117 个 job 下：616 ms → **130 ms**（静态委托字段 122→38、静态构造函数 179→39、其余 305→53）。

用户结构体的收集（`CollectUserStructTypes`，要遍历每个方法的语法树取局部变量类型）也按根并行：
每个方法/Job 各自展开闭包后并集，**206 ms → 65 ms**。并集顺序不影响产物 ——
`OrderStructsForDefinition` 按拓扑排序 + 序号 tiebreak 决定最终顺序。

给 `ComputeJobFieldMarshal` 加缓存**无效且不安全**：单次生成内每个 job 只被问到 4 次，不构成热点；
而用 `[System.ThreadStatic]` 缓存以 `INamedTypeSymbol` 为键，会在同线程的下一次编译里命中陈旧结果
（`SymbolEqualityComparer` 把不同编译中的等价符号判为相等），实测直接让 57 个测试失败。
要在这一层做记忆化，缓存必须绑定到单次生成、并在所有退出路径上清空。

## 14. Job 翻译路径的成本构成（重构前置调查）

117 个 job 的翻译 CPU 合计约 **2197 ms**（累加，插桩 `Interlocked`）：实现体 1565、adapter 663、ISPC 源 224、wrapper 46。
单 job 墙钟分布极不均：**最大 115 ms、中位 7 ms、p90 35 ms**。墙钟 270–470 ms ≈ CPU / 8，
即已压在物理核数量上（16 逻辑核 = 8 物理核 + SMT）——**调度的余量已经用尽，只能减 CPU**。

三个候选热点逐一量过，结论与直觉相反：

| 候选 | 实测 | 判读 |
|---|---|---|
| adapter 内联同一 Execute 体 ⇒ 重复翻译 | 只发生在 **15 个**非 AutoSIMD chunk job，合计 **49 ms CPU** | 占 job CPU 的 2%，**不值得动** |
| 三套 translator 的体翻译是大头 | `StatementTranslator.Translate` 的全部调用合计 **434 ms**（含静态方法发射），约占 job CPU 的 18% | 翻译本身不是瓶颈 |
| 每 job 的 include / 依赖收集 | `CollectJobStructIncludes` + `CollectAllCalledStaticMethods` 合计 **342 ms CPU** | 不到三成 |

⇒ 余下约 **1.2 s 摊在"包住体的那层发射代码"**：形参列表、局部变量声明、掩码与字段绑定、包装函数。
下一步是把函数级发射（`GenerateBatchFunction` / `GenerateChunkFunctionStandard` / `GenerateSingleFunctionStandard`）
按段打点，而不是重写 translator —— 在拿不到单点大头之前，重写只会换一种方式分摊同样的成本。

**函数级发射的分摊**（同一轮的累计 CPU，两种机器负载下占比一致）：

| 发射器 | 占 impl CPU |
|---|---|
| `GenerateBatchFunction`（含 bool 变体） | **最大**，约为 chunk 两条路径之和 |
| `GenerateChunkFunctionSIMD` / `GenerateChunkFunctionStandard` | 次之 |
| `GenerateSingleFunctionStandard` / `GenerateEntityChunkFunctionStandard` | 各约一成 |

再往下拆 `GenerateBatchFunction`：**`SimdControlFlowGenerator.Generate(scalarBody)` 占它的 72–73%**，
体翻译只占 7–8%。也就是说 AutoSIMD 的**文本级向量化**才是 Job 翻译里最大的单点，
bool 变体现在只跑一遍：每个 job 发一份 `template<bool __b_<Field>…>` 实现体，各组合是实例化包装（不再按 2^n 份重复发射）。入选条件是 bool 位于循环体内的条件（循环外不特化），且最多 2 个；非 MT 的包装为 TU 内 static。

⇒ 优化目标改为 `SimdControlFlowGenerator`，不是 translator。

再拆一层（`OuterSimdGenerator.Generate` 内部，CPU ms）：

| 子步骤 | ms | 占该函数 |
|---|---|---|
| `SimdVariableAnalyzer.Analyze` | 9 | 2% |
| **`SimdControlFlowGenerator.Generate`** | **309** | **85%** |
| `EmitOverlapTail`（重叠尾块） | 44 | 12% |
| `RemainderLoop` / `GeneratePerLane` | 0（样本里 0 次回退） | — |

变量分析只要 9 ms，说明"分析一次缓存给所有 bool 变体"没有价值；
成本落在**向量代码生成**本身（`SimdControlFlowGenerator` + `SimdExpressionTranslator` 系列）。

跨切面的公共助手也量过：`MapCSharpTypeToCpp` 在整次生成里被调用 **3792 次、合计 18 ms**，
缓存没有价值。到此为止，Job 翻译的 CPU 分布可以完整列出（同一轮、单位 ms CPU）：

| 组成 | ms | 占 2197 |
|---|---|---|
| batch 发射 459（其中 OuterSimd 362 → SIMD 控制流 309） | 459 | 21% |
| chunk 发射 430（SIMD 250 + 标准 180） | 430 | 20% |
| include / 依赖收集 | 342 | 16% |
| ISPC 源 | 224 | 10% |
| 静态方法体翻译 + 其余小发射器 | ~740 | 33% |

**结论**：最大单点占 21%，前四项合计 67%，没有任何一处能一次拿掉三成以上。
把 translator 合并或重写，最乐观也只能碰到其中 434 ms（体翻译），而那是功能实现而非重复结构。
因此本方向不再继续做结构性重构；要再降生成耗时，只能逐个发射器做局部微优化，收益按个位数百分点计。

bool 字段按 2^N 生成变体已改为“一份模板体 + 每组合一个包装”，导出名与数量不变，生成文本量随组合数膨胀的问题已消除（`ClosestPoint.cpp` 1287 → 669 行）。

## 15. 整体结构与审查清单（审查阶段 1）

`src/NativeTranspiler` 共 **81 个文件 / 22392 行**：

| 目录 | 行数 | 文件 | 职责 |
|---|---|---|---|
| `Ast` | 1460 | 1 | 语句/表达式翻译基类 `StatementTranslator` |
| `Common` | 4212 | 21 | 类型映射、校验、绑定生成、文件事务、循环与形状分析等横切件 |
| `Cpp` | 5642 | 20 | C++ 后端：发射器 + 指针层翻译器 + 作业适配器 |
| `Simd` | 5050 | 16 | AutoSIMD 向量化（在 C++ 文本之上做） |
| `Ispc` | 4488 | 15 | ISPC 后端 |

依赖方向：`Common` ← 所有；`Ast` ← `Cpp`；`Cpp` ← `Ispc`；`Simd` 只被 `Cpp` 的批量路径调用。
注意 **ISPC 翻译器继承 C++ 指针层**（`IspcStatementTranslator : CppPointerStatementTranslator`），
所以两个后端的语句翻译是继承耦合，不是并列的两套。

审查阶段 1 发现的结构问题（都带证据，尚未改动）：

| # | 问题 | 证据 |
|---|---|---|
| 1 | 文件名与类身份不符 | `Simd/SimdExpressionTranslator*.cs` 六个文件（约 2177 行）声明的是 `partial class SimdControlFlowGenerator` |
| 2 | 巨型静态类 | `Cpp/CppJobGenerator*.cs` 13 个 partial、**81 个静态方法**、约 3250 行；划分轴混着"入口形态/字段/适配器/掩码"，没有单一原则 |
| 3 | 继承链两端失衡 | `StatementTranslator` 1460 行 → `CppPointerStatementTranslator` 664 → 叶子 `CppBatchStatementTranslator` **44 行**、`CppEntityStatementTranslator` **23 行** |
| 4 | 管线与编排混在一个文件 | `Analyzer/NativeTranspilerGenerator.cs`：20–50 行是 Roslyn 管线，135–570 行是产物路径、CMake、bat、stamp 的编排 |
| 5 | 单类无划分 | `Common/BindingsGenerator.cs` 1327 行单类，与它产出的 bindings 的五个区段（委托字段/静态构造/注册/Schedule/互操作）没有对应关系 |

下一步按"改动面从小到大"处理：先做 1（纯机械改名，零语义风险），再做 4（把编排抽出、管线留原处），
2/3/5 需要设计判断，先出提案再动。

**已完成**：

- **#1 已改**：`SimdExpressionTranslator*.cs` 六个文件改名为 `SimdControlFlowGenerator.{Expressions,Calls,Indices,Memory,Operators,Stores}.cs`，与它们声明的类型一致。436 测试全过、产物逐字节不变。
- **#4 已改**：编排里的两块从管线文件抽出到 `NativeTranspilerGenerator.NativeBuild.cs` ——
  `EmitClangBuildScript`（run_clangcl.bat）与 `EmitCmakeLists`（CMakeLists.txt），
  `NativeTranspilerGenerator.cs` 从 631 行降到 **506 行**，只剩管线与发射顺序。
  两处的 bin 目录解析规则**保持各自独立**：CMakeLists 在"已配置/预编译"分支取项目目录上两级，
  bat 一律取仓库根；合并会改变产物（已在方法注释里写明）。

**待做**：#2（`CppJobGenerator` 81 个静态方法的重新切分）、#3。

**#5 已改**：`Common/BindingsGenerator.cs` 1327 行单类按它产出的区段拆成 5 个 partial：
主文件 254 行（只剩 `GenerateBindingsClass` 的编排）+ `Delegates` 211 + `Fields` 188 + `Interop` 301 + `Schedule` 499。
拆分用脚本按"8 空格缩进的方法声明 + 8 空格收尾花括号"切块，再用**行多重集比对**证明没有丢行或改行
（差异只有新文件各自的 4 个类起始花括号）。437 测试全过、产物逐字节不变。

**分模块的形态差异**：`Ispc/` 15 个文件已按主题切分（Calls / ControlFlow / Events / Expressions / Uniformity），
是同目录里最整齐的；`Cpp/` 则切分过碎且轴不统一。三种形态并存是当前最直观的结构债。

**`Ast/StatementTranslator.cs` 已拆**：1583 行单类 → 主文件 207 行（字段、构造、`Translate`/`TranslateBlock`/
`AppendIndent` 等核心入口）+ `Statements` 292 + `Expressions` 514 + `Math` 351 + `Simd` 279。
同样用行多重集比对验证：改动前后非空行数均为 1267、**差异为 0**。437 测试全过、产物逐字节不变。

到这里四个"整块"文件里已处理三个（`NativeTranspilerGenerator`、`BindingsGenerator`、`StatementTranslator`），
只剩 `Cpp/CppJobGenerator` 的 13 个 partial 需要按"入口形态"重新归并。

**`Cpp/CppJobGenerator` 已归并**：13 → 10 个 partial。三个零散文件并入了各自的归属
（`ArrayPointers` 45 行与 `FieldLayout` 71 行 → `Fields`，`AdapterFields` 46 行 → `Adapters`）。
行多重集比对 2699 = 2699、差异 0。437 测试全过、产物逐字节不变。

## 16. 三后端翻译器的耦合关系（阶段 3 提案）

**问题**：ISPC 后端不是并列的第二套，而是继承 C++ 的指针层
（`IspcStatementTranslator : CppPointerStatementTranslator`）。要不要拆成并列？

**数据**：

| 项 | 数值 |
|---|---|
| `CppPointerStatementTranslator` 覆写的基类方法 | 11 |
| `IspcStatementTranslator` 族（5 文件 1341 行）覆写 | 20 |
| 该族调用 `base.` 的次数 | 22 |
| `IspcChunkStatementTranslator`（553 行）覆写 / `base.` | 9 / 9 |

**判读**：31 处 `base.` 调用说明这是**模板方法式的真实复用**，不是图省事的继承。
ISPC 语法属 C 家族，指针语义（`_ptr`/`_length` 绑定、元素访问、成员访问）可以照搬，
差异集中在 uniform/varying 标注与 foreach 分配。

**提案**：不拆。拆成并列基类需要把 11 个覆写的语义抽成独立层，再让两后端各自继承，
31 处 `base.` 调用与 20 处覆写都要重新落位；收益只是"能独立演进"，而现有 ISPC 测试覆盖的是行为、
覆盖不了这种搬迁的回归风险。

**替代措施（已做）**：在 `CppPointerStatementTranslator` 的类注释里写明"ISPC 后端继承本类，
改这里会同时影响两个后端，必须两个后端的产物一起看"。这条比拆类更廉价，且直接对治真正的风险
——有人只跑 C++ 用例就改了指针层。

**重新评估的触发条件**：ISPC 需要偏离 C++ 指针语义的覆写超过 3 处时，再回来做拆分。

## 17. 剩余大文件的判据：看"单方法占比"，不看文件行数

对 ≥450 行的文件逐个统计方法数与最大方法占比（8 空格缩进方法 + 8 空格收尾花括号）：

| 文件 | 行数 | 方法数 | 最大方法 | 占比 |
|---|---|---|---|---|
| `NativeTranspilerGenerator.cs` | 565 | 1 | 544 | **96%** |
| `CppJobGenerator.ChunkAdapters.cs` | 497 | 5 | 401 | **81%** |
| `CmakeGenerator.cs` | 488 | 4 | 396 | **81%** |
| `BindingsGenerator.Schedule.cs` | 499 | 5 | 327 | **66%** |
| `SimdControlFlowGenerator.Memory.cs` | 459 | 14 | 217 | 47% |
| `SimdControlFlowGenerator.Stores.cs` | 479 | 5 | 217 | 45% |
| `CppChunkStatementTranslator.cs` | 973 | **33** | 60 | 6% |
| `SimdVariableAnalyzer.cs` | 640 | 21 | 59 | 9% |

（上表为拆分前的测量值。拆分后：`NativeTranspilerGenerator.cs` 52 行、`CmakeGenerator.Generate` 317 行、
`GenerateJobScheduleMethod` 219 行、`EmitAll` 479 行、`AppendChunkAdapters` 仍 401 行。）

**判读**：文件行数不是判据，**单方法占比**才是。
`CppChunkStatementTranslator` 973 行但 33 个方法、最大方法只占 6%——它是"多而短"，按职责切文件有效但收益中等。
反过来 `NativeTranspilerGenerator.cs` 565 行里 **96% 是同一个方法**（`Initialize` 内联了整个发射序列），
文件本身不长，但**一个 544 行的方法**没有任何可读性边界——这才是最该拆的。

**排序（按可拆分价值）**：

1. `NativeTranspilerGenerator.Initialize` 的 544 行单方法 —— 收益最大，风险也最大（闭包里的局部状态）；
2. `ChunkAdapters` / `CmakeGenerator` / `BindingsGenerator.Schedule` 三个 300–400 行单方法 —— 收益中等，风险低（局部变量少）；
3. 多方法大文件（`CppChunkStatementTranslator` 等）—— 收益低，暂不动。

**第 1 项已做一半**：把 `RegisterSourceOutput` 的 lambda 体整体搬成 `EmitAll(spc, ctx)`
（`NativeTranspilerGenerator.Orchestration.cs`），主文件 **565 → 52 行**，只剩 provider 链 + 一次注册。
这解决的是"管线与发射序列混在一个文件"，**没有**拆散那个 ~500 行的发射方法本身 ——
它的局部变量（`cppFiles`/`ispcFiles`/`userStructs`/`methodsToGenerate` 等）在阶段间共享，
拆成具名步骤要么把它们提成一个上下文对象、要么层层传参，属于真正的重写，风险与收益不匹配。
437 测试全过、产物逐字节不变。

前两类都需要"方法级提取"（把一段逻辑搬到具名方法），不是文件切分，因此不能再用行多重集验证，
只能靠 437 测试 + 产物逐字节一致兜底。

## 18. 未解决项：测试套件的偶发失败

**现象**：本会话中两次观察到全量测试出现失败（一次 1 个、一次 20 个），随后立即重跑全绿。
两次都发生在刚重建生成器程序集之后。

**已做的排除**（均未复现）：

- 空载连跑 3 次全绿；
- 带并发构建负载连跑 8 次全绿；
- 人为触发"重建生成器 → 立刻跑测试"3 次全绿。

合计约 25 次干净通过 / 2 次异常，**无法复现，也未能抓到失败用例名**。

**下次再出现时的取数方式**：用 `dotnet test --logger "trx;LogFileName=run.trx"`，
trx 会把失败用例名与消息落盘，不必依赖控制台输出（前两次正是因为只看了控制台、失败名没截住）。

**判断口径**：在拿到失败用例名之前，不把它归因为"环境噪声"，也不据此改动任何代码。

## 19. 共享局部变量数决定"能不能拆"

对剩下的长方法逐个统计候选接缝两侧的共享局部变量数（接缝切开后，被抽出的那段要用到多少外层局部）：

| 方法 | 候选接缝 | 行数 | 共享局部 |
|---|---|---|---|
| `BindingsGenerator.GenerateJobScheduleMethod` | chunk 调度入口 | 109 | **2** |
| `CppJobGenerator.AppendChunkAdapters` | header+func | 30 | 5 |
| 同上 | inline range | 75 | 10 |
| 同上 | body if/else | 130 | **11** |
| 同上 | entity batch | 42 | **12** |
| `NativeTranspilerGenerator.EmitAll` | job 校验 | 40 | **4** |
| 同上 | 尾部（bindings/marker） | 124 | 12 |
| 同上 | CMake/bat 段 | 71 | 12 |
| 同上 | 结构体与 ISPC helper | 47 | 13 |

**判据**：≤4 能干净拆成带参数的方法；≥5 拆出来就是长参数表，**先做共享状态收敛再拆**，否则签名噪音盖过收益。

已按此判据完成：`CmakeGenerator.Generate` 拆三段（396→317）、`GenerateJobScheduleMethod` 拆 chunk 调度入口（327→219）、
`EmitAll` 拆 job 校验（535→479），并修掉 `EmitAll` 方法体首行与注释粘连的格式问题。

`AppendChunkAdapters` 与 `EmitAll` 的其余接缝都在 10 以上共享局部，按上述判据暂不拆。

**为什么不用"状态对象"统一收敛**：把 20 个局部搬进一个可变状态类，会让一个线性流程变成
"一个可被 8 个方法改写的共享状态"，可读性收益未必为正——线性流程加阶段注释本身是可读的。
只有当某段的边界能被**纯函数**表达（输入明确、无副作用）时才值得抽，例如本轮抽出的
`ValidateJobStructsAndReport`（输入 4 项、输出 1 个集合 + 1 个计数）。

### 19.1 缩进记账：`GenerateSIMD_AosDist` 净增一级

抽公共循环开头时发现三条 SIMD 归约路径的 `_indentLevel` 增减**不对称**：

| 方法 | 自身 `++` | 自身 `--` | 共享开头贡献 | 净变化 |
|---|---|---|---|---|
| `GenerateSIMD_AosDist` | 1 | 2 | +2 | **+1** |
| `GenerateSIMD_Sum` | 1 | 3 | +2 | 0 |
| `GenerateSIMD_Reduction` | 1 | 3 | +2 | 0 |

调用点（`StatementTranslator.Simd.cs:126-146`）自己 `++` 一次、分支返回后 `--` 一次，
默认被调方法净变化为 0；AosDist 净 +1 意味着它的**调用方也补不回来**，此后同一函数体内
发射的每一行都多缩进一级，它的两个收尾 `}` 也落在同一缩进。

**影响面**：仅空白。`AppendIndent` 只发射空格（`StatementTranslator.cs`），生成的 C++ 忽略缩进。

**已修**：在第二层收尾前补一次 `_indentLevel--`，使该方法净变化归零（与调用点的 `++`/`--` 对称）。

**实测影响**：补上之后 437 测试全过、248 个生成物**逐字节不变**。

### 19.2 这条路径实际不可达：`StatementTranslator.Simd.cs` 整份是遗留实现

追查"为什么产物里从不出现它"时发现：`TryGenerateSIMDForLoop` 的唯一调用点是
`StatementTranslator.Statements.cs:68` 的 `if (_enableAutoSIMD && TryGenerateSIMDForLoop(forStmt))`，
而 `_enableAutoSIMD` 来自构造函数参数 `bool enableAutoSIMD = false`。

**全仓 25 处 `new Cpp*StatementTranslator(...)` / `new Ispc*StatementTranslator(...)` 构造点，
没有一处传 `true`**（逐处核对：多出的位置参数停在 `useFastMath` 或 `useUniformVars`，到不了该参数）。
因此 `_enableAutoSIMD` 恒为 false，`TryGenerateSIMDForLoop` 及其下面的
`GenerateSIMD_AosDist` / `GenerateSIMD_Sum` / `GenerateSIMD_Reduction` 在当前管线里**从未执行**。

当前的 SIMD 生成走 `OuterSimdGenerator` → `SimdControlFlowGenerator`（AST 级），
这一份是语句级的早期实现。

**处理**：不删。`enableAutoSIMD` 是 `public` 构造函数参数，删除会改变公开 API 面；
且"改动前就有的死代码留给原状"是本仓的既定约束。删与不删需要单独决策。

**代价说明**：19.1 的缩进修复动的是这份不可达代码——修复本身成立（净变化归零），
但它对任何现有产物都不产生影响，属于"修好了也不会被执行"的一类。

### 19.3 怎么判断一段发射代码是否可达

按"引用数"判断会漏：`TryGenerateSIMDForLoop` 有调用点、有空判、语法完整，只有沿布尔门追到全部构造点才看得出它永不进入。
可复用的三步：

1. **找布尔门**：`Get-ChildItem src\NativeTranspiler -Recurse -Filter *.cs | Select-String 'bool\s+(\w+)\s*=\s*false'`；
2. **列全部构造点**，逐处看多出来的位置参数停在哪——参数顺序靠后的门常常没人传；
3. **看方法组引用**：`RegisterSourceOutput(combined, EmitAll)`、`AppendPerJob(..., GenerateStaticDelegateFields, ...)`
   这类写法没有 `(`，按 `名字(` 匹配会被误判成死代码。

按此核查的结果：

| 门 | 结论 |
|---|---|
| `enableAutoSIMD` | **恒 false**（25 处构造点无一传 true）→ 语句级 SIMD 整份不可达 |
| `useUniformVars` | 活（`IspcGenerator.Jobs.cs:442`、`IspcGenerator.Method.cs:64` 传 true） |
| `EmitLoopUnrollHints` | 活（基类 true，ISPC 覆写 false） |

方法级死代码全仓扫描（`private`/`internal` 且全仓只出现一次声明）共 3 处，
全部是方法组引用（`EmitAll`、`GenerateStaticDelegateFields`、`GenerateStaticConstructorInitialization`），**不是死代码**。
即：除了 19.2 那份，没有第二处不可达的发射实现。

## 20. 生成内容的可读性

先量后改。对 243 个自有生成文件（排除 CMake 自带的 `CMakeCXXCompilerId.cpp`）统计：

| 指标 | 数值 |
|---|---|
| 代码行 | 22896 |
| 缩进非 4 的倍数 | **10 行**（0.04%） |
| 连续空行 ≥3 的行段 | 34 处 |

那 10 行全部来自同一处：`CppChunkStatementTranslator.cs` 里事件写入用了 **7 个空格**（同文件另一条路径用 8 个），
后续表达式翻译在此基础上继续 +4，于是同一段代码出现 7/11/15 的错位缩进。改成 8 之后：

- 影响 2 个生成文件、10 行；
- 逐行核对：**前导空白之外 0 处差异**；
- 437 测试全过、样例重建 0 错误。

这是本 goal 里唯一一处**故意改变生成物字节**的改动，判据是"逐行证明只动前导空白"。

**待办**：34 处连续空行由各发射器各自追加空行叠加而成，收敛需要给写入器加"空行去重"，
会改变生成物且涉及面广，未做。

## 21. 带缩进跟踪的写入器

`Common/CodeWriter.cs`：包一个已有的 `StringBuilder`，`Line()` 按层级补空格，`Open(header)` / `Close()` 表达块结构。
不改变拼接顺序，所以用它改写发射点**产物逐字节不变**——这把"改可读性"和"改行为"彻底解耦。

```csharp
var w = new CodeWriter(sb, 1);          // 函数体内一级 = 4 空格
w.Open("if (simd_end_ > __startIndex)"); // 写 if 行、写 {、进入下一层
w.Line("simd_value<int> v_i = v_base + si;");
w.Close();                               // 退层并写 }
```

已迁移：`CppJobGenerator.AppendChunkAdapterFields`（8 处去掉字符串里的 4 空格前缀）。

**迁移前必须先数清层级起点**：每个函数当前的缩进级别隐含在字符串里，数错就是静默的产物漂移。

**一个必须小心的坑**：`Open`/`Close` 要求大括号严格配对。`OuterSimdGenerator.GenerateFullSIMDFromAST`
里 `__simd_exit: ;` 这个标签在原文里位于循环体的缩进层级（8 空格）却排在 `}` 之前，
按 `Open`/`Close` 机械改写会改变标签相对大括号的位置——一次改写让 43 个生成文件变化，已回退。
这类"层级与括号不吻合"的段落，用 `LineAt`/`AppendAt` 显式指定层级即可，不要套 `Open`/`Close`。

### 21.1 迁移结果与边界

已迁移 **668 处**发射点、20 个文件，每处都验证过 248 个生成物逐字节一致。

| 写法 | 用途 | 适用条件 |
|---|---|---|
| `AppendAt(sb, level, "…")`（静态，`using static`） | 平铺输出 | 缩进是常量 |
| `new CodeWriter(sb, n)` + `Open`/`Close` | 有块结构、需要层级状态 | 大括号严格配对 |

**不改的三种**（都有明确理由）：

1. `AppendIndent(); _builder.AppendLine(…)`（56 处）——缩进来自运行时 `_indentLevel`，
   且全部位于 19.2 的死代码里；
2. `if (x) sb.AppendLine("…")`（约 40 处）——改成 `AppendAt` 必须把 `if` 展开成两行，
   **行数变多**，与精简目标相反；
3. 单处零散且字符面与实际缩进不一致的行（如带 2 空格的嵌套续行）——改动收益低于审查成本。

**判据**：迁移只有在"行数不增、缩进不再藏在字符串里"时才算改进；为此变长就不做。

## 22. 三个具名位置：事实、名字、写法

生成器里"同一件事在多处各算一遍"有三个来源，各有一个归口。

### 22.1 事实：`Common/JobFacts.cs`

`JobFacts.For(job, compilation, attrSymbol)` 给出一个 job 的全部派生事实：
形态（`IsChunk` / `IsEntity` / `IsRange` / `IsFor`）、后端（`IsIspc`）、调度归属（`UsesIspcMT`）、
shared 组件（`HasShared` / `SharedTypes`）。签名里没有 `Compilation` 的发射器用 `JobFacts.ForShape(job)`。

**边界**：同一方法要用到 ≥2 个事实才值得取；只用一个布尔就直接调那个判断本身
（`JobFacts` 会顺带采集 shared 组件，单事实场景是净亏）。

### 22.2 名字：`Common/BindingsNames.cs`

生成代码里以 `s_<job>_…` / `Get_<job>_…` 形式出现的成员名集中在这里。
适配器 getter 的名与原生入口名成对，用 `AdapterKind` 枚举表达配对关系：

```csharp
BindingsNames.AdapterGetter(jobStruct, AdapterKind.Chunk)   // Get_<job>_ChunkAdapterPtr
```

**边界**：名字在"声明方"与"使用方"都出现时才收；只出现一次的名字原样写更直白。

### 22.3 写法：`Common/CodeWriter.cs`

`AppendAt(sb, level, "…")` 平铺写一行；`new CodeWriter(sb, n)` + `Open`/`Close` 表达块结构，
`LineAt` 用于层级与括号不吻合处（如标签排在右括号之前）。

**边界**：只适用于缩进是常量的场合；`AppendIndent(); _builder.AppendLine(…)` 这类缩进来自运行时状态的，
和 `if (x) sb.AppendLine(…)` 这类改成 `AppendAt` 会让行数变多的，都不改。

### 22.4 已清掉的典型重复

| 重复 | 归口 |
|---|---|
| 6 处手写"是否 ISPC 后端"判断 | `AttributeHelper.IsIspcBackend` |
| 同一 job 的 shared 组件采集两次 | `JobFacts.SharedTypes` |
| 42 处 `s_<job>_…` 字面量、8 处 `Get_<job>_…` 字面量 | `BindingsNames` |
| 3 处手拼 `<base>_Adapter` | 已有的 `GetAdapterFunctionName` |
| 668 处字符串内缩进 | `AppendAt` / `LineAt` |

### 22.5 判据是代价，不是次数

扫描"同一 helper 被重复求值"会得到大量命中，绝大多数不该改：

| 重复形态 | 处理 |
|---|---|
| 字符串拼接（`BindingsNames.X(job)`）在不同分支各算一次 | 不改：廉价，提出去反而多一个变量 |
| 元数据查找（`GetAttributeSymbol(compilation)`）在同一方法内两次 | 改：复用方法级局部 |
| 纯接口判断（`IsEntityJob`）在一个方法里 3–4 次 | 不改：都是廉价读，提成局部会使行数净增 |

**判据**：只改"每次求值都有真实代价"的重复；只为减少调用次数而加的局部变量会让行数变多，不做。

## 23. 长方法与长参数：能被拆的是什么

生成器里 ≥200 行的方法剩 10 个。逐个量过，只有两类能拆：

| 形态 | 例子 | 拆法 |
|---|---|---|
| 段落各自为政 | `CmakeGenerator.Generate` 317→223、`GenerateBindingsClass` 237→126 | 段落只依赖 `sb` 与 1–2 个局部 ⇒ 直接抽 |
| 块内自带失败返回 | `TryBuildFlattenedSlotBody` 238→195 | 块里的 `return false` 直接成为新方法的返回值，不用传状态 |

拆不动的是**多形态共享状态**的调度器：`EmitAll`（479）、`AppendChunkAdapters`（355）、`ValidateJobStruct`（256）、四个 `SimdControlFlowGenerator.*` 方法（200–223）。它们的分支各自引用 8–14 个外层局部，抽出来只会把 8 个变量变成 8 个参数。

**判据仍是接缝处的共享局部数 ≤4**；量不出来就不要拆。

参数侧同一原则：只收"总是同时出现"的概念。

| 收成的类型 | 收掉的形态 | 效果 |
|---|---|---|
| `RowReduction` | 4 个 `out string` | 12→9、8→5 |
| `DataParallelBody` | 3 个 `out string` | 9→7 |
| `NumericSettings` | fast-math / AutoSIMD / 精度三件套 | 9→7 |
| `BoolVariant` | 字段列表 + 取值列表两个平行列表 | 8→7、10→9，配对循环 3 份→1 份 |

统计这类指标时要先抽样本确认：按行首正则数"≥8 参数的方法"会命中 9 个
`DiagnosticDescriptor(...)` 字段初始化，真实方法只有 3 个。

**`Tasks/NativeCompileTask.cs` 已拆**：903 行单类 → 主文件 350 行（MSBuild 属性 + `Execute`/`ExecuteLocked` 编排）
+ `Hash` 178 + `Toolchain` 212 + `Diagnostics` 132 + `Process` 91。行多重集比对差异为 0。
注意该文件里还有一个**同级类型** `CommandLineQuoting`（4 空格缩进，与 `NativeCompileTask` 平级而非嵌套），
切块时按"成员必须止步于同级类型声明"设边界——否则会把它的方法搬走而留下空壳类。

### 15.1 Cpp 后端的重复块（4 行窗口扫描）

去掉 `using`/命名空间/类声明等样板后，`Cpp/` 目录内仍有 28 处"同样四行出现在两处以上"。
其中成体系的三组：

| 重复 | 站点 | 处理 |
|---|---|---|
| `Get_<adapter>Ptr()` 导出函数 | `ChunkAdapters`、`RangeAdapters`×2 | 已抽成 `AppendAdapterPtrExport` |
| chunk 体翻译器的构造（含必需列/shared 列收集） | `ChunkAdapters`、`Entries` | `Entries` 改走既有的 `CreateChunkTranslator`；该助手的注释本就写着"四处构造点必须保持一致"，实际有第五处绕过了它 |
| chunk 函数前导（`GENERATED_API` 行 + 局部声明 + 查询掩码 + 空块早退） | `ChunkSimd`×1、`Entries`×3 | 未提取：四处形参来源不同（entity 版少一个类型表），提取需要先统一签名 |

`CppJobGenerator` 的跨文件引用很稀（最多 10 次），说明 13 个 partial 之间耦合不高，
真正的问题是**命名没有统一轴**（入口形态 / 字段 / 适配器 / 掩码混在一起），不是耦合过密。

### 15.2 绑定入口名与原生导出的一致性回归

bindings 用**字符串名**调 `GetNativeExportPtr`，名字写错在编译期和生成期都看不出来，只有调度到该 job 时抛异常。
新增 `EmitPublishContractTests.EveryBindingEntryPointHasAMatchingNativeExport`：把 bindings 里
`GetNativeExportPtr("…")` 的名字集合与生成物中 `GENERATED_API` 的符号集合求差，非空即失败。
样本规模：bindings 引用 253 个名字，生成物导出 658 个符号，差集为 0。

负向自证：把某个入口名加后缀后该用例立即变红（已实测），说明它确实在验证这条不变量，而不是恒真。

死代码扫描（Common 目录，方法级）：9 个方法在声明文件之外零引用，其中 7 个在同文件内有调用；
`ReturnStatementRewriter.IsInsideLoop` 全仓只出现一次（声明本身）。

