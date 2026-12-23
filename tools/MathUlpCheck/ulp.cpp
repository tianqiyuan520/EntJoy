// Fastest 档内联数学函数的标准 ULP 误差测量。
//
// 口径（与 libm 测试惯例一致）：
//   ulp(ref)  = 正确舍入结果所在的 ulp 间距；参考值由 double 计算后按 round-to-nearest 折回 float
//   err       = |bits(out) - bits(ref)|（位模式单调映射后的距离）
//   ref 为次正规或 0 时，改用绝对误差 / 2^-149（次正规 ulp）
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <vector>
#include <algorithm>
#include "NativeSIMD_math.h"

#if SIMD_MATH_PRECISION == 1
using Math = EntJoy::Mathematics::Simd::Fastest;
#elif SIMD_MATH_PRECISION == 2
using Math = EntJoy::Mathematics::Simd::High;
#else
using Math = EntJoy::Mathematics::Simd::IEEE;
#endif

namespace
{
    constexpr double DenormUlp = 1.401298464324817e-45; // 2^-149
    bool g_failed = false;   // 任一函数超出上限 → 进程退出码非零

    int32_t OrderedBits(float v)
    {
        int32_t b;
        std::memcpy(&b, &v, sizeof(b));
        return b < 0 ? (int32_t)(0x80000000u - (uint32_t)b) : b;
    }

    struct Stat
    {
        const char* Name;
        long long Count = 0;
        double Max = 0, Sum = 0;
        float WorstIn = 0, WorstOut = 0, WorstRef = 0;
        std::vector<double> Samples;

        void Add(float in, float out, double reference)
        {
            float ref = (float)reference;
            if (!std::isfinite(ref)) return;                  // 溢出/未定义区间不计入
            double err;
            if (std::fabs(ref) >= 5.877471754111438e-39f)     // >= FLT_MIN：正常数按 ulp 距离
            {
                err = std::fabs((double)OrderedBits(out) - (double)OrderedBits(ref));
            }
            else                                              // 次正规与 0：按次正规 ulp 的绝对误差
            {
                err = std::fabs((double)out - (double)ref) / DenormUlp;
            }
            if (!std::isfinite(err)) return;

            Count++;
            Sum += err;
            if (err > Max) { Max = err; WorstIn = in; WorstOut = out; WorstRef = ref; }
            if (Samples.size() < 4000000) Samples.push_back(err);
        }

        // 每个函数的上限，留约 1 ulp 余量；只抓数量级劣化，不锁死个案
        static double LimitFor(const char* name)
        {
        if (!std::strcmp(name, "sin"))   return 3.0;   // SSE4.1 实测 2.00，留 1 ulp 余量
            if (!std::strcmp(name, "cos"))   return 3.0;
            if (!std::strcmp(name, "tan"))   return 4.0;
            if (!std::strcmp(name, "log"))   return 2.0;
            if (!std::strcmp(name, "exp"))   return 2.0;
            if (!std::strcmp(name, "atan"))  return 3.0;
            if (!std::strcmp(name, "asin"))  return 3.0;
            if (!std::strcmp(name, "acos"))  return 4.0;
            if (!std::strcmp(name, "sinh"))  return 3.0;
            if (!std::strcmp(name, "cosh"))  return 2.0;
            if (!std::strcmp(name, "tanh"))  return 3.0;
            if (!std::strcmp(name, "atan2")) return 3.0;
            if (!std::strcmp(name, "pow"))   return 2.0;
            return 8.0;
        }

        bool Report() const
        {
            std::vector<double> s = Samples;
            std::sort(s.begin(), s.end());
            double p999 = s.empty() ? 0 : s[std::min(s.size() - 1, (size_t)(s.size() * 0.999))];
            double mean = Count ? Sum / (double)Count : 0;
            double limit = LimitFor(Name);
            bool ok = Max <= limit;
            std::printf("  %-6s n=%-7lld max=%7.2f  p99.9=%6.2f  mean=%6.3f  limit=%4.1f %s  worst in=%.9g out=%.9g ref=%.9g\n",
                Name, Count, Max, p999, mean, limit, ok ? "ok" : "FAIL",
                (double)WorstIn, (double)WorstOut, (double)WorstRef);
            return ok;
        }
    };

    void Unary(const char* label, const char* name, n_float (*fn)(n_float), double (*ref)(double),
               double lo, double hi, int samples)
    {
        Stat st{ name };
        alignas(64) float in[NSIMD_WIDTH], out[NSIMD_WIDTH];
        for (int i = 0; i < samples; i += NSIMD_WIDTH)
        {
            for (int k = 0; k < NSIMD_WIDTH; k++)
            {
                double t = (double)(i + k) / (double)samples;
                in[k] = (float)(lo + (hi - lo) * t);
            }
            n_store_ps(out, fn(n_load_ps(in)));
            for (int k = 0; k < NSIMD_WIDTH; k++) st.Add(in[k], out[k], ref((double)in[k]));
        }
        std::printf("%s\n", label);
        if (!st.Report()) g_failed = true;
    }

    void Binary(const char* label, const char* name, n_float (*fn)(n_float, n_float), double (*ref)(double, double),
                double loA, double hiA, double loB, double hiB, int samples)
    {
        Stat st{ name };
        alignas(64) float a[NSIMD_WIDTH], b[NSIMD_WIDTH], out[NSIMD_WIDTH];
        for (int i = 0; i < samples; i += NSIMD_WIDTH)
        {
            for (int k = 0; k < NSIMD_WIDTH; k++)
            {
                double t = (double)(i + k) / (double)samples;
                a[k] = (float)(loA + (hiA - loA) * t);
                double u = std::fmod(t * 3.7 + 0.31, 1.0);   // 与 a 解耦，避免 atan2(a,a) 这类退化输入
                b[k] = (float)(loB + (hiB - loB) * u);
            }
            n_store_ps(out, fn(n_load_ps(a), n_load_ps(b)));
            for (int k = 0; k < NSIMD_WIDTH; k++) st.Add(a[k], out[k], ref((double)a[k], (double)b[k]));
        }
        std::printf("%s\n", label);
        if (!st.Report()) g_failed = true;
    }

