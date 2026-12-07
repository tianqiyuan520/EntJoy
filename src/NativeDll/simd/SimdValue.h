// SimdValue.h — SIMD types aligned with EntJoy.Mathematics
// simd_value<float>  = WIDTH-wide float
// simd_value<int>    = WIDTH-wide int
// simd_value<float2> = pair of simd_value<float> (x,y)
// simd_value<int2>   = pair of simd_value<int> (x,y)
#pragma once
#include <atomic>
#include <limits>
#include <tuple>
#include <type_traits>
#include "NativeSIMD.h"
#include "NativeSIMD_math.h"
#include "NativeSIMD_ext.h"
#include "NativeMath.h"

// Common utility: CPU pause hint (avoid ODR violations in unity build)
static inline void CpuPause() noexcept
{
#if !defined(NSIMD_SCALAR) && defined(_MSC_VER) && (defined(_M_IX86) || defined(_M_X64))
    _mm_pause();
#elif !defined(NSIMD_SCALAR) && (defined(__x86_64__) || defined(_M_X64) || defined(__i386__))
    __asm__ __volatile__("pause");
#else
    std::atomic_signal_fence(std::memory_order_seq_cst);
#endif
}

// Forward declarations
template<typename T> struct simd_value;
struct simd_mask;

// ============================================================
// simd_value<float>
// ============================================================
template<>
struct simd_value<float> {
    n_float v;
    simd_value() = default;
#if !defined(NSIMD_SCALAR)
    explicit simd_value(n_float val) : v(val) {}
#endif
    simd_value& operator=(float s) { v = n_set1_ps(s); return *this; }
    // Non-explicit scalar broadcast constructor enables implicit float→simd_value<float> conversion
    // (needed for min(v, scalar) and operator arguments where the scalar side needs to match SIMD width)
    simd_value(float s) : v(n_set1_ps(s)) {}

    static simd_value broadcast(float s) { return simd_value{ n_set1_ps(s) }; }
    static simd_value load(const float* p) { return simd_value{ n_load_ps(p) }; }
    void store(float* p) const { n_store_ps(p, v); }

    template<typename Tarr>
    static inline simd_value gathf(const Tarr* base, n_int idx) {
        return simd_value{ n_gather_ps<sizeof(Tarr)>((const float*)base, idx) };
    }
    template<typename Tarr>
    static inline simd_value gathfy(const Tarr* base, n_int idx) {
        return simd_value{ n_gather_ps<sizeof(Tarr)>(((const float*)base) + 1, idx) };
    }


    friend simd_value operator+(simd_value a, simd_value b) { return simd_value{ n_add_ps(a.v, b.v) }; }
    friend simd_value operator-(simd_value a, simd_value b) { return simd_value{ n_sub_ps(a.v, b.v) }; }
    friend simd_value operator*(simd_value a, simd_value b) { return simd_value{ n_mul_ps(a.v, b.v) }; }
    friend simd_value operator/(simd_value a, simd_value b) { return simd_value{ n_div_ps(a.v, b.v) }; }
    // Unary minus
    friend simd_value operator-(simd_value a) { return simd_value{ n_neg_ps(a.v) }; }
    // Compound assignment (scalar operands convert via the non-explicit ctor)
    friend simd_value& operator+=(simd_value& a, simd_value b) { a.v = n_add_ps(a.v, b.v); return a; }
    friend simd_value& operator-=(simd_value& a, simd_value b) { a.v = n_sub_ps(a.v, b.v); return a; }
    friend simd_value& operator*=(simd_value& a, simd_value b) { a.v = n_mul_ps(a.v, b.v); return a; }
    // scalar float
    friend simd_value operator+(simd_value a, float b) { return simd_value{ n_add_ps(a.v, n_set1_ps(b)) }; }
    friend simd_value operator-(simd_value a, float b) { return simd_value{ n_sub_ps(a.v, n_set1_ps(b)) }; }
    friend simd_value operator*(simd_value a, float b) { return simd_value{ n_mul_ps(a.v, n_set1_ps(b)) }; }
    friend simd_value operator/(simd_value a, float b) { return simd_value{ n_div_ps(a.v, n_set1_ps(b)) }; }
    friend simd_value operator+(float a, simd_value b) { return simd_value{ n_add_ps(n_set1_ps(a), b.v) }; }
    friend simd_value operator-(float a, simd_value b) { return simd_value{ n_sub_ps(n_set1_ps(a), b.v) }; }
    friend simd_value operator*(float a, simd_value b) { return simd_value{ n_mul_ps(n_set1_ps(a), b.v) }; }
    friend simd_value operator/(float a, simd_value b) { return simd_value{ n_div_ps(n_set1_ps(a), b.v) }; }
    // scalar int → float promotion
    friend simd_value operator+(simd_value a, int b) { return simd_value{ n_add_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) }; }
    friend simd_value operator-(simd_value a, int b) { return simd_value{ n_sub_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) }; }
    friend simd_value operator*(simd_value a, int b) { return simd_value{ n_mul_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) }; }
    friend simd_value operator/(simd_value a, int b) { return simd_value{ n_div_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) }; }
    friend simd_value operator+(int a, simd_value b) { return simd_value{ n_add_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) }; }
    friend simd_value operator-(int a, simd_value b) { return simd_value{ n_sub_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) }; }
    friend simd_value operator*(int a, simd_value b) { return simd_value{ n_mul_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) }; }
    friend simd_value operator/(int a, simd_value b) { return simd_value{ n_div_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) }; }

    // SIMD float comparisons (declared only; defined after simd_mask is fully declared)
    friend simd_mask operator<(simd_value a, simd_value b);
    friend simd_mask operator<=(simd_value a, simd_value b);
    friend simd_mask operator>(simd_value a, simd_value b);
    friend simd_mask operator>=(simd_value a, simd_value b);
    friend simd_mask operator==(simd_value a, simd_value b);
    friend simd_mask operator!=(simd_value a, simd_value b);

    friend simd_value min(simd_value a, simd_value b) { return simd_value{ n_min_ps(a.v, b.v) }; }
    friend simd_value max(simd_value a, simd_value b) { return simd_value{ n_max_ps(a.v, b.v) }; }

    // Full-Width SIMD: floor/ceil/round/trunc - vectorized via native instructions
    simd_value floor() const { return simd_value{ n_floor_ps(v) }; }
    simd_value ceil()  const { return simd_value{ n_ceil_ps(v) }; }
    simd_value round() const { return simd_value{ n_round_ps(v) }; }
    simd_value trunc() const { return simd_value{ n_trunc_ps(v) }; }

    // 整宽向量超越函数：直调 NativeSIMD_math.h 的 n_*_ps（定义域与精度档在那一层统一）
    simd_value sin()    const { return simd_value{ entjoy_simd_math::Fastest::sin(v) }; }
    simd_value cos()    const { return simd_value{ entjoy_simd_math::Fastest::cos(v) }; }
    simd_value tan()    const { return simd_value{ entjoy_simd_math::Fastest::tan(v) }; }
    simd_value asin()   const { return simd_value{ entjoy_simd_math::Fastest::asin(v) }; }
    simd_value acos()   const { return simd_value{ entjoy_simd_math::Fastest::acos(v) }; }
    simd_value atan()   const { return simd_value{ entjoy_simd_math::Fastest::atan(v) }; }
    simd_value sinh()   const { return simd_value{ entjoy_simd_math::Fastest::sinh(v) }; }
    simd_value cosh()   const { return simd_value{ entjoy_simd_math::Fastest::cosh(v) }; }
    simd_value tanh()   const { return simd_value{ entjoy_simd_math::Fastest::tanh(v) }; }
    simd_value exp()    const { return simd_value{ entjoy_simd_math::Fastest::exp(v) }; }
    simd_value log()    const { return simd_value{ entjoy_simd_math::Fastest::log(v) }; }
    simd_value log10()  const { return simd_value{ entjoy_simd_math::Fastest::log10(v) }; }

    // Two-argument forms
    friend simd_value atan2(simd_value a, simd_value b) { return simd_value{ entjoy_simd_math::Fastest::atan2(a.v, b.v) }; }
    friend simd_value pow(simd_value a, simd_value b)   { return simd_value{ entjoy_simd_math::Fastest::pow(a.v, b.v) }; }

    // Simultaneous sin+cos (faster than separate calls)
    void sincos(simd_value* s, simd_value* c) const { entjoy_simd_math::Fastest::sincos(v, &s->v, &c->v); }
};

