using System;
using Xunit;
using Xunit.Abstractions;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// NT-16（引用绑定缺口）：`const T&amp; X = *X_ptr;` 的对象仍可经同函数其它指针被写 ⇒ 编译器不能把它当
    /// 循环不变量，依赖该值的循环行程数在编译期不可知。判据：参与循环行程数且类型已证 ≤16 B 的值类型字段按值
    /// 绑定，其余按引用。汇编层面的解锁由真机 A/B 负责。
    ///
    /// ⚠ 夹具陷阱：`GeneratorHarness.EmitFor` 对"一个 job 都没识别到"不报错（返回空串）⇒ 断言一律用
    /// `MustContain`，避免"空产物也算通过"的假绿。
    /// </summary>
    public class NT16_ReferenceBindingTests
    {
        private readonly ITestOutputHelper _out;
        public NT16_ReferenceBindingTests(ITestOutputHelper output) => _out = output;

        private const string Head = "using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;\n";

        /// <summary>行程数字段（Length）按值；循环体内只读的字段（Scale）同样按值（环内不变量）。</summary>
        private const string SingleJob = Head + @"
[NativeTranspile]
public struct TripCountJob : IJob {
    public NativeArray<int> Out;
    public int Length;
    public float Scale;
    public void Execute() {
        for (int i = 0; i < Length; i++) { Out[i] = (int)(i * Scale); }
    }
}";

        /// <summary>批处理路径同样按判据：ChunkSize 与循环体内只读的 Bias 都按值。</summary>
        private const string BatchJob = Head + @"
[NativeTranspile]
public struct BatchTripJob : IJobParallelFor {
    public NativeArray<int> Out;
    public int ChunkSize;
    public int Bias;
    public void Execute(int index) {
        for (int k = 0; k < ChunkSize; k++) { Out[index] = k + Bias; }
    }
}";

        /// <summary>字段被同名局部变量屏蔽 ⇒ 保守保持引用绑定（不误判为行程数字段）。</summary>
        private const string ShadowJob = Head + @"
[NativeTranspile]
public struct ShadowTripJob : IJob {
    public NativeArray<int> Out;
    public int Count;
    public void Execute() {
        for (int Count = 0; Count < 4; Count++) { Out[Count] = Count; }
    }
}";

        /// <summary>行程数字段是结构体（>16 B）⇒ 超出类型判据，仍按引用绑定。</summary>
        private const string StructTripJob = Head + @"
[NativeTranspile]
public struct StructTripJob : IJob {
    public NativeArray<int> Out;
    public NtOpt Opt;
    public void Execute() {
        for (int i = 0; i < Opt.Count; i++) { Out[i] = Opt.Mul * i; }
    }
}
public struct NtOpt { public int Count; public int Mul; public float Pad0; public float Pad1; public float Pad2; }";

        /// <summary>同名字段与局部**不同作用域**：按符号解析后必须仍按值绑定（旧的按名字兜底会漏）。</summary>
        private const string ScopedShadowJob = Head + @"
[NativeTranspile]
public struct ScopedShadowJob : IJob {
    public NativeArray<int> Out;
    public int Length;
    public void Execute() {
        for (int i = 0; i < Length; i++) { Out[i] = 0; }
        if (Out[0] > 0) { int Length = 1; Out[0] = Length; }
    }
}";

        /// <summary>NativeList 的长度决定行程数 ⇒ `_listData` 形参加 `__restrict`（局部仍是非 const 引用）。</summary>
        private const string ListTripJob = Head + @"
[NativeTranspile]
public struct ListTripJob : IJob {
    public NativeArray<int> Out;
    public NativeList<int> Items;
    public void Execute() {
        for (int i = 0; i < Items.Length; i++) { Out[i] = Items[i]; }
    }
}";

        /// <summary>两个 NativeList 字段可能指向同一份 UnsafeList ⇒ 保守地**不加** `__restrict`。</summary>
        private const string TwoListJob = Head + @"
[NativeTranspile]
public struct TwoListJob : IJob {
    public NativeArray<int> Out;
    public NativeList<int> A;
    public NativeList<int> B;
    public void Execute() {
        for (int i = 0; i < A.Length; i++) { Out[i] = A[i] + B[i]; }
    }
}";

        /// <summary>只有出现在循环内的字段形参加 `__restrict`（循环外的 `Bias` 不加）。</summary>
        private const string LoopBodyFieldJob = Head + @"
[NativeTranspile]
public struct LoopBodyFieldJob : IJob {
    public NativeArray<float> Out;
    public float Scale;
    public float Bias;
    public void Execute() {
        for (int i = 0; i < 8; i++) { Out[i] = Out[i] * Scale; }
        Out[0] = Out[0] + Bias;
    }
}";

        /// <summary>跑一次生成：用 <see cref="GeneratorHarness.EmitForJob"/>（源码漏写 `[NativeTranspile]` 时直接抛，
        /// 不让"空产物"变成假绿）。</summary>
        private static string Emit(string src) => GeneratorHarness.EmitForJob(src).Cpp;

        /// <summary>含 <paramref name="n"/> 个可按值标量（全部被引用、无一被写）的 job。</summary>
        private static string LiveScalarJob(int n)
        {
            var sb = new System.Text.StringBuilder(Head);
            sb.Append("[NativeTranspile]\npublic struct LiveScalarJob : IJob {\n    public NativeArray<int> Out;\n");
            for (int i = 0; i < n; i++) sb.Append($"    public int S{i};\n");
            sb.Append("    public void Execute() {\n        int acc = 0;\n");
            for (int i = 0; i < n; i++) sb.Append($"        acc += S{i};\n");
            sb.Append("        Out[0] = acc;\n    }\n}");
            return sb.ToString();
        }

        /// <summary>合格字段数达到启发式上限（8）时仍采用按值绑定。</summary>
        [Fact]
        public void LiveScalarsAtBudget_ByValue()
        {
            var cpp = Emit(LiveScalarJob(8));
            MustContain(cpp, "const int S7 = __ctx.S7;", "8 个可按值标量 = 寄存器预算上限 ⇒ 全部按值");
            MustNotContain(cpp, "const int& S7 = __ctx.S7;", "预算内不得按引用绑定");
        }

        /// <summary>合格字段数超过启发式上限（9）时采用引用绑定；寄存器分配留给后端。</summary>
        [Fact]
        public void LiveScalarsOverBudget_AllByReference()
        {
            var cpp = Emit(LiveScalarJob(9));
            MustContain(cpp, "const int& S0 = __ctx.S0;", "超出寄存器预算 ⇒ 该 job 全部按引用（一个都不绑）");
            MustContain(cpp, "const int& S8 = __ctx.S8;", "超出寄存器预算 ⇒ 最后一个也按引用");
            MustNotContain(cpp, "const int S8 = __ctx.S8;", "超预算时不得部分按值绑定");
        }

        private void MustContain(string cpp, string needle, string why)
        {
            _out.WriteLine(why + " -> " + needle);
            Assert.True(cpp.Contains(needle), $"{why}\n期望出现: {needle}\n" + Bindings(cpp));
        }

        private static void MustNotContain(string cpp, string needle, string why)
            => Assert.False(cpp.Contains(needle), $"{why}\n不该出现: {needle}");

        private static string Bindings(string cpp)
        {
            var sb = new System.Text.StringBuilder("现场（所有字段绑定行）:\n");
            foreach (var line in cpp.Split('\n'))
                if (line.Contains("_ptr;")) sb.AppendLine("  " + line.Trim());
            return sb.ToString();
        }

        [Fact]
        public void SingleJob_TripCountAndReadOnlyLoopField_ByValue()
        {
            var cpp = Emit(SingleJob);
            MustContain(cpp, "const int Length = __ctx.Length;",
                "单 IJob 路径：参与循环行程数的字段必须按值绑定（否则行程数在编译期不可知）");
            MustContain(cpp, "const float Scale = __ctx.Scale;",
                "循环体内只读的字段同样按值绑定（按引用会每元素重取指针并解引用）");
            MustNotContain(cpp, "const int& Length = __ctx.Length;", "行程数字段不得再按引用绑定");
            MustNotContain(cpp, "const float& Scale = __ctx.Scale;", "循环内只读字段不得再按引用绑定");
        }

        [Fact]
        public void BatchJob_TripCountFieldByValue_NotPathBased()
        {
            var cpp = Emit(BatchJob);
            MustContain(cpp, "const int ChunkSize = __ctx.ChunkSize;",
                "批处理路径中参与行程数的字段同样按值绑定（判据是用途，不是路径）");
            MustContain(cpp, "const int Bias = __ctx.Bias;",
                "批处理路径中循环体内只读的字段同样按值绑定");
        }

        /// <summary>循环体内被**直接写**的字段（赋值 / `ref` 实参）⇒ 必须保持引用绑定：
        /// 按值会让写入落到入口副本上，语义直接错。</summary>
        private const string WrittenFieldJob = Head + @"
[NativeTranspile]
public struct WrittenFieldJob : IJobParallelFor {
    public NativeArray<int> Out;
    public int Accum;
    public int Factor;
    public void Execute(int index) {
        Accum = Accum + Factor;
        System.Threading.Interlocked.Increment(ref Accum);
        Out[index] = Accum;
    }
}";

        [Fact]
        public void BodyWrittenField_StaysByReference()
        {
            var cpp = Emit(WrittenFieldJob);
            MustContain(cpp, "int& Accum = __ctx.Accum;",
                "被直接写（赋值 / ref 实参）的字段必须按可写引用绑定");
            MustNotContain(cpp, "const int& Accum = __ctx.Accum;",
                "被写字段的引用不得添加 const");
            MustNotContain(cpp, "const int Accum = __ctx.Accum;",
                "被直接写的字段不得按值绑定");
            MustContain(cpp, "const int Factor = __ctx.Factor;",
                "同一 job 内只读的字段仍按值绑定");
        }

        [Fact]
        public void ShadowedFieldName_StaysByReference()
        {
            var cpp = Emit(ShadowJob);
            MustContain(cpp, "const int& Count = __ctx.Count;",
                "被同名局部屏蔽的字段必须保守地保持引用绑定");
        }

        /// <summary>防假绿守卫：源码漏写 `[NativeTranspile]` 时 `EmitForJob` 必须抛，而不是返回空产物。</summary>
        [Fact]
        public void HarnessGuard_ThrowsWhenNoJobIsRecognized()
        {
            var noAttr = SingleJob.Replace("[NativeTranspile]", "// attribute removed on purpose");
            Assert.Throws<InvalidOperationException>(() => GeneratorHarness.EmitForJob(noAttr));
            // 同一份源码带属性时正常产出 —— 证明差别只在属性
            Assert.Contains("GENERATED_API", GeneratorHarness.EmitForJob(SingleJob).Cpp);
        }

        // ── 结构性缺口的修复 ──────────────────────────────────────────────────────

        /// <summary>类型判据的边界：行程数字段是 >16 B 的结构体 ⇒ 仍按引用绑定（拷贝成本未证划算）。</summary>
        [Fact]
        public void Gap1_StructTripCountField_StaysByReference()
        {
            var cpp = Emit(StructTripJob);
            MustContain(cpp, "const NtOpt& Opt = __ctx.Opt;", "超出类型判据的结构体行程数字段保持引用绑定");
            MustNotContain(cpp, "const NtOpt Opt = __ctx.Opt;", "不得对超出类型判据的结构体按值绑定");
        }

        /// <summary>边界：非行程数字段的结构体仍按引用（不引入无谓拷贝）。</summary>
        [Fact]
        public void Gap1_StructFieldUsedOutsideLoop_StaysByReference()
        {
            var src = Head + @"
[NativeTranspile]
public struct StructNonTripJob : IJob {
    public NativeArray<int> Out;
    public NtOpt Opt;
    public void Execute() {
        for (int i = 0; i < 8; i++) { Out[i] = i; }
        Out[0] = Opt.Count + Opt.Mul;
    }
}
public struct NtOpt { public int Count; public int Mul; public float Pad0; public float Pad1; public float Pad2; }";
            var cpp = Emit(src);
            MustContain(cpp, "const NtOpt& Opt = __ctx.Opt;", "不参与行程数的结构体字段保持引用绑定");
        }

        /// <summary>同名局部在别的作用域时，字段按符号解析后仍能按值绑定。</summary>
        [Fact]
        public void Gap5_SameNameLocalInOtherScope_DoesNotHideField()
        {
            var cpp = Emit(ScopedShadowJob);
            MustContain(cpp, "const int Length = __ctx.Length;",
                "循环条件里的 Length 解析到字段 ⇒ 必须按值绑定（按名字兜底会因嵌套局部而漏掉）");
        }

        /// <summary>NativeList 长度决定行程数 ⇒ `_listData` 形参加 `__restrict`（局部保持非 const 引用）。</summary>
        [Fact]
        public void Gap2_ListLengthTripCount_AddsRestrictToParameter()
        {
            var cpp = Emit(ListTripJob);
            MustContain(cpp, "UnsafeList<int>* __restrict Items_listData", "表长度决定行程数时形参应加 __restrict");
            MustContain(cpp, "UnsafeList<int>& Items = *Items_listData;", "局部仍是非 const 引用（写语义不变）");
        }

        /// <summary>安全护栏：两个 NativeList 字段可能指向同一份表 ⇒ 不加 `__restrict`（避免说谎）。</summary>
        [Fact]
        public void Gap2_TwoListFields_NoRestrict()
        {
            var cpp = Emit(TwoListJob);
            MustNotContain(cpp, "__restrict A_listData", "两个表字段可能别名 ⇒ 不得加 __restrict");
            MustNotContain(cpp, "__restrict B_listData", "两个表字段可能别名 ⇒ 不得加 __restrict");
        }

        /// <summary>循环内出现的字段形参加 `__restrict`，循环外的字段不加。</summary>
        [Fact]
        public void Gap6_ScalarRestrict_DefaultIsLoopOnly()
        {
            var dflt = Emit(LoopBodyFieldJob);
            MustContain(dflt, "const float Scale = __ctx.Scale;", "循环内只读字段直接绑定上下文引用");
            MustContain(dflt, "const float Bias = __ctx.Bias;", "循环外只读字段同样直接绑定");
            MustNotContain(dflt, "Scale_ptr", "标量字段不应再生成指针中转");
            MustNotContain(dflt, "Bias_ptr", "标量字段不应再生成指针中转");
        }
    }
}