    void Sincos(const char* label, double lo, double hi, int samples)
    {
        Stat sinStat{ "sin" }, cosStat{ "cos" };
        alignas(64) float in[NSIMD_WIDTH], so[NSIMD_WIDTH], co[NSIMD_WIDTH];
        for (int i = 0; i < samples; i += NSIMD_WIDTH)
        {
            for (int k = 0; k < NSIMD_WIDTH; k++)
            {
                double t = (double)(i + k) / (double)samples;
                in[k] = (float)(lo + (hi - lo) * t);
            }
            n_float x = n_load_ps(in);
            n_store_ps(so, Math::sin(x));
            n_store_ps(co, Math::cos(x));
            for (int k = 0; k < NSIMD_WIDTH; k++)
            {
                sinStat.Add(in[k], so[k], std::sin((double)in[k]));
                cosStat.Add(in[k], co[k], std::cos((double)in[k]));
            }
        }
        std::printf("%s\n", label);
        if (!sinStat.Report()) g_failed = true;
        if (!cosStat.Report()) g_failed = true;
    }

    void PowRange(const char* label, int samples)
    {
        Stat st{ "pow" };
        alignas(64) float a[NSIMD_WIDTH], b[NSIMD_WIDTH], out[NSIMD_WIDTH];
        for (int i = 0; i < samples; i += NSIMD_WIDTH)
        {
            for (int k = 0; k < NSIMD_WIDTH; k++)
            {
                double t = (double)(i + k) / (double)samples;
                a[k] = (float)(0.01 + 9.99 * t);
                b[k] = (float)(-3.0 + 6.0 * std::fmod(t * 3.7 + 0.31, 1.0));
            }
            n_store_ps(out, Math::pow(n_load_ps(a), n_load_ps(b)));
            for (int k = 0; k < NSIMD_WIDTH; k++) st.Add(a[k], out[k], std::pow((double)a[k], (double)b[k]));
        }
        std::printf("%s\n", label);
        if (!st.Report()) g_failed = true;
    }
}

int main()
{
    std::printf("SIMD_MATH_PRECISION=%d NSIMD_WIDTH=%d AVX2=%s\n", SIMD_MATH_PRECISION, NSIMD_WIDTH,
#ifdef NSIMD_AVX2
        "on"
#else
        "off"
#endif
    );
    std::printf("标准 ULP：|bits(out) - bits(正确舍入结果)|，次正规按 2^-149 计\n\n");

    Sincos("sin/cos: [-pi, pi]", -3.14159265358979323846, 3.14159265358979323846, 400000);
    Sincos("sin/cos: [0, 8pi]", 0.0, 25.132741228718345, 200000);
    Sincos("sin/cos: [-100, 100]", -100.0, 100.0, 200000);
    Sincos("sin/cos: [-1000, 1000]", -1000.0, 1000.0, 200000);
    Sincos("sin/cos: [-10000, 10000]", -10000.0, 10000.0, 200000);
    Sincos("sin/cos: [1e6, 1e7]", 1e6, 1e7, 200000);

    Unary("log: [1e-37, 1e38]", "log", [](n_float v) { return Math::log(v); }, std::log, 1e-37, 1e38, 400000);
    Unary("log: 近 1 段 [0.75, 1.25]", "log", [](n_float v) { return Math::log(v); }, std::log, 0.75, 1.25, 400000);
    Unary("exp: [-87, 88]", "exp", [](n_float v) { return Math::exp(v); }, std::exp, -87.0, 88.0, 400000);

    Unary("tan: [1e3, 1e6]", "tan", [](n_float v) { return Math::tan(v); }, std::tan, 1e3, 1e6, 200000);
    Unary("tan: [-1.5, 1.5]", "tan", [](n_float v) { return Math::tan(v); }, std::tan, -1.5, 1.5, 400000);
    Unary("atan: [-20, 20]", "atan", [](n_float v) { return Math::atan(v); }, std::atan, -20.0, 20.0, 400000);
    Unary("asin: [-1, 1]", "asin", [](n_float v) { return Math::asin(v); }, std::asin, -1.0, 1.0, 400000);
    Unary("acos: [-1, 1]", "acos", [](n_float v) { return Math::acos(v); }, std::acos, -1.0, 1.0, 400000);
    Unary("sinh: [-10, 10]", "sinh", [](n_float v) { return Math::sinh(v); }, std::sinh, -10.0, 10.0, 400000);
    Unary("cosh: [-10, 10]", "cosh", [](n_float v) { return Math::cosh(v); }, std::cosh, -10.0, 10.0, 400000);
    Unary("tanh: [-5, 5]", "tanh", [](n_float v) { return Math::tanh(v); }, std::tanh, -5.0, 5.0, 400000);
    Binary("atan2: 全象限", "atan2", [](n_float a, n_float b) { return Math::atan2(a, b); }, std::atan2, -10.0, 10.0, -10.0, 10.0, 400000);
    PowRange("pow (x>0): 底数[0.01,10] 指数[-3,3]", 400000);
    std::printf("\n%s\n", g_failed ? "FAIL: 有函数超出 ULP 上限" : "PASS: 全部函数在 ULP 上限内");
    return g_failed ? 1 : 0;
}