// ============================================================
// simd_mask
// ============================================================
// simd_mask — stores n_mask (uint32x4_t on NEON, __m256/__m128 on x86, bool on scalar)
// ============================================================
struct simd_mask {
    n_mask m;
    simd_mask() = default;
    explicit simd_mask(n_mask val) : m(val) {}
    static simd_mask all_true() {
#if defined(NSIMD_AVX512)
        return simd_mask{ (n_mask)0xFFFF };
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
        return simd_mask{ _mm256_castsi256_ps(_mm256_set1_epi32(-1)) };
#elif defined(NSIMD_SSE4)
        return simd_mask{ _mm_castsi128_ps(_mm_set1_epi32(-1)) };
#elif defined(NSIMD_NEON)
        return simd_mask{ vdupq_n_u32(0xFFFFFFFF) };
#else
        return simd_mask{ true };
#endif
    }
    bool all_false() const { return n_all_zero(m) != 0; }
    bool any_true() const { return n_any_true(m) != 0; }

    friend simd_mask operator&(simd_mask a, simd_mask b) { return simd_mask{ n_and_mask(a.m, b.m) }; }
    friend simd_mask operator|(simd_mask a, simd_mask b) { return simd_mask{ n_or_mask(a.m, b.m) }; }
    friend simd_mask operator^(simd_mask a, simd_mask b) { return simd_mask{ n_xor_mask(a.m, b.m) }; }
    simd_mask operator~() const { return simd_mask{ n_not_mask(m) }; }
    simd_mask& operator&=(simd_mask other) { m = n_and_mask(m, other.m); return *this; }
    simd_mask& operator|=(simd_mask other) { m = n_or_mask(m, other.m); return *this; }
    simd_mask& operator^=(simd_mask other) { m = n_xor_mask(m, other.m); return *this; }
};

// simd_value<float> comparison operators (defined after simd_mask is fully declared)
inline simd_mask operator<(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_lt_ps(a.v, b.v) }; }
inline simd_mask operator<=(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_le_ps(a.v, b.v) }; }
inline simd_mask operator>(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_gt_ps(a.v, b.v) }; }
inline simd_mask operator>=(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_ge_ps(a.v, b.v) }; }
inline simd_mask operator==(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_eq_ps(a.v, b.v) }; }
inline simd_mask operator!=(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_ne_ps(a.v, b.v) }; }

// ============================================================
// simd_value<int>
// ============================================================
template<>
struct simd_value<int> {
    n_int v;
    simd_value() = default;
#if !defined(NSIMD_SCALAR)
    explicit simd_value(n_int val) : v(val) {}
#endif
    simd_value& operator=(int s) { v = n_set1_epi32(s); return *this; }
    // Non-explicit scalar broadcast constructor enables implicit int→simd_value<int> conversion
    simd_value(int s) : v(n_set1_epi32(s)) {}

    static simd_value broadcast(int s) { return simd_value{ n_set1_epi32(s) }; }
    static simd_value sequence(int base) {
        // Use runtime width for sequence generation
        int tmp[kMaxSimdWidth];
        for (int i = 0; i < kMaxSimdWidth; i++) tmp[i] = base + i;
        return load(tmp);
    }
    static simd_value sequence(int base, int width) {
        // Runtime-width sequence: only fill 'width' lanes, rest zero
        int tmp[kMaxSimdWidth] = {0};
        for (int i = 0; i < width && i < kMaxSimdWidth; i++) tmp[i] = base + i;
        return load(tmp);
    }
    static simd_value load(const int* p) { return simd_value{ n_load_epi32(p) }; }
    void store(int* p) const { n_store_epi32(p, v); }

    static inline simd_value gather(const int* base, simd_value idx) {
        return simd_value{ n_gather_epi32(base, idx.v) };
    }

