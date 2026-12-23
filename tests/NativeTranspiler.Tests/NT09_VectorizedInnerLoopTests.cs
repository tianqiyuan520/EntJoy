using Xunit;
using Xunit.Abstractions;

namespace NativeTranspiler.Tests
{
    /// <summary>
    /// NT-09（Critical）：<c>GenerateVectorizedInnerLoop</c> 凭空捏造"对**原始输入数组**做 min/max"的归约。
    ///
    /// 旧实现：在体内扫到**第一个** <c>if (x &lt; y)</c> / <c>if (x &gt; y)</c> 就据此挑出
    /// <c>n_min_ps</c> / <c>n_max_ps</c>，然后对体内**读到的每一个** NativeArray 的原始元素做归约，
    /// 再把结果写回外层最后一条赋值 —— **体内真正的计算从未被使用**。
    ///
    /// 最近点形态（本用例）：
    /// <code>
    /// for (j…) { float best = FLT_MAX;
    ///   for (i…) { float d = arr[j*8+i] * arr[j*8+i]; if (d &lt; best) { best = d; bestIdx[j] = i; } }
    ///   res[j] = best; }
    /// </code>
    /// 旧产物 = <c>v_best = n_min_ps(v_best, n_load_ps(arr_ptr + base + i))</c>（对原始 arr 元素取 min，
    /// 丢掉平方与 bestIdx）⇒ **错值 + 丢掉 argmin**。
    ///
    /// 修法：只有在**能证明**"内层体 = 把单个 NativeArray 的原始元素 min/max 到累加量、
    /// 累加量初始化恰为对应单位元、随后写回 <c>ra[ov]</c>"时才向量化；证明不了就老实退
    /// <c>FallbackScalarTranslation</c>。绝不从"比较扫描"合成归约。
    /// </summary>
    public class NT09_VectorizedInnerLoopTests
    {
        private readonly ITestOutputHelper _out;
        public NT09_VectorizedInnerLoopTests(ITestOutputHelper output) => _out = output;

        /// <summary>最近点/argmin 形态：内层体的比较对象是**派生值** <c>d</c>，不是原始元素。</summary>
        private const string ClosestShape = @"
using NativeTranspiler; using EntJoy.JobSystem; using EntJoy.Collections;
public static class NT09Closest {
    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Closest(NativeArray<float> arr, NativeArray<int> bestIdx, NativeArray<float> res) {
        for (int j = 0; j < 4; j++) {
            float best = 3.402823466e+38f;
            for (int i = 0; i < 8; i++) {
                float d = arr[j * 8 + i] * arr[j * 8 + i];
                if (d < best) { best = d; bestIdx[j] = i; }
            }
            res[j] = best;
        }
    }
}";

        private static EmitResult Emit(string src) => GeneratorHarness.EmitFor(src);

        [Fact]
        public void ClosestShape_DoesNotSynthesizeRawArrayReduction()
        {
            var r = Emit(ClosestShape);
            _out.WriteLine(r.Cpp);

            Assert.False(r.Cpp.Contains("n_min_ps") || r.Cpp.Contains("n_max_ps"),
                GeneratorHarness.Fail(r, "最近点形态被捏造成\"对原始 arr 元素取 min\"的归约（错值）"));

            // 体内真正的计算必须还在：平方、比较、argmin 写回。
            Assert.True(r.Cpp.Contains("arr_ptr["),
                GeneratorHarness.Fail(r, "标量回退后应当仍有 arr_ptr[] 读取"));
            Assert.True(r.Cpp.Contains("bestIdx_ptr["),
                GeneratorHarness.Fail(r, "最近点形态丢掉了 argmin 写回 bestIdx[j] = i（旧实现整段丢掉内层体）"));
        }

        [Fact]
        public void ClosestShape_KeepsInnerComputation()
        {
            var r = Emit(ClosestShape);
            Assert.False(r.Cpp.Contains("vectorEnd"),
                GeneratorHarness.Fail(r, "证明不了就不该走 SIMD 批/内层向量路径"));

            // 内层体的 d < best 比较（有符号标量）必须保留 —— 旧产物的 n_min_ps 里没有它。
            Assert.True(r.Cpp.Contains("d < best"),
                GeneratorHarness.Fail(r, "内层体的 `d < best` 计算被丢弃"));
            Assert.True(r.Cpp.Contains("res_ptr[j] = best"),
                GeneratorHarness.Fail(r, "外层写回 res[j] = best 丢失"));
        }

    }
}
