# NativeTranspilerFuzz

NativeTranspiler 的随机差分测试：由确定性生成器产生 64 个受 AutoSIMD 支持的随机 C# 程序（24 int、8 双输入 int、16 uint、8 float、8 double），每个程序同时有：

- `[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]` 的 native job；
- 与 job 语句逐字一致的普通 C# 参考函数；
- 通过生成的绑定调度 native job 的 runner。

`Program.cs` 在多组长度/batch 上运行每个 native job，与参考函数逐元素比较（浮点按相对容差 1e-5 / 1e-12），并检查输入未被修改、输出尾部守卫区未被越界改写。

## 使用

```powershell
python tests/NativeTranspilerFuzz/generate.py --check          # 生成物与生成器一致
dotnet build tests/NativeTranspilerFuzz/NativeTranspilerFuzz.csproj -c Release -p:EntJoyNativeParallelism=2
./tests/NativeTranspilerFuzz/bin/Release/net8.0/NativeTranspilerFuzz.exe
```

需要 CMake + MSVC/ClangCL（Source 模式原生编译）。本地 2027-01-02 执行的基线结果：

```text
FUZZ PASS: jobs=64 cases=92160
# 生成 C++ 中 64 个 job 全部 'AutoSIMD: vectorized'，0 个 scalar fallback
```

扩展 uint 模板时发现并修复了两个 AutoSIMD 缺口：`simd_value<int>` 与 `unsigned int` 标量的 `+ - *` 缺少重载（SimdValue.h），以及 uint 局部量与 `u` 后缀字面量的比较未走无符号比较 helper（SimdControlFlowGenerator.Operators.cs）。对应生成期回归用例为 `UintLiteralArithmeticAndBitwiseComparisonUseVectorOperators`，原生编译与逐元素对照由本夹具覆盖。

## 失败自动缩小

每个类型首个输出失配的 job 会自动触发一次最小化重跑：保留失配前缀，把长度缩到 `index + 1`、batch 缩到 `1`，并输出一行

```text
FUZZ MINIMIZED type=<int|int2|uint|float|double> job=<id> length=<n> batch=1 index=<i> input=<value> expected=<v> actual=<v> reproduced=<bool> tailOk=<bool> inputOk=<bool>
```

`reproduced=true` 表示同一失配在最小长度和单 batch 下仍可复现；`false` 表示失配依赖更大的长度/batch，原始 `FUZZ <type> mismatch` 行仍是完整复现。尾部守卫改写与输入被修改两类失配保留原始定位行。

生成器使用固定种子；修改模板后运行 `generate.py` 重新生成 `FuzzJobs.cs`，并重新跑上述构建/执行。CI 的 `workflow-validation` 校验生成物一致，`native-transpiler-regression`（Release 腿）执行本夹具。

## 多种子复跑

```powershell
./tests/NativeTranspilerFuzz/run-multi-seed.ps1 -Salts '1,2' -Configuration Release
```

脚本对每个 salt 重新生成 `FuzzJobs.cs`、构建并运行差分；结束时恢复默认 `salt=0` 并执行 `--check`。本地 2027-01-02 实测 salts 1、2 均为 `FUZZ PASS: jobs=64 cases=92160`。