    friend simd_value operator+(simd_value a, simd_value b) { return simd_value{ n_add_epi32(a.v, b.v) }; }
    friend simd_value operator+(simd_value a, int b) { return simd_value{ n_add_epi32(a.v, n_set1_epi32(b)) }; }
    friend simd_value operator+(int a, simd_value b) { return simd_value{ n_add_epi32(n_set1_epi32(a), b.v) }; }
    friend simd_value operator-(simd_value a, simd_value b) { return simd_value{ n_sub_epi32(a.v, b.v) }; }
    friend simd_value operator-(simd_value a, int b) { return simd_value{ n_sub_epi32(a.v, n_set1_epi32(b)) }; }
    friend simd_value operator-(int a, simd_value b) { return simd_value{ n_sub_epi32(n_set1_epi32(a), b.v) }; }
    // Unary minus
    friend simd_value operator-(simd_value a) { return simd_value{ n_sub_epi32(n_set1_epi32(0), a.v) }; }
    // Compound assignment: += / -= / ^= are member operators; only add &= / |=
    // (the member ^= would otherwise make a friend ^= ambiguous).
    friend simd_value& operator&=(simd_value& a, simd_value b) { a.v = n_and_epi32(a.v, b.v); return a; }
    friend simd_value& operator|=(simd_value& a, simd_value b) { a.v = n_or_epi32(a.v, b.v); return a; }
    friend simd_value operator*(simd_value a, simd_value b) { return simd_value{ n_mullo_epi32(a.v, b.v) }; }
    friend simd_value operator*(simd_value a, int b) { return simd_value{ n_mullo_epi32(a.v, n_set1_epi32(b)) }; }
    friend simd_value operator*(int a, simd_value b) { return simd_value{ n_mullo_epi32(n_set1_epi32(a), b.v) }; }
    // unsigned int overloads（AutoSIMD 生成 2654435761u 等无符号字面量时需要）
    friend simd_value operator*(simd_value a, unsigned int b) {
        return simd_value{ n_mullo_epu32(a.v, n_set1_epi32(static_cast<int>(b))) };
    }
    friend simd_value operator+(simd_value a, unsigned int b) { return simd_value{ n_add_epi32(a.v, n_set1_epi32(static_cast<int>(b))) }; }
    friend simd_value operator-(simd_value a, unsigned int b) { return simd_value{ n_sub_epi32(a.v, n_set1_epi32(static_cast<int>(b))) }; }
    friend simd_value operator%(simd_value a, unsigned int b) {
        int la[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(la, a.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = (int)((unsigned int)la[i] % b);
        return simd_value{ n_load_epi32(lr) };
    }

    // Mixed int×float → float promotion (ISPC-style type promotion)
    friend simd_value<float> operator*(simd_value a, float b) {
        return simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
    }
    friend simd_value<float> operator*(float a, simd_value b) {
        return simd_value<float>{ n_mul_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
    }
    friend simd_value<float> operator+(simd_value a, float b) {
        return simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
    }
    friend simd_value<float> operator+(float a, simd_value b) {
        return simd_value<float>{ n_add_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
    }
    friend simd_value<float> operator-(simd_value a, float b) {
        return simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
    }
    friend simd_value<float> operator-(float a, simd_value b) {
        return simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
    }
    friend simd_value<float> operator/(simd_value a, float b) {
        return simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
    }
    friend simd_value<float> operator/(float a, simd_value b) {
        return simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
    }

    // 隐式 int→float 提升：AutoSIMD 把 uniform int 循环变量 broadcast 成 simd_value<int>，再与
    // simd_value<float> 混合（A[i]*dx、dx+C[i]、dx<A[i] 等）。一条隐式转换覆盖所有混合算术/比较，
    // 优于逐个运算符重载。
    operator simd_value<float>() const { return simd_value<float>{ n_cvtepi32_ps(v) }; }

    // Integer division (no native SIMD instruction, per-lane fallback)
    friend simd_value operator/(simd_value a, simd_value b) {
        int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(la, a.v); n_store_epi32(lb, b.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] / lb[i];
        return simd_value{ n_load_epi32(lr) };
    }
    friend simd_value operator/(simd_value a, int b) {
        int la[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(la, a.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] / b;
        return simd_value{ n_load_epi32(lr) };
    }
    friend simd_value operator/(int a, simd_value b) {
        int lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(lb, b.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = a / lb[i];
        return simd_value{ n_load_epi32(lr) };
    }

    // compound assignments（AutoSIMD 生成 v_sum += / ^= 时需要）
    simd_value& operator+=(simd_value other) { v = n_add_epi32(v, other.v); return *this; }
    simd_value& operator-=(simd_value other) { v = n_sub_epi32(v, other.v); return *this; }
    simd_value& operator^=(simd_value other) { v = n_xor_epi32(v, other.v); return *this; }

    // Bitwise: & / | / ^（AutoSIMD 分支条件用）
    friend simd_value operator&(simd_value a, simd_value b) { return simd_value{ n_and_epi32(a.v, b.v) }; }
    friend simd_value operator|(simd_value a, simd_value b) { return simd_value{ n_or_epi32(a.v, b.v) }; }
    friend simd_value operator^(simd_value a, simd_value b) { return simd_value{ n_xor_epi32(a.v, b.v) }; }

    // Shift: >> / <<（AutoSIMD LCG 迭代用）。算术右移对应 C# `int >>`（符号扩展，n_srai_epi32），
    // 逻辑右移对应 C# `uint >>`（零填充，n_srli_epi32）：只留算术版会让持 uint 值的向量位移出错。
    friend simd_value operator>>(simd_value a, int shift) { return simd_value{ n_srai_epi32(a.v, shift) }; }
    friend simd_value operator>>(simd_value a, unsigned int shift) { return simd_value{ n_srli_epi32(a.v, shift) }; }
    friend simd_value operator<<(simd_value a, int shift) { return simd_value{ n_slli_epi32(a.v, shift) }; }
    friend simd_value operator<<(simd_value a, simd_value shift) {
        n_int counts = n_and_epi32(shift.v, n_set1_epi32(31));
#if defined(NSIMD_AVX512)
        return simd_value{ _mm512_sllv_epi32(a.v, counts) };
#elif defined(NSIMD_AVX2)
        return simd_value{ _mm256_sllv_epi32(a.v, counts) };
#else
        int values[NSIMD_WIDTH], shifts[NSIMD_WIDTH], result[NSIMD_WIDTH];
        n_store_epi32(values, a.v);
        n_store_epi32(shifts, counts);
        for (int i = 0; i < NSIMD_WIDTH; i++)
            result[i] = static_cast<int>(static_cast<unsigned int>(values[i]) << shifts[i]);
        return simd_value{ n_load_epi32(result) };
#endif
    }

    // Modulo（per-lane 标量回退，无 SIMD 指令）
    friend simd_value operator%(simd_value a, simd_value b) {
        int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(la, a.v); n_store_epi32(lb, b.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] % lb[i];
        return simd_value{ n_load_epi32(lr) };
    }
    friend simd_value operator%(simd_value a, int b) {
        int la[NSIMD_WIDTH], lr[NSIMD_WIDTH];
        n_store_epi32(la, a.v);
        for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] % b;
        return simd_value{ n_load_epi32(lr) };
    }

    // convert(int) 重载：AutoSIMD 生成 simd_value<int>::convert(simd_value<int>) 时需要
    static simd_value convert(simd_value<int> i) { return i; }

    // Full-Width SIMD: min/max (vectorized int)
    friend simd_value min(simd_value a, simd_value b) { return simd_value{ n_min_epi32(a.v, b.v) }; }
    friend simd_value max(simd_value a, simd_value b) { return simd_value{ n_max_epi32(a.v, b.v) }; }

    // Full-Width SIMD: float->int truncation conversion
    static simd_value convert(simd_value<float> f) { return simd_value{ n_cvttps_epi32(f.v) }; }

    // Per-lane comparisons with scalar return simd_mask
    simd_mask operator<(int s) const { return simd_mask{ n_cmp_lt_epi32(v, n_set1_epi32(s)) }; }
    simd_mask operator<=(int s) const { return simd_mask{ n_cmp_le_epi32(v, n_set1_epi32(s)) }; }
    simd_mask operator>(int s) const { return simd_mask{ n_cmp_gt_epi32(v, n_set1_epi32(s)) }; }
    simd_mask operator>=(int s) const { return simd_mask{ n_cmp_ge_epi32(v, n_set1_epi32(s)) }; }
    simd_mask operator==(int s) const { return simd_mask{ n_cmp_eq_epi32(v, n_set1_epi32(s)) }; }
    simd_mask operator!=(int s) const { return simd_mask{ n_not_mask((*this == s).m) }; }
    // scalar < simd_value
    friend simd_mask operator<(int s, simd_value a) { return simd_mask{ n_cmp_lt_epi32(n_set1_epi32(s), a.v) }; }
    friend simd_mask operator<=(int s, simd_value a) { return simd_mask{ n_cmp_le_epi32(n_set1_epi32(s), a.v) }; }
    friend simd_mask operator>(int s, simd_value a) { return simd_mask{ n_cmp_gt_epi32(n_set1_epi32(s), a.v) }; }
    friend simd_mask operator>=(int s, simd_value a) { return simd_mask{ n_cmp_ge_epi32(n_set1_epi32(s), a.v) }; }
    friend simd_mask operator==(int s, simd_value a) { return simd_mask{ n_cmp_eq_epi32(n_set1_epi32(s), a.v) }; }

    // simd_value < simd_value → simd_mask
    simd_mask operator<(simd_value a) const { return simd_mask{ n_cmp_lt_epi32(v, a.v) }; }
    simd_mask operator<=(simd_value a) const { return simd_mask{ n_cmp_le_epi32(v, a.v) }; }
    simd_mask operator>(simd_value a) const { return simd_mask{ n_cmp_gt_epi32(v, a.v) }; }
    simd_mask operator>=(simd_value a) const { return simd_mask{ n_cmp_ge_epi32(v, a.v) }; }
    simd_mask operator==(simd_value a) const { return simd_mask{ n_cmp_eq_epi32(v, a.v) }; }
    simd_mask operator!=(simd_value a) const { return simd_mask{ n_not_mask((*this == a).m) }; }
};

// ============================================================
// Type-specific SIMD operations: unsigned integer modulo
// ============================================================

/// <summary>
/// Narrow-integer truncation in the vector domain: 对应 C# 的 (byte)/(sbyte)/(ushort)/(short)。
/// 值仍以 int32 lane 承载，截断 + 符号扩展在这里做，避免把 simd 值 C 风格转型成标量。
/// </summary>
static inline simd_value<int> simd_trunc_u8(simd_value<int> v) {
#if defined(NSIMD_AVX512)
    return simd_value<int>{ _mm512_and_si512(v.v, _mm512_set1_epi32(0xFF)) };
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return simd_value<int>{ _mm256_and_si256(v.v, _mm256_set1_epi32(0xFF)) };
#elif defined(NSIMD_SSE4)
    return simd_value<int>{ _mm_and_si128(v.v, _mm_set1_epi32(0xFF)) };
#else
    int tmp[NSIMD_WIDTH]; v.store(tmp);
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (unsigned char)tmp[i];
    return simd_value<int>::load(tmp);
#endif
}

static inline simd_value<int> simd_trunc_s8(simd_value<int> v) {
#if defined(NSIMD_AVX512)
    return simd_value<int>{ _mm512_srai_epi32(_mm512_slli_epi32(v.v, 24), 24) };
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return simd_value<int>{ _mm256_srai_epi32(_mm256_slli_epi32(v.v, 24), 24) };
#elif defined(NSIMD_SSE4)
    return simd_value<int>{ _mm_srai_epi32(_mm_slli_epi32(v.v, 24), 24) };
#else
    int tmp[NSIMD_WIDTH]; v.store(tmp);
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (signed char)tmp[i];
    return simd_value<int>::load(tmp);
#endif
}

static inline simd_value<int> simd_trunc_u16(simd_value<int> v) {
#if defined(NSIMD_AVX512)
    return simd_value<int>{ _mm512_and_si512(v.v, _mm512_set1_epi32(0xFFFF)) };
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return simd_value<int>{ _mm256_and_si256(v.v, _mm256_set1_epi32(0xFFFF)) };
#elif defined(NSIMD_SSE4)
    return simd_value<int>{ _mm_and_si128(v.v, _mm_set1_epi32(0xFFFF)) };
#else
    int tmp[NSIMD_WIDTH]; v.store(tmp);
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (unsigned short)tmp[i];
    return simd_value<int>::load(tmp);
#endif
}

static inline simd_value<int> simd_trunc_s16(simd_value<int> v) {
#if defined(NSIMD_AVX512)
    return simd_value<int>{ _mm512_srai_epi32(_mm512_slli_epi32(v.v, 16), 16) };
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return simd_value<int>{ _mm256_srai_epi32(_mm256_slli_epi32(v.v, 16), 16) };
#elif defined(NSIMD_SSE4)
    return simd_value<int>{ _mm_srai_epi32(_mm_slli_epi32(v.v, 16), 16) };
#else
    int tmp[NSIMD_WIDTH]; v.store(tmp);
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (short)tmp[i];
    return simd_value<int>::load(tmp);
#endif
}

/// <summary>
/// SIMD unsigned integer modulo with constant divisor.
/// For power-of-2 divisors, uses bit mask. Otherwise uses unsigned modulo.
/// </summary>
inline simd_value<int> simd_mod_u32(simd_value<int> x, unsigned int d) {
    if (d == 1) return simd_value<int>(0);
    if ((d & (d - 1)) == 0)
        return x & (int)(d - 1);  // Power of 2: x % (2^n) = x & (2^n - 1)
    
    // General case: unsigned modulo
    // Extract lanes, compute unsigned modulo, pack back
    int tmp[NSIMD_WIDTH];
    x.store(tmp);
    // 必须禁向量化：clang 会把这段标量取模循环向量化回 SIMD（uint 取模模拟超长），
    // 在宽向量下导致编译爆炸。
    #pragma clang loop vectorize(disable)
    for (int i = 0; i < NSIMD_WIDTH; i++)
        tmp[i] = (int)((unsigned int)tmp[i] % d);
    return simd_value<int>::load(tmp);
}

// ============================================================
// Runtime width helpers
// ============================================================

/// <summary>
/// Create a mask that is active only for the first 'width' lanes.
/// Used when runtime width < compile-time width.
/// </summary>
inline simd_mask n_active_mask_for_width(int width) {
    return simd_value<int>::sequence(0) < simd_value<int>::broadcast(width);
}

/// <summary>
/// Get the active lane count for store operations.
/// When runtime width < kMaxSimdWidth, only store 'width' lanes.
/// </summary>
inline void simd_store_active(int* dst, simd_value<int> src, int width) {
    int tmp[kMaxSimdWidth];
    src.store(tmp);
    for (int i = 0; i < width && i < kMaxSimdWidth; i++)
        dst[i] = tmp[i];
}

// ============================================================
// simd_value<EntJoy::Mathematics::float2>
// ============================================================
template<>
struct simd_value<EntJoy::Mathematics::float2> {
    simd_value<float> x;
    simd_value<float> y;

    simd_value() = default;
    simd_value(simd_value<float> x_, simd_value<float> y_) : x(x_), y(y_) {}
    static simd_value broadcast(EntJoy::Mathematics::float2 s) {
        return simd_value{ simd_value<float>::broadcast(s.x()), simd_value<float>::broadcast(s.y()) };
    }
    // Broadcast constructor: scalar float2 → all lanes = s
    simd_value(EntJoy::Mathematics::float2 s) : x(simd_value<float>::broadcast(s.x())), y(simd_value<float>::broadcast(s.y())) {}
    simd_value floor() const { return simd_value{ x.floor(), y.floor() }; }

    static simd_value gather(const EntJoy::Mathematics::float2* base, simd_value<int> idx) {
        simd_value v;
        v.x = simd_value<float>::gathf(base, idx.v);
        v.y = simd_value<float>::gathfy(base, idx.v);
        return v;
    }

    // Component-wise arithmetic: float2 × float2
    friend simd_value operator+(simd_value a, simd_value b) { return simd_value{ a.x + b.x, a.y + b.y }; }
    friend simd_value operator-(simd_value a, simd_value b) { return simd_value{ a.x - b.x, a.y - b.y }; }
    friend simd_value operator*(simd_value a, simd_value b) { return simd_value{ a.x * b.x, a.y * b.y }; }
    friend simd_value operator/(simd_value a, simd_value b) { return simd_value{ a.x / b.x, a.y / b.y }; }
    // scalar float broadcast
    friend simd_value operator+(simd_value a, float b) { return simd_value{ a.x + b, a.y + b }; }
    friend simd_value operator-(simd_value a, float b) { return simd_value{ a.x - b, a.y - b }; }
    friend simd_value operator*(simd_value a, float b) { return simd_value{ a.x * b, a.y * b }; }
    friend simd_value operator/(simd_value a, float b) { return simd_value{ a.x / b, a.y / b }; }
    friend simd_value operator+(float a, simd_value b) { return simd_value{ a + b.x, a + b.y }; }
    friend simd_value operator-(float a, simd_value b) { return simd_value{ a - b.x, a - b.y }; }
    friend simd_value operator*(float a, simd_value b) { return simd_value{ a * b.x, a * b.y }; }
    friend simd_value operator/(float a, simd_value b) { return simd_value{ a / b.x, a / b.y }; }
    // scalar int → float promotion
    friend simd_value operator+(simd_value a, int b) { return simd_value{ a.x + b, a.y + b }; }
    friend simd_value operator-(simd_value a, int b) { return simd_value{ a.x - b, a.y - b }; }
    friend simd_value operator*(simd_value a, int b) { return simd_value{ a.x * b, a.y * b }; }
    friend simd_value operator/(simd_value a, int b) { return simd_value{ a.x / b, a.y / b }; }
    friend simd_value operator+(int a, simd_value b) { return simd_value{ a + b.x, a + b.y }; }
    friend simd_value operator-(int a, simd_value b) { return simd_value{ a - b.x, a - b.y }; }
    friend simd_value operator*(int a, simd_value b) { return simd_value{ a * b.x, a * b.y }; }
    friend simd_value operator/(int a, simd_value b) { return simd_value{ a / b.x, a / b.y }; }
    // scalar float2 broadcast → component-wise (for decomposed varying + uniform)
    friend simd_value<float> operator-(simd_value<float> a, EntJoy::Mathematics::float2 b) { return a - b.x(); }
    friend simd_value<float> operator+(simd_value<float> a, EntJoy::Mathematics::float2 b) { return a + b.x(); }
    friend simd_value<float> operator*(simd_value<float> a, EntJoy::Mathematics::float2 b) { return a * b.x(); }

};

// ============================================================
// simd_value<EntJoy::Mathematics::int2>
// ============================================================
template<>
struct simd_value<EntJoy::Mathematics::int2> {
    simd_value<int> x;
    simd_value<int> y;

    simd_value() = default;
    simd_value(simd_value<int> x_, simd_value<int> y_) : x(x_), y(y_) {}
    static simd_value broadcast(EntJoy::Mathematics::int2 s) {
        return simd_value{ simd_value<int>::broadcast(s.x()), simd_value<int>::broadcast(s.y()) };
    }
    // Broadcast constructor: scalar int2 → all lanes = s
    simd_value(EntJoy::Mathematics::int2 s) : x(simd_value<int>::broadcast(s.x())), y(simd_value<int>::broadcast(s.y())) {}

    static simd_value gather(const EntJoy::Mathematics::int2* base, simd_value<int> idx) {
        // Use float gather (proven correct for float2) then cast to int via bitcast
        simd_value v;
#if defined(NSIMD_AVX2)
        v.x.v = _mm256_castps_si256(_mm256_i32gather_ps((const float*)base, idx.v, 8));
        v.y.v = _mm256_castps_si256(_mm256_i32gather_ps(((const float*)base) + 1, idx.v, 8));
#else
        // H2+H3: SSE4/NEON/scalar fallback with explicit stride=8
        // int2 is 8 bytes, so stride must be 8, not the default 4
        const int* baseInt = (const int*)base;
        const int* baseIntY = (const int*)base + 1;
        int w = NSIMD_WIDTH;
        int idxArr[NSIMD_WIDTH];
        int xArr[NSIMD_WIDTH];
        int yArr[NSIMD_WIDTH];
        n_store_epi32(idxArr, idx.v);
        for (int i = 0; i < w; i++) {
            xArr[i] = *(const int*)((const char*)baseInt + idxArr[i] * 8);
            yArr[i] = *(const int*)((const char*)baseIntY + idxArr[i] * 8);
        }
        v.x.v = n_load_epi32(xArr);
        v.y.v = n_load_epi32(yArr);
#endif
        return v;
    }

    // Component-wise arithmetic: int2 × int2
    friend simd_value operator+(simd_value a, simd_value b) { return simd_value{ a.x + b.x, a.y + b.y }; }
    friend simd_value operator-(simd_value a, simd_value b) { return simd_value{ a.x - b.x, a.y - b.y }; }
    friend simd_value operator*(simd_value a, simd_value b) { return simd_value{ a.x * b.x, a.y * b.y }; }
    // scalar int broadcast
    friend simd_value operator+(simd_value a, int b) { return simd_value{ a.x + b, a.y + b }; }
    friend simd_value operator-(simd_value a, int b) { return simd_value{ a.x - b, a.y - b }; }
    friend simd_value operator*(simd_value a, int b) { return simd_value{ a.x * b, a.y * b }; }
    friend simd_value operator*(simd_value a, unsigned int b) { return simd_value{ a.x * (int)b, a.y * (int)b }; }
    friend simd_value operator*(unsigned int b, simd_value a) { return a * b; }
    friend simd_value operator/(simd_value a, int b) { return simd_value{ a.x / b, a.y / b }; }
    friend simd_value operator+(int a, simd_value b) { return simd_value{ a + b.x, a + b.y }; }
    friend simd_value operator-(int a, simd_value b) { return simd_value{ a - b.x, a - b.y }; }
    friend simd_value operator*(int a, simd_value b) { return simd_value{ a * b.x, a * b.y }; }
    friend simd_value operator/(int a, simd_value b) { return simd_value{ a / b.x, a / b.y }; }
    // scalar float → float2 promotion (ISPC-style: int2 × float → float2, int-to-float convert each component)
    friend simd_value<EntJoy::Mathematics::float2> operator*(simd_value a, float b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
            simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) }
        };
    }
    friend simd_value<EntJoy::Mathematics::float2> operator*(float a, simd_value b) { return b * a; }
    friend simd_value<EntJoy::Mathematics::float2> operator+(simd_value a, float b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
            simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) }
        };
    }
    friend simd_value<EntJoy::Mathematics::float2> operator+(float a, simd_value b) { return b + a; }
    friend simd_value<EntJoy::Mathematics::float2> operator-(simd_value a, float b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
            simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) }
        };
    }
    friend simd_value<EntJoy::Mathematics::float2> operator-(float a, simd_value b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.x.v)) },
            simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.y.v)) }
        };
    }
    friend simd_value<EntJoy::Mathematics::float2> operator/(simd_value a, float b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
            simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) }
        };
    }
    friend simd_value<EntJoy::Mathematics::float2> operator/(float a, simd_value b) {
        return simd_value<EntJoy::Mathematics::float2>{
            simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.x.v)) },
            simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.y.v)) }
        };
    }

    // Full-Width SIMD: float2→int2 truncation conversion (via component-wise cvttps)
    static simd_value convert(simd_value<EntJoy::Mathematics::float2> f) {
        return simd_value{ simd_value<int>::convert(f.x), simd_value<int>::convert(f.y) };
    }
};

