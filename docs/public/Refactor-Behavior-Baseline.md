# 结构性重构行为基线

本页记录结构性重构前后必须对照的行为基线。基线绑定提交、工具链与环境，不代表跨机器或跨提交的性能结论。当前采集自提交 `e2184f30491393b6bfe3a8bdeb30b40344ad73ee`（多组件读写内核统一与生成适配器收敛后）。

## 采集环境

| 项 | 值 |
|---|---|
| 系统 | Windows NT 10.0.26100.0（x64） |
| CPU | AMD Ryzen 7 8845H，8 核 16 逻辑处理器 |
| .NET SDK | 10.0.400 |
| CMake | 4.3.0-rc3 |
| MSVC 工具集 | 14.44.35207 |
| CMake 生成器 | Visual Studio 17 2022，`-A x64` |

## 当前结果

| 检查 | 结果 |
|---|---|
| `EntJoy.ECS.Tests` Debug | **1061/1061** 通过 |
| `EntJoy.ECS.Tests` Release | **1060/1060** 通过 |
| `NativeTranspiler.Tests` Debug | **801/801** 通过 |
| `NativeTranspiler.Tests` Release | **801/801** 通过 |
| 仓库依赖 / SourceGenerator 架构守卫 | **7/7** 通过 |
| Jobs-only 无 ECS 消费守卫 | 通过；生成绑定 20344 字节、零 ECS 耦合 |
| NativeTranspilerFixture Release | Release 中间产物清空后重建退出 0，运行输出 `PASS: all fixture assertions hold.` |
| EmitSnapshot（9 组） | 通过；共 29 个生成文件，聚合 SHA-256 `37E6BB5C4CB4DB15542443326D6DDC560FDD92003A23718DFE76D09BB9D18C81` |

Schema 子系统及其 7 个测试文件已删除，ECS 总数从删除前的 1088/1087 变为 1061/1060；删除前基线对应提交 `0c4e6cc071d0c53cf351e1ae09468879ca92ed0b`。

后续示例目录连续重编号、EntityManager 多组件生成简化、内置元数上限从 32 降到 16、Query 批次共享运行时内核、示例 26 精简以及 Get/TryGet/Query Set 入口收敛均未改变上述测试计数、生成快照哈希或原生夹具结果。

NativeDll 原生 CTest 当前不是全绿基线，采集时记录如下：

- 18 个测试目标中 16 个成功构建；`SimdValueShiftSSE4Tests` 与 `SimdValueShiftAVX2Tests` 在 MSVC 14.44 下编译失败，错误为 `SimdValue.h` 的 C3861（`self` 未找到）与 C2065（`v` 未声明）。
- 对已构建的 16 个非 SIMD 测试以 `-j 1` 串行运行：15 个通过，`NativeListGrowthTests` 退出码 `0xc0000409`。
- 因此原生 C++ 重构开始时，必须先修复或明确隔离以下基线缺口；在修复前不能宣称原生套件全绿：
  - 两个 SimdValueShift MSVC 构建失败；
  - `NativeListGrowthTests` 运行失败。

## 生成快照哈希

快照由 `tests/NativeTranspiler.Tests/EmitSnapshot.cs` 在 `ENTJOY_NT_SNAP_DIR` 指向目录时生成。每个用例目录下对文件按名称排序，逐文件记录 `文件名:SHA-256(原始字节)`（小写 SHA-256 转大写），用换行连接后对 UTF-8 字节求 SHA-256 得到用例哈希；用例按目录名排序，以 `用例名=哈希` 逐行连接后求 SHA-256 得到聚合哈希。

| 用例 | 文件数 | 用例 SHA-256 |
|---|---:|---|
| `01_scalar_parallelfor` | 3 | `9DF071FF1727DC7118D6A5C6AA3509C34E33FB4AA613D3B9B4B221A07948F57D` |
| `02_simd_parallelfor` | 3 | `703D26387B3965C466DE4E07D6C69545394F7F36BE197D7A41E757BEC5C99CA4` |
| `03_chunk_standard` | 4 | `1481D5500846F004E4B8494FABBDF2A581A12E6B5E9E9874F7955707E76E9F9E` |
| `04_chunk_autosimd` | 3 | `9F863B4BABAFDCBB9AC5FD9D0FD78F7489F81277D3227B01B94B9D95946DFD7A` |
| `05_entity_standard` | 4 | `7ACF1463D21EB37B4E4AAA6B72EBA577605BEE41238BC2AD33749359A6FF8131` |
| `06_entity_simd` | 3 | `5BAE77946418A6E186B262EE9886BD2CE8F8C4C00D67984735BC4CB74652704D` |
| `08_ijob_autosimd` | 3 | `8243835C81E55DE2EBBDC486D8A414F455BA360C5C90D683B915E00F10992874` |
| `09_batch_job` | 3 | `25BF3E5E07313EB45328EC69B1C809024DD639D6E136CA29F8785DCB12DAC2AC` |
| `10_perlane_simd` | 3 | `F64DA9A63FF5BB09AF840B62EF1E7FBEB9DDF673CCCEF180061017B29D5E2F15` |

生成快照只覆盖这 9 组代表性输入；完整生成行为仍以 `NativeTranspiler.Tests` 与 `NativeTranspilerFixture` 为准。

## 复现命令

```powershell
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj -c Debug --no-restore -m:1
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj -c Release --no-restore -m:1
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj -c Debug --no-restore -m:1
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj -c Release --no-restore -m:1
dotnet test tests\EntJoy.ECS.Tests\EntJoy.ECS.Tests.csproj -c Debug --no-restore -m:1 --filter "FullyQualifiedName~Architecture"
powershell -NoProfile -File tests\JobsOnlyTranspilerCheck\check.ps1 -Configuration Release

$env:ENTJOY_NT_SNAP_DIR = Join-Path $PWD 'artifacts\emit-snapshot-baseline'
dotnet test tests\NativeTranspiler.Tests\NativeTranspiler.Tests.csproj -c Debug --no-restore -m:1 --filter "FullyQualifiedName~EmitSnapshot"
Remove-Item Env:ENTJOY_NT_SNAP_DIR

dotnet build tools\NativeTranspilerFixture\NativeTranspilerFixture.csproj -c Release --no-restore -m:1
tools\NativeTranspilerFixture\bin\Release\net8.0\NativeTranspilerFixture.exe
```

原生测试在 CPU 受限时逐目标构建，不要一次构建多个目标；测试运行使用 `-j 1` 串行：

```powershell
cmake -S tests\NativeDll.Tests -B artifacts\native-behavior-baseline\cmake-build -A x64
# 每次只指定一个 --target：
cmake --build artifacts\native-behavior-baseline\cmake-build --config Release --parallel 1 --target JobSystemTests
ctest --test-dir artifacts\native-behavior-baseline\cmake-build -C Release --output-on-failure -j 1
```

## 使用规则

- 纯结构性重构：上述测试项结果、生成本文列出的快照哈希、原生夹具与架构守卫必须保持不变；变化必须有明确、逐项解释的预期差异。
- 行为变更：先写清目标差异与受影响断言，再更新基线；不得用更新基线掩盖回归。
- `NativeDll` / ABI 重构：先处理或隔离已记录的 3 个原生基线缺口，再以串行测试与真实夹具对照结果验收；性能另用同批次配对读数。
