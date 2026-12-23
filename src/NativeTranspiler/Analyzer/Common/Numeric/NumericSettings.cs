namespace NativeTranspiler.Analyzer.Common
{
    /// <summary>
    /// 一个 job 的数值相关设置：fast-math、AutoSIMD、SIMD 数学精度。
    /// </summary>
    /// <remarks>
    /// 三者都来自同一个 <c>NativeTranspileAttribute</c>，总是同时推导、同时向后传。
    /// 分开传时每个发射函数都要占三个参数位，且任何一个漏传都会静默降级。
    /// </remarks>
    internal readonly struct NumericSettings
    {
        internal readonly bool UseFastMath;
        internal readonly NativeTranspiler.AutoSIMD AutoSimd;
        internal readonly NativeTranspiler.SimdMathPrecision SimdMathPrecision;

        internal NumericSettings(bool useFastMath, NativeTranspiler.AutoSIMD autoSimd,
            NativeTranspiler.SimdMathPrecision simdMathPrecision)
        {
            UseFastMath = useFastMath;
            AutoSimd = autoSimd;
            SimdMathPrecision = simdMathPrecision;
        }
    }
}