// ============================================================
// Global SIMD operations
// ============================================================
#include "SimdDouble.h"

static inline simd_value<float> blend(simd_value<float> f, simd_value<float> t, simd_mask m) {
    return simd_value<float>{ n_blend_ps(f.v, t.v, m.m) };
}
static inline simd_value<int> blend(simd_value<int> f, simd_value<int> t, simd_mask m) {
    return simd_value<int>{ n_blend_epi32(f.v, t.v, m.m) };
}
static inline simd_value<EntJoy::Mathematics::float2> blend(
    simd_value<EntJoy::Mathematics::float2> f, simd_value<EntJoy::Mathematics::float2> t, simd_mask m) {
    return simd_value<EntJoy::Mathematics::float2>{ blend(f.x, t.x, m), blend(f.y, t.y, m) };
}
static inline simd_value<EntJoy::Mathematics::int2> blend(
    simd_value<EntJoy::Mathematics::int2> f, simd_value<EntJoy::Mathematics::int2> t, simd_mask m) {
    return simd_value<EntJoy::Mathematics::int2>{ blend(f.x, t.x, m), blend(f.y, t.y, m) };
}

// ============================================================
// 无符号整数运算（C# 的 uint / uint2 语义）
//   C++ 的 int 运算是有符号的：/ % >> 都按补码符号解释，直接沿用会静默错值。
//   这里按"操作数是否无符号"提供同一组 helper 的重载：标量、simd_value<int>、
//   以及 2 分量 pair（simd_value<int2> / int2），翻译器只按符号性选函数名。
// ============================================================
static inline simd_value<int> simd_div_u32(simd_value<int> a, simd_value<int> b) {
    int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
    a.store(la); b.store(lb);
    // 必须禁向量化：clang 会把标量无符号除法模拟成超长序列，宽向量下编译爆炸。
    #pragma clang loop vectorize(disable)
    for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = (int)((unsigned int)la[i] / (unsigned int)lb[i]);
    return simd_value<int>::load(lr);
}
static inline simd_value<int> simd_div_u32(simd_value<int> a, unsigned int b) {
    return simd_div_u32(a, simd_value<int>((int)b));
}
static inline simd_value<int> simd_mod_u32(simd_value<int> a, simd_value<int> b) {
    int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
    a.store(la); b.store(lb);
    #pragma clang loop vectorize(disable)
    for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = (int)((unsigned int)la[i] % (unsigned int)lb[i]);
    return simd_value<int>::load(lr);
}
static inline simd_value<int> simd_shr_u32(simd_value<int> a, int shift) {
    return simd_value<int>{ n_srli_epi32(a.v, shift & 31) };
}
static inline simd_value<EntJoy::Mathematics::int2> simd_div_u32(
    simd_value<EntJoy::Mathematics::int2> a, simd_value<EntJoy::Mathematics::int2> b) {
    return simd_value<EntJoy::Mathematics::int2>{ simd_div_u32(a.x, b.x), simd_div_u32(a.y, b.y) };
}
static inline simd_value<EntJoy::Mathematics::int2> simd_div_u32(
    simd_value<EntJoy::Mathematics::int2> a, unsigned int b) {
    return simd_value<EntJoy::Mathematics::int2>{ simd_div_u32(a.x, b), simd_div_u32(a.y, b) };
}
static inline simd_value<EntJoy::Mathematics::int2> simd_mod_u32(
    simd_value<EntJoy::Mathematics::int2> a, simd_value<EntJoy::Mathematics::int2> b) {
    return simd_value<EntJoy::Mathematics::int2>{ simd_mod_u32(a.x, b.x), simd_mod_u32(a.y, b.y) };
}
static inline simd_value<EntJoy::Mathematics::int2> simd_mod_u32(
    simd_value<EntJoy::Mathematics::int2> a, unsigned int b) {
    return simd_value<EntJoy::Mathematics::int2>{ simd_mod_u32(a.x, b), simd_mod_u32(a.y, b) };
}
static inline simd_value<EntJoy::Mathematics::int2> simd_shr_u32(
    simd_value<EntJoy::Mathematics::int2> a, int shift) {
    return simd_value<EntJoy::Mathematics::int2>{ simd_shr_u32(a.x, shift), simd_shr_u32(a.y, shift) };
}
static inline EntJoy::Mathematics::int2 simd_div_u32(EntJoy::Mathematics::int2 a, EntJoy::Mathematics::int2 b) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x() / (unsigned int)b.x()),
        (int)((unsigned int)a.y() / (unsigned int)b.y()));
}
static inline EntJoy::Mathematics::int2 simd_mod_u32(EntJoy::Mathematics::int2 a, EntJoy::Mathematics::int2 b) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x() % (unsigned int)b.x()),
        (int)((unsigned int)a.y() % (unsigned int)b.y()));
}
static inline EntJoy::Mathematics::int2 simd_shr_u32(EntJoy::Mathematics::int2 a, int shift) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x() >> (shift & 31)),
        (int)((unsigned int)a.y() >> (shift & 31)));
}

static inline float hmin(simd_value<float> v) { return n_hmin_ps(v.v); }
static inline float hmax(simd_value<float> v) { return n_hmax_ps(v.v); }
static inline float hsum(simd_value<float> v) { return n_hsum_ps(v.v); }
static inline int hmin(simd_value<int> v) { return n_hmin_epi32(v.v); }
static inline int hmax(simd_value<int> v) { return n_hmax_epi32(v.v); }
static inline int hmin_idx(simd_value<float> val, simd_value<int> idx) { return n_hmin_idx(val.v, idx.v); }

// 向量数学入口（ADL 目标，供 AutoSIMD 生成的代码按名调用）
// Native SIMD values use the Fastest math kernels by default.
#include <cmath>
static inline simd_value<float> sin(simd_value<float> v)   { return simd_value<float>{ entjoy_simd_math::Fastest::sin(v.v) }; }
static inline simd_value<float> cos(simd_value<float> v)   { return simd_value<float>{ entjoy_simd_math::Fastest::cos(v.v) }; }
static inline simd_value<float> tan(simd_value<float> v)   { return simd_value<float>{ entjoy_simd_math::Fastest::tan(v.v) }; }
static inline simd_value<float> asin(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::asin(v.v) }; }
static inline simd_value<float> acos(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::acos(v.v) }; }
static inline simd_value<float> atan(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::atan(v.v) }; }
static inline simd_value<float> sinh(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::sinh(v.v) }; }
static inline simd_value<float> cosh(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::cosh(v.v) }; }
static inline simd_value<float> tanh(simd_value<float> v)  { return simd_value<float>{ entjoy_simd_math::Fastest::tanh(v.v) }; }
static inline simd_value<float> exp(simd_value<float> v)   { return simd_value<float>{ entjoy_simd_math::Fastest::exp(v.v) }; }
static inline simd_value<float> log(simd_value<float> v)   { return simd_value<float>{ entjoy_simd_math::Fastest::log(v.v) }; }
static inline simd_value<float> log10(simd_value<float> v) { return simd_value<float>{ entjoy_simd_math::Fastest::log10(v.v) }; }

// SIMD element-wise min/max (named to avoid Windows min/max macro conflict)
static inline simd_value<int> simd_max(simd_value<int> a, simd_value<int> b) { return simd_value<int>{ n_max_epi32(a.v, b.v) }; }
static inline simd_value<int> simd_min(simd_value<int> a, simd_value<int> b) { return simd_value<int>{ n_min_epi32(a.v, b.v) }; }
static inline simd_value<float> simd_max(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_max_ps(a.v, b.v) }; }
static inline simd_value<float> simd_min(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_min_ps(a.v, b.v) }; }

namespace EntJoy::Mathematics {
    template<typename T>
    inline simd_value<T> clampOrdered(simd_value<T> x, simd_value<T> lo, simd_value<T> hi) {
        return blend(blend(x, hi, x > hi), lo, x < lo);
    }

    inline simd_value<float> roundMode(simd_value<float> value, int mode) {
        switch (mode) {
            case 1: {
                auto whole = value.trunc();
                auto absFraction = simd_value<float>{ n_fabs_ps((value - whole).v) };
                auto sign = n_and_epi32(std::bit_cast<n_int>(value.v), n_set1_epi32(INT32_MIN));
                auto step = std::bit_cast<n_float>(n_or_epi32(sign, n_set1_epi32(0x3f800000)));
                return blend(whole, whole + simd_value<float>{ step }, absFraction >= 0.5f);
            }
            case 2: return value.trunc();
            case 3: return value.floor();
            case 4: return value.ceil();
            default: return value.round();
        }
    }

    inline simd_value<float> roundDigitsMode(simd_value<float> value, int digits, int mode) {
        float power = 1;
        for (int i = 0; i < digits; ++i) power *= 10;
        auto rounded = roundMode(value * power, mode) / power;
        return blend(value, rounded, simd_value<float>{ n_fabs_ps(value.v) } < 1e8f);
    }

    inline simd_value<float> roundDigits(simd_value<float> value, int digits) {
        return roundDigitsMode(value, digits, 0);
    }

    inline simd_value<float> dot(simd_value<float2> a, simd_value<float2> b) { return a.x * b.x + a.y * b.y; }
    inline simd_value<float> lengthsq(simd_value<float2> v) { return dot(v, v); }
    inline simd_value<float> distancesq(simd_value<float2> a, simd_value<float2> b) { return lengthsq(b - a); }
    inline simd_value<float> distancesq(simd_value<float> a, simd_value<float> b) { auto d = b - a; return d * d; }

    namespace detail {
        inline n_double widenedLength(n_double x, n_double y) {
            return n_sqrt_pd(n_add_pd(n_mul_pd(x, x), n_mul_pd(y, y)));
        }
    }

    inline simd_value<float> length(simd_value<float2> v) {
        auto lower = detail::widenedLength(n_widen_ps<false>(v.x.v), n_widen_ps<false>(v.y.v));
        auto upper = detail::widenedLength(n_widen_ps<true>(v.x.v), n_widen_ps<true>(v.y.v));
        return simd_value<float>{ n_narrow_pd(lower, upper) };
    }

    inline simd_value<float2> normalize(simd_value<float2> v) {
        auto absX = simd_value<float>{ n_fabs_ps(v.x.v) };
        auto absY = simd_value<float>{ n_fabs_ps(v.y.v) };
        auto valid = (absX < INFINITY) & (absY < INFINITY) & ((absX > 0.f) | (absY > 0.f));
        auto x = blend(simd_value<float>(1.f), v.x, valid);
        auto y = blend(simd_value<float>(0.f), v.y, valid);
        auto xLo = n_widen_ps<false>(x.v), xHi = n_widen_ps<true>(x.v);
        auto yLo = n_widen_ps<false>(y.v), yHi = n_widen_ps<true>(y.v);
        auto one = n_set1_pd(1.0);
        auto inverseLo = n_div_pd(one, detail::widenedLength(xLo, yLo));
        auto inverseHi = n_div_pd(one, detail::widenedLength(xHi, yHi));
        auto unitX = simd_value<float>{ n_narrow_pd(n_mul_pd(xLo, inverseLo), n_mul_pd(xHi, inverseHi)) };
        auto unitY = simd_value<float>{ n_narrow_pd(n_mul_pd(yLo, inverseLo), n_mul_pd(yHi, inverseHi)) };
        auto zero = simd_value<float>(0.f);
        return { blend(zero, unitX, valid), blend(zero, unitY, valid) };
    }

    inline simd_value<float> min(simd_value<float> a, simd_value<float> b) { return blend(b, a, a < b); }
    inline simd_value<float> max(simd_value<float> a, simd_value<float> b) { return blend(b, a, a > b); }
    inline simd_value<int> min(simd_value<int> a, simd_value<int> b) { return simd_min(a, b); }
    inline simd_value<int> max(simd_value<int> a, simd_value<int> b) { return simd_max(a, b); }
    inline simd_value<int2> min(simd_value<int2> a, simd_value<int2> b) {
        return { Mathematics::min(a.x, b.x), Mathematics::min(a.y, b.y) };
    }
    inline simd_value<int2> max(simd_value<int2> a, simd_value<int2> b) {
        return { Mathematics::max(a.x, b.x), Mathematics::max(a.y, b.y) };
    }

    namespace detail {
        template<bool minimum>
        inline simd_value<float> extremumComponent(simd_value<float> a, simd_value<float> b) {
            auto result = minimum ? Mathematics::min(a, b) : Mathematics::max(a, b);
            n_int aBits = std::bit_cast<n_int>(a.v), bBits = std::bit_cast<n_int>(b.v);
            n_int zeroBits = minimum ? n_or_epi32(aBits, bBits) : n_and_epi32(aBits, bBits);
            result = blend(result, simd_value<float>{ std::bit_cast<n_float>(zeroBits) }, (a == 0.f) & (b == 0.f));
            return blend(result, a, simd_mask{ n_is_nan_ps(a.v) });
        }
    }

    inline simd_value<float> minIeeeF(simd_value<float> a, simd_value<float> b) {
        return detail::extremumComponent<true>(a, b);
    }
    inline simd_value<float> maxIeeeF(simd_value<float> a, simd_value<float> b) {
        return detail::extremumComponent<false>(a, b);
    }

    inline simd_value<float2> min(simd_value<float2> a, simd_value<float2> b) {
        return { minIeeeF(a.x, b.x), minIeeeF(a.y, b.y) };
    }
    inline simd_value<float2> max(simd_value<float2> a, simd_value<float2> b) {
        return { maxIeeeF(a.x, b.x), maxIeeeF(a.y, b.y) };
    }

    inline simd_value<int> clamp(simd_value<int> v, simd_value<int> lo, simd_value<int> hi) {
        return Mathematics::min(Mathematics::max(v, lo), hi);
    }
    inline simd_value<int2> clamp(simd_value<int2> v, simd_value<int2> lo, simd_value<int2> hi) {
        return Mathematics::min(Mathematics::max(v, lo), hi);
    }
    inline simd_value<float2> clamp(simd_value<float2> v, simd_value<float2> lo, simd_value<float2> hi) {
        return Mathematics::min(Mathematics::max(v, lo), hi);
    }

    inline simd_value<float2> abs(simd_value<float2> v) {
        return { simd_value<float>{ n_fabs_ps(v.x.v) }, simd_value<float>{ n_fabs_ps(v.y.v) } };
    }
    inline simd_value<int2> abs(simd_value<int2> v) {
#if NSIMD_WIDTH == 1
        return { detail::absWrapping(v.x.v), detail::absWrapping(v.y.v) };
#else
        return { simd_max(v.x, -v.x), simd_max(v.y, -v.y) };
#endif
    }
    inline simd_value<float> floor(simd_value<float> v) { return v.floor(); }
    inline simd_value<float2> floor(simd_value<float2> v) { return v.floor(); }
    inline simd_value<float> ceil(simd_value<float> v) { return v.ceil(); }
    inline simd_value<float2> ceil(simd_value<float2> v) { return { v.x.ceil(), v.y.ceil() }; }
    inline simd_value<float2> lerp(simd_value<float2> a, simd_value<float2> b, simd_value<float> t) {
        return { a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t };
    }
}
