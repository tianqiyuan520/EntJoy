// NativeSIMD.h - cross-platform SIMD abstraction layer
// Provides AVX2 / SSE4 / NEON / scalar fallback via unified interface
// All loads use unaligned access (loadu), no alignment guarantees needed
#pragma once
#include <cmath>
#include <cstring>
#include <algorithm>
#include <bit>
#include <cstdint>
#include <limits>

// ============================================================
// Platform detection (priority: x86 > ARM > scalar)
// ============================================================
#if !defined(NSIMD_AVX512) && !defined(NSIMD_AVX2) && !defined(NSIMD_AVX) && \
    !defined(NSIMD_SSE4) && !defined(NSIMD_NEON) && !defined(NSIMD_SCALAR)
#if defined(__AVX512F__) && defined(__AVX512DQ__) && defined(__AVX512BW__)
    // 组合函数需要 AVX512DQ，8/16 位整数转换与运算需要 AVX512BW。
    #define NSIMD_AVX512 1
#elif defined(__AVX2__)
    #define NSIMD_AVX2 1
#elif defined(__AVX__)
    // 256 位整数分支依赖 AVX2 指令；仅 AVX 目标走 128 位 SSE4 路径，避免生成 AVX-only CPU 不可执行的代码。
    #define NSIMD_SSE4 1
#elif defined(__SSE4_2__) || defined(__SSE4_1__) || defined(__SSE__) || defined(_M_IX86_FP) || defined(_M_X64)
    #define NSIMD_SSE4 1
#elif defined(__aarch64__) || defined(_M_ARM64)
    // NEON 实现用到 vdivq_f32 / vrnd*q_f32 等 ARMv8 指令，AArch32 走标量路径
    #define NSIMD_NEON 1
#else
    #define NSIMD_SCALAR 1
#endif
#endif

#if defined(NSIMD_AVX) && !defined(NSIMD_AVX2) && !defined(NSIMD_AVX512)
    #undef NSIMD_AVX
    #define NSIMD_SSE4 1
#endif

#ifndef NSIMD_WIDTH
#if defined(NSIMD_AVX512)
    #define NSIMD_WIDTH 16
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    #define NSIMD_WIDTH 8
#elif defined(NSIMD_SSE4) || defined(NSIMD_NEON)
    #define NSIMD_WIDTH 4
#else
    #define NSIMD_WIDTH 1
#endif
#endif

#if defined(NSIMD_AVX512) || defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    #include <immintrin.h>
#elif defined(NSIMD_SSE4)
    #include <smmintrin.h>
#elif defined(NSIMD_NEON)
    #include <arm_neon.h>
#endif

// ============================================================
// Runtime SIMD width detection
// ============================================================
enum class SimdWidth : int { Scalar = 1, SSE2 = 4, AVX2 = 8, AVX512 = 16 };

/// <summary>
/// Detect SIMD width at runtime based on CPU features.
/// Called once at startup, result cached in g_simdWidth.
/// </summary>
inline SimdWidth DetectSimdWidth() {
    SimdWidth result = SimdWidth::Scalar;
#if defined(_MSC_VER) || defined(__GNUC__) || defined(__clang__)
    #if defined(_M_X64) || defined(__x86_64__) || defined(__i386__)
        bool sse2 = false, avx = false, fma = false, avx2 = false, avx512f = false;
    #if defined(_MSC_VER)
        int cpuInfo[4] = {0};
        __cpuid(cpuInfo, 1);
        sse2 = (cpuInfo[3] & (1 << 26)) != 0;
        avx  = (cpuInfo[2] & (1 << 28)) != 0;
        fma  = (cpuInfo[2] & (1 << 12)) != 0;

        int cpuInfo7[4] = {0};
        __cpuidex(cpuInfo7, 7, 0);
        avx2    = (cpuInfo7[1] & (1 << 5)) != 0;
        avx512f = (cpuInfo7[1] & (1 << 16)) != 0;
    #else
        // GCC/Clang：用 builtin 查询，免去内联汇编与 intrin.h 依赖
        __builtin_cpu_init();
        sse2    = __builtin_cpu_supports("sse2");
        avx     = __builtin_cpu_supports("avx");
        fma     = __builtin_cpu_supports("fma");
        avx2    = __builtin_cpu_supports("avx2");
        avx512f = __builtin_cpu_supports("avx512f");
    #endif

        if (avx512f) result = SimdWidth::AVX512;
        else if (avx && fma && avx2) result = SimdWidth::AVX2;
        else if (sse2) result = SimdWidth::SSE2;
        else result = SimdWidth::Scalar;
    #elif defined(__aarch64__) || defined(_M_ARM64)
        result = SimdWidth::SSE2;  // NEON is 128-bit, equivalent to SSE2 width
    #endif
#endif
    // Runtime width must never exceed the compile-time register width:
    // lanes beyond NSIMD_WIDTH read garbage (registers are sized at compile time).
    constexpr int maxWidth = NSIMD_WIDTH;
    if ((int)result > maxWidth)
        result = static_cast<SimdWidth>(maxWidth);
    return result;
}

/// <summary>Global SIMD width (detected once at startup).</summary>
inline SimdWidth g_simdWidth = DetectSimdWidth();

/// <summary>Integer SIMD width for generated code (runtime value).</summary>
inline int g_simdWidthInt = static_cast<int>(g_simdWidth);

/// <summary>
/// Get maximum SIMD width supported at compile time.
/// Used for type definitions and buffer sizing.
/// </summary>
constexpr int kMaxSimdWidth = NSIMD_WIDTH;

// ============================================================
// Type definitions
// ============================================================
#if defined(NSIMD_AVX512)
    typedef __m512   n_float;
    typedef __m512i  n_int;
    typedef __mmask16 n_mask;
    typedef __m512d  n_double;
#elif defined(NSIMD_AVX2)
    typedef __m256  n_float;
    typedef __m256i n_int;
    typedef __m256  n_mask;
    typedef __m256d n_double;
#elif defined(NSIMD_AVX)
    typedef __m256  n_float;
    typedef __m256i n_int;
    typedef __m256  n_mask;
    typedef __m256d n_double;
#elif defined(NSIMD_SSE4)
    typedef __m128  n_float;
    typedef __m128i n_int;
    typedef __m128  n_mask;
    typedef __m128d n_double;
#elif defined(NSIMD_NEON)
    typedef float32x4_t n_float;
    typedef int32x4_t   n_int;
    // n_mask is uint32x4_t on NEON (comparison/bitwise ops return this type)
    typedef uint32x4_t  n_mask;
    typedef float64x2_t  n_double;   // NEON 只在 aarch64 启用，double lane 恒为 float64x2_t
#else
    typedef float  n_float;
    typedef int    n_int;
    typedef bool   n_mask;
    typedef double n_double;
#endif

// ============================================================
// Load / Store (all unaligned)
// ============================================================
static inline n_float n_load_ps(const float* p) {
#if defined(NSIMD_AVX512)
    return _mm512_loadu_ps(p);
#elif defined(NSIMD_AVX2)
    return _mm256_loadu_ps(p);
#elif defined(NSIMD_AVX)
return _mm256_loadu_ps(p);
#elif defined(NSIMD_SSE4)
    return _mm_loadu_ps(p);
#elif defined(NSIMD_NEON)
    return vld1q_f32(p);
#else
    return *p;
#endif
}

static inline void n_store_ps(float* p, n_float v) {
#if defined(NSIMD_AVX512)
    _mm512_storeu_ps(p, v);
#elif defined(NSIMD_AVX2)
    _mm256_storeu_ps(p, v);
#elif defined(NSIMD_AVX)
_mm256_storeu_ps(p, v);
#elif defined(NSIMD_SSE4)
    _mm_storeu_ps(p, v);
#elif defined(NSIMD_NEON)
    vst1q_f32(p, v);
#else
    *p = v;
#endif
}

static inline n_int n_load_epi32(const int* p) {
#if defined(NSIMD_AVX512)
    return _mm512_loadu_si512((const __m512i*)p);
#elif defined(NSIMD_AVX2)
    return _mm256_loadu_si256((const __m256i*)p);
#elif defined(NSIMD_AVX)
    return _mm256_loadu_si256((const __m256i*)p);
#elif defined(NSIMD_SSE4)
    return _mm_loadu_si128((const __m128i*)p);
#elif defined(NSIMD_NEON)
    return vld1q_s32(p);
#else
    return *p;
#endif
}

static inline void n_store_epi32(int* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm512_storeu_si512((__m512i*)p, v);
#elif defined(NSIMD_AVX2)
    _mm256_storeu_si256((__m256i*)p, v);
#elif defined(NSIMD_AVX)
    _mm256_storeu_si256((__m256i*)p, v);
#elif defined(NSIMD_SSE4)
    _mm_storeu_si128((__m128i*)p, v);
#elif defined(NSIMD_NEON)
    vst1q_s32(p, v);
#else
    *p = v;
#endif
}

// ============================================================
// Narrow integer elements (u8/s8/u16/s16): widening load / truncating pack store
//   C# 的 (byte)(x) 是截断，这里取低 8/16 位，语义与 static_cast 一致。
//   AVX2 用转换指令，SSE4.1 用 4 lane 版；其余平台逐 lane 标量回退（正确但无加速）。
// ============================================================
static inline n_int n_load_widen_u8(const unsigned char* p) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtepu8_epi32(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtepu8_epi32(_mm_loadl_epi64((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    int word;
    std::memcpy(&word, p, sizeof(word));
    return _mm_cvtepu8_epi32(_mm_cvtsi32_si128(word));
#elif defined(NSIMD_NEON)
    // NSIMD_WIDTH==4：只读取 4 个字节再扩宽低 4 lane，不能用会读 8 字节的 vld1_u8。
    uint32_t word;
    std::memcpy(&word, p, sizeof(word));
    return vreinterpretq_s32_u32(
        vmovl_u16(vget_low_u16(vmovl_u8(vreinterpret_u8_u32(vdup_n_u32(word))))));
#else
    int tmp[NSIMD_WIDTH];
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (int)p[i];
    return n_load_epi32(tmp);
#endif
}

static inline n_int n_load_widen_s8(const signed char* p) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtepi8_epi32(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtepi8_epi32(_mm_loadl_epi64((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    int word;
    std::memcpy(&word, p, sizeof(word));
    return _mm_cvtepi8_epi32(_mm_cvtsi32_si128(word));
#elif defined(NSIMD_NEON)
    // 与无符号版本相同：4 lane 只消费 4 字节输入。
    uint32_t word;
    std::memcpy(&word, p, sizeof(word));
    return vmovl_s16(vget_low_s16(vmovl_s8(vreinterpret_s8_u32(vdup_n_u32(word)))));
#else
    int tmp[NSIMD_WIDTH];
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (int)p[i];
    return n_load_epi32(tmp);
#endif
}

static inline n_int n_load_widen_u16(const unsigned short* p) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtepu16_epi32(_mm256_loadu_si256((const __m256i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtepu16_epi32(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    alignas(16) uint8_t bytes[8];
    std::memcpy(bytes, p, sizeof(bytes));
    return _mm_cvtepu16_epi32(_mm_loadl_epi64((const __m128i*)bytes));
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_u32(vmovl_u16(vld1_u16(p)));
#else
    int tmp[NSIMD_WIDTH];
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (int)p[i];
    return n_load_epi32(tmp);
#endif
}

static inline n_int n_load_widen_s16(const short* p) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtepi16_epi32(_mm256_loadu_si256((const __m256i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtepi16_epi32(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    alignas(16) uint8_t bytes[8];
    std::memcpy(bytes, p, sizeof(bytes));
    return _mm_cvtepi16_epi32(_mm_loadl_epi64((const __m128i*)bytes));
#elif defined(NSIMD_NEON)
    return vmovl_s16(vld1_s16(p));
#else
    int tmp[NSIMD_WIDTH];
    for (int i = 0; i < NSIMD_WIDTH; i++) tmp[i] = (int)p[i];
    return n_load_epi32(tmp);
#endif
}

static inline void n_store_pack_u8(unsigned char* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm_storeu_si128((__m128i*)p, _mm512_cvtepi32_epi8(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128i lo = _mm_and_si128(_mm256_castsi256_si128(v), _mm_set1_epi32(0xFF));
    __m128i hi = _mm_and_si128(_mm256_extracti128_si256(v, 1), _mm_set1_epi32(0xFF));
    __m128i w = _mm_packus_epi32(lo, hi);
    _mm_storel_epi64((__m128i*)p, _mm_packus_epi16(w, w));
#elif defined(NSIMD_SSE4)
    __m128i lo = _mm_and_si128(v, _mm_set1_epi32(0xFF));
    __m128i w = _mm_packus_epi32(lo, _mm_setzero_si128());
    int word = _mm_cvtsi128_si32(_mm_packus_epi16(w, w));
    std::memcpy(p, &word, sizeof(word));
#elif defined(NSIMD_NEON)
    int16x4_t w = vmovn_s32(v);
    int8x8_t b = vmovn_s16(vcombine_s16(w, w));
    vst1_lane_u32((uint32_t*)p, vreinterpret_u32_s8(b), 0);
#else
    int tmp[NSIMD_WIDTH];
    n_store_epi32(tmp, v);
    for (int i = 0; i < NSIMD_WIDTH; i++) p[i] = (unsigned char)tmp[i];
#endif
}

static inline void n_store_pack_s8(signed char* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm_storeu_si128((__m128i*)p, _mm512_cvtepi32_epi8(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128i lo = _mm_and_si128(_mm256_castsi256_si128(v), _mm_set1_epi32(0xFF));
    __m128i hi = _mm_and_si128(_mm256_extracti128_si256(v, 1), _mm_set1_epi32(0xFF));
    __m128i w = _mm_packus_epi32(lo, hi);
    _mm_storel_epi64((__m128i*)p, _mm_packus_epi16(w, w));
#elif defined(NSIMD_SSE4)
    __m128i lo = _mm_and_si128(v, _mm_set1_epi32(0xFF));
    __m128i w = _mm_packus_epi32(lo, _mm_setzero_si128());
    int word = _mm_cvtsi128_si32(_mm_packus_epi16(w, w));
    std::memcpy(p, &word, sizeof(word));
#elif defined(NSIMD_NEON)
    int16x4_t w = vmovn_s32(v);
    int8x8_t b = vmovn_s16(vcombine_s16(w, w));
    vst1_lane_u32((uint32_t*)p, vreinterpret_u32_s8(b), 0);
#else
    int tmp[NSIMD_WIDTH];
    n_store_epi32(tmp, v);
    for (int i = 0; i < NSIMD_WIDTH; i++) p[i] = (signed char)tmp[i];
#endif
}

static inline void n_store_pack_u16(unsigned short* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm256_storeu_si256((__m256i*)p, _mm512_cvtepi32_epi16(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128i lo = _mm_and_si128(_mm256_castsi256_si128(v), _mm_set1_epi32(0xFFFF));
    __m128i hi = _mm_and_si128(_mm256_extracti128_si256(v, 1), _mm_set1_epi32(0xFFFF));
    _mm_storeu_si128((__m128i*)p, _mm_packus_epi32(lo, hi));
#elif defined(NSIMD_SSE4)
    __m128i lo = _mm_and_si128(v, _mm_set1_epi32(0xFFFF));
    __m128i packed = _mm_packus_epi32(lo, _mm_setzero_si128());
    uint64_t word = (uint32_t)_mm_cvtsi128_si32(packed)
        | ((uint64_t)(uint32_t)_mm_extract_epi32(packed, 1) << 32);
    std::memcpy(p, &word, sizeof(word));
#elif defined(NSIMD_NEON)
    vst1_s64((int64_t*)p, vreinterpret_s64_s16(vmovn_s32(v)));
#else
    int tmp[NSIMD_WIDTH];
    n_store_epi32(tmp, v);
    for (int i = 0; i < NSIMD_WIDTH; i++) p[i] = (unsigned short)tmp[i];
#endif
}

static inline void n_store_pack_s16(short* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm256_storeu_si256((__m256i*)p, _mm512_cvtepi32_epi16(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128i lo = _mm_and_si128(_mm256_castsi256_si128(v), _mm_set1_epi32(0xFFFF));
    __m128i hi = _mm_and_si128(_mm256_extracti128_si256(v, 1), _mm_set1_epi32(0xFFFF));
    _mm_storeu_si128((__m128i*)p, _mm_packus_epi32(lo, hi));
#elif defined(NSIMD_SSE4)
    __m128i lo = _mm_and_si128(v, _mm_set1_epi32(0xFFFF));
    __m128i packed = _mm_packus_epi32(lo, _mm_setzero_si128());
    uint64_t word = (uint32_t)_mm_cvtsi128_si32(packed)
        | ((uint64_t)(uint32_t)_mm_extract_epi32(packed, 1) << 32);
    std::memcpy(p, &word, sizeof(word));
#elif defined(NSIMD_NEON)
    vst1_s64((int64_t*)p, vreinterpret_s64_s16(vmovn_s32(v)));
#else
    int tmp[NSIMD_WIDTH];
    n_store_epi32(tmp, v);
    for (int i = 0; i < NSIMD_WIDTH; i++) p[i] = (short)tmp[i];
#endif
}

// ============================================================
// 打包窄元素运算：8 个 8 位 / 8 个 16 位元素放在一条寄存器的低位，按元素宽度运算。
//   只用于"连续 + 无掩码 + 均匀标量"的复合赋值（+= -= &= |= ^=），避免扩宽-打包往返。
// ============================================================
static inline n_int n_set1_p8(int x) {
#if defined(NSIMD_AVX512)
    return _mm512_set1_epi8((char)x);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_set1_epi8((char)x);
#elif defined(NSIMD_SSE4)
    return _mm_set1_epi8((char)x);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vdupq_n_s8((int8_t)x));
#else
    return x & 0xFF;
#endif
}

static inline n_int n_load_p8(const void* p) {
#if defined(NSIMD_AVX512)
    return _mm512_zextsi128_si512(_mm_loadl_epi64((const __m128i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_zextsi128_si256(_mm_loadl_epi64((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    return _mm_loadl_epi64((const __m128i*)p);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vcombine_s8(vld1_s8((const int8_t*)p), vdup_n_s8(0)));
#else
    const unsigned char* b = (const unsigned char*)p;
    int r = 0;
    for (int i = 0; i < 8; i++) r |= b[i] << (i * 8);
    return r;
#endif
}

static inline void n_store_p8(void* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm_storel_epi64((__m128i*)p, _mm512_castsi512_si128(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    _mm_storel_epi64((__m128i*)p, _mm256_castsi256_si128(v));
#elif defined(NSIMD_SSE4)
    _mm_storel_epi64((__m128i*)p, v);
#elif defined(NSIMD_NEON)
    vst1_s8((int8_t*)p, vget_low_s8(vreinterpretq_s8_s32(v)));
#else
    unsigned char* b = (unsigned char*)p;
    for (int i = 0; i < 8; i++) b[i] = (unsigned char)((v >> (i * 8)) & 0xFF);
#endif
}

static inline n_int n_add_p8(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_add_epi8(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_add_epi8(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_add_epi8(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vaddq_s8(vreinterpretq_s8_s32(a), vreinterpretq_s8_s32(b)));
#else
    unsigned long long r = 0, x = (unsigned long long)(unsigned int)a, y = (unsigned long long)(unsigned int)b;
    for (int i = 0; i < 8; i++) r |= (((x >> (i * 8)) + (y >> (i * 8))) & 0xFF) << (i * 8);
    return (int)(unsigned int)r;
#endif
}

static inline n_int n_sub_p8(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_sub_epi8(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_sub_epi8(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_sub_epi8(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vsubq_s8(vreinterpretq_s8_s32(a), vreinterpretq_s8_s32(b)));
#else
    unsigned long long r = 0, x = (unsigned long long)(unsigned int)a, y = (unsigned long long)(unsigned int)b;
    for (int i = 0; i < 8; i++) r |= (((x >> (i * 8)) - (y >> (i * 8))) & 0xFF) << (i * 8);
    return (int)(unsigned int)r;
#endif
}

static inline n_int n_and_p8(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_and_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_and_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_and_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vandq_s8(vreinterpretq_s8_s32(a), vreinterpretq_s8_s32(b)));
#else
    return a & b;
#endif
}

static inline n_int n_or_p8(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_or_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_or_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_or_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(vorrq_s8(vreinterpretq_s8_s32(a), vreinterpretq_s8_s32(b)));
#else
    return a | b;
#endif
}

static inline n_int n_xor_p8(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_xor_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_xor_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_xor_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s8(veorq_s8(vreinterpretq_s8_s32(a), vreinterpretq_s8_s32(b)));
#else
    return a ^ b;
#endif
}

static inline n_int n_set1_p16(int x) {
#if defined(NSIMD_AVX512)
    return _mm512_set1_epi16((short)x);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_set1_epi16((short)x);
#elif defined(NSIMD_SSE4)
    return _mm_set1_epi16((short)x);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vdupq_n_s16((int16_t)x));
#else
    return x & 0xFFFF;
#endif
}

static inline n_int n_load_p16(const void* p) {
#if defined(NSIMD_AVX512)
    return _mm512_zextsi128_si512(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_zextsi128_si256(_mm_loadu_si128((const __m128i*)p));
#elif defined(NSIMD_SSE4)
    return _mm_loadu_si128((const __m128i*)p);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vld1q_s16((const int16_t*)p));
#else
    const unsigned short* w = (const unsigned short*)p;
    unsigned long long r = 0;
    for (int i = 0; i < 8; i++) r |= (unsigned long long)w[i] << (i * 16);
    return (int)(unsigned int)r;
#endif
}

static inline void n_store_p16(void* p, n_int v) {
#if defined(NSIMD_AVX512)
    _mm_storeu_si128((__m128i*)p, _mm512_castsi512_si128(v));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    _mm_storeu_si128((__m128i*)p, _mm256_castsi256_si128(v));
#elif defined(NSIMD_SSE4)
    _mm_storeu_si128((__m128i*)p, v);
#elif defined(NSIMD_NEON)
    vst1q_s16((int16_t*)p, vreinterpretq_s16_s32(v));
#else
    unsigned short* w = (unsigned short*)p;
    for (int i = 0; i < 8; i++) w[i] = (unsigned short)((v >> (i * 16)) & 0xFFFF);
#endif
}

static inline n_int n_add_p16(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_add_epi16(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_add_epi16(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_add_epi16(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vaddq_s16(vreinterpretq_s16_s32(a), vreinterpretq_s16_s32(b)));
#else
    return a + b;
#endif
}

static inline n_int n_sub_p16(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_sub_epi16(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_sub_epi16(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_sub_epi16(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vsubq_s16(vreinterpretq_s16_s32(a), vreinterpretq_s16_s32(b)));
#else
    return a - b;
#endif
}

static inline n_int n_and_p16(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_and_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_and_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_and_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vandq_s16(vreinterpretq_s16_s32(a), vreinterpretq_s16_s32(b)));
#else
    return a & b;
#endif
}

static inline n_int n_or_p16(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_or_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_or_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_or_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(vorrq_s16(vreinterpretq_s16_s32(a), vreinterpretq_s16_s32(b)));
#else
    return a | b;
#endif
}

static inline n_int n_xor_p16(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_xor_si512(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_xor_si256(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_xor_si128(a, b);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_s16(veorq_s16(vreinterpretq_s16_s32(a), vreinterpretq_s16_s32(b)));
#else
    return a ^ b;
#endif
}

// ============================================================
// Broadcast (scalar -> vector)
// ============================================================
static inline n_float n_set1_ps(float s) {
#if defined(NSIMD_AVX512)
    return _mm512_set1_ps(s);
#elif defined(NSIMD_AVX2)
    return _mm256_set1_ps(s);
#elif defined(NSIMD_AVX)
    return _mm256_set1_ps(s);
#elif defined(NSIMD_SSE4)
    return _mm_set1_ps(s);
#elif defined(NSIMD_NEON)
    return vdupq_n_f32(s);
#else
    return s;
#endif
}

static inline n_int n_set1_epi32(int s) {
#if defined(NSIMD_AVX512)
    return _mm512_set1_epi32(s);
#elif defined(NSIMD_AVX2)
    return _mm256_set1_epi32(s);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_set1_epi32(s);
    return _mm256_set_m128i(lo, lo);
#elif defined(NSIMD_SSE4)
    return _mm_set1_epi32(s);
#elif defined(NSIMD_NEON)
    return vdupq_n_s32(s);
#else
    return s;
#endif
}

static inline n_int n_set_epi32(int i7, int i6, int i5, int i4,
                                int i3, int i2, int i1, int i0) {
#if defined(NSIMD_AVX512)
    return _mm512_set_epi32(i7, i6, i5, i4, i3, i2, i1, i0, 0, 0, 0, 0, 0, 0, 0, 0);
#elif defined(NSIMD_AVX2)
    return _mm256_set_epi32(i7, i6, i5, i4, i3, i2, i1, i0);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_set_epi32(i3, i2, i1, i0);
    __m128i hi = _mm_set_epi32(i7, i6, i5, i4);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4) || defined(NSIMD_NEON)
    (void)i7; (void)i6; (void)i5; (void)i4;
#if defined(NSIMD_SSE4)
    return _mm_set_epi32(i3, i2, i1, i0);
#else
    int32_t data[4] = { i0, i1, i2, i3 };
    return vld1q_s32(data);
#endif
#else
    (void)i7; (void)i6; (void)i5; (void)i4;
    (void)i3; (void)i2;
    return i1 ? i0 : i0;
#endif
}

// ============================================================
// Arithmetic
// ============================================================
static inline n_float n_add_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_add_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_add_ps(a, b);
#elif defined(NSIMD_AVX)
return _mm256_add_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_add_ps(a, b);
#elif defined(NSIMD_NEON)
    return vaddq_f32(a, b);
#else
    return a + b;
#endif
}

static inline n_float n_sub_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_sub_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_sub_ps(a, b);
#elif defined(NSIMD_AVX)
return _mm256_sub_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_sub_ps(a, b);
#elif defined(NSIMD_NEON)
    return vsubq_f32(a, b);
#else
    return a - b;
#endif
}


static inline n_float n_div_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_div_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_div_ps(a, b);
#elif defined(NSIMD_AVX)
    return _mm256_div_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_div_ps(a, b);
#elif defined(NSIMD_NEON)
    return vdivq_f32(a, b);
#else
    return a / b;
#endif
}
static inline n_float n_mul_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_mul_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_mul_ps(a, b);
#elif defined(NSIMD_AVX)
return _mm256_mul_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_mul_ps(a, b);
#elif defined(NSIMD_NEON)
    return vmulq_f32(a, b);
#else
    return a * b;
#endif
}

static inline n_float n_fmadd_ps(n_float a, n_float b, n_float c) {
#if defined(NSIMD_AVX512)
    return _mm512_fmadd_ps(a, b, c);
#elif defined(NSIMD_AVX2)
    return _mm256_fmadd_ps(a, b, c);
#elif defined(NSIMD_AVX) && defined(__FMA__)
    return _mm256_fmadd_ps(a, b, c);
#elif defined(NSIMD_SSE4) && defined(__FMA__)
    return _mm_fmadd_ps(a, b, c);
#elif defined(NSIMD_SSE4)
    return _mm_add_ps(_mm_mul_ps(a, b), c);
#elif defined(NSIMD_NEON)
    return vfmaq_f32(c, a, b);
#else
    return n_add_ps(n_mul_ps(a, b), c);
#endif
}

static inline n_int n_add_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_add_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_add_epi32(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_add_epi32(lo_a, lo_b);
    __m128i hi = _mm_add_epi32(hi_a, hi_b);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_add_epi32(a, b);
#elif defined(NSIMD_NEON)
    return vaddq_s32(a, b);
#else
    return a + b;
#endif
}

static inline n_int n_sub_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_sub_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_sub_epi32(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_sub_epi32(lo_a, lo_b);
    __m128i hi = _mm_sub_epi32(hi_a, hi_b);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_sub_epi32(a, b);
#elif defined(NSIMD_NEON)
    return vsubq_s32(a, b);
#else
    return a - b;
#endif
}

// Full-Width SIMD: xor int (AutoSIMD bitwise XOR)
static inline n_int n_xor_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_xor_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_xor_si256(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_xor_si128(_mm256_castsi256_si128(a), _mm256_castsi256_si128(b));
    __m128i hi = _mm_xor_si128(_mm256_extractf128_si256(a, 1), _mm256_extractf128_si256(b, 1));
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_xor_si128(a, b);
#elif defined(NSIMD_NEON)
    return veorq_s32(a, b);
#else
    return a ^ b;
#endif
}

// Full-Width SIMD: and int (AutoSIMD bitwise AND)
static inline n_int n_and_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_and_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_and_si256(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_and_si128(_mm256_castsi256_si128(a), _mm256_castsi256_si128(b));
    __m128i hi = _mm_and_si128(_mm256_extractf128_si256(a, 1), _mm256_extractf128_si256(b, 1));
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_and_si128(a, b);
#elif defined(NSIMD_NEON)
    return vandq_s32(a, b);
#else
    return a & b;
#endif
}

// Full-Width SIMD: or int (AutoSIMD bitwise OR)
static inline n_int n_or_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_or_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_or_si256(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_or_si128(_mm256_castsi256_si128(a), _mm256_castsi256_si128(b));
    __m128i hi = _mm_or_si128(_mm256_extractf128_si256(a, 1), _mm256_extractf128_si256(b, 1));
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_or_si128(a, b);
#elif defined(NSIMD_NEON)
    return vorrq_s32(a, b);
#else
    return a | b;
#endif
}

// Full-Width SIMD: shift right logical int by immediate
static inline n_int n_srli_epi32(n_int a, int shift) {
    shift &= 31;   // C# 对 int 移位按低 5 位取模
#if defined(NSIMD_AVX512)
    return _mm512_srli_epi32(a, shift);
#elif defined(NSIMD_AVX2)
    return _mm256_srli_epi32(a, shift);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_srli_epi32(_mm256_castsi256_si128(a), shift);
    __m128i hi = _mm_srli_epi32(_mm256_extractf128_si256(a, 1), shift);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_srli_epi32(a, shift);
#elif defined(NSIMD_NEON)
    return vreinterpretq_s32_u32(vshlq_u32(vreinterpretq_u32_s32(a), vdupq_n_s32(-int(std::min(unsigned(shift), 32u)))));
#else
    int la[NSIMD_WIDTH]; n_store_epi32(la, a);
    for (int i = 0; i < NSIMD_WIDTH; i++) la[i] = (unsigned)la[i] >> shift;
    return n_load_epi32(la);
#endif
}

// Full-Width SIMD: arithmetic shift right int by immediate (C# `>>` on signed int).
//   The old code only had the LOGICAL shift (n_srli_epi32), so `x >> 1` on a negative
//   int produced (unsigned)x >> 1 — the top bit was zero-filled instead of sign-extended
//   (verified: EC3 x>>1 on INT_MIN-adjacent values, sign-bit flip 0x80682567 vs 0x682567).
static inline n_int n_srai_epi32(n_int a, int shift) {
    shift &= 31;
#if defined(NSIMD_AVX512)
    return _mm512_srai_epi32(a, shift);
#elif defined(NSIMD_AVX2)
    return _mm256_srai_epi32(a, shift);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_srai_epi32(_mm256_castsi256_si128(a), shift);
    __m128i hi = _mm_srai_epi32(_mm256_extractf128_si256(a, 1), shift);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_srai_epi32(a, shift);
#elif defined(NSIMD_NEON)
    return vshlq_s32(a, vdupq_n_s32(-int(std::min(unsigned(shift), 32u))));
#else
    int la[NSIMD_WIDTH]; n_store_epi32(la, a);
    for (int i = 0; i < NSIMD_WIDTH; i++) la[i] = la[i] >> shift;
    return n_load_epi32(la);
#endif
}

// Full-Width SIMD: shift left int by immediate
static inline n_int n_slli_epi32(n_int a, int shift) {
    shift &= 31;
#if defined(NSIMD_AVX512)
    return _mm512_slli_epi32(a, shift);
#elif defined(NSIMD_AVX2)
    return _mm256_slli_epi32(a, shift);
#elif defined(NSIMD_AVX)
    __m128i lo = _mm_slli_epi32(_mm256_castsi256_si128(a), shift);
    __m128i hi = _mm_slli_epi32(_mm256_extractf128_si256(a, 1), shift);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_slli_epi32(a, shift);
#elif defined(NSIMD_NEON)
    return vshlq_s32(a, vdupq_n_s32(int(std::min(unsigned(shift), 32u))));
#else
    int la[NSIMD_WIDTH]; n_store_epi32(la, a);
    for (int i = 0; i < NSIMD_WIDTH; i++) la[i] = (int)((unsigned)la[i] << shift);
    return n_load_epi32(la);
#endif
}

static inline n_int n_mullo_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_mullo_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_mullo_epi32(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_mullo_epi32(lo_a, lo_b);
    __m128i hi = _mm_mullo_epi32(hi_a, hi_b);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_mullo_epi32(a, b);
#elif defined(NSIMD_NEON)
    return vmulq_s32(a, b);
#else
    return a * b;
#endif
}

/// <summary>
/// Unsigned 32-bit multiply: result = a * b (unsigned)
/// Returns low 32 bits of unsigned 64-bit product.
/// </summary>
static inline n_int n_mullo_epu32(n_int a, n_int b) {
    // Scalar unsigned multiply per lane (correct on all widths; can be
    // vectorized later). NSIMD_WIDTH adapts to the compile-time width.
    int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
    n_store_epi32(la, a);
    n_store_epi32(lb, b);
    for (int i = 0; i < NSIMD_WIDTH; i++)
        lr[i] = (int)((unsigned int)la[i] * (unsigned int)lb[i]);
    return n_load_epi32(lr);
}

// ============================================================
// Min / Max
// ============================================================
static inline n_float n_min_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_min_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_min_ps(a, b);
#elif defined(NSIMD_AVX)
return _mm256_min_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_min_ps(a, b);
#elif defined(NSIMD_NEON)
    return vminq_f32(a, b);
#else
    return (a < b) ? a : b;
#endif
}

static inline n_float n_max_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_max_ps(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_max_ps(a, b);
#elif defined(NSIMD_AVX)
return _mm256_max_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_max_ps(a, b);
#elif defined(NSIMD_NEON)
    return vmaxq_f32(a, b);
#else
    return (a > b) ? a : b;
#endif
}

// ============================================================
// Absolute value & negation (cross-platform)
// ============================================================
static inline n_float n_fabs_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_andnot_ps(_mm512_set1_ps(-0.0f), a);
#elif defined(NSIMD_AVX2)
    return _mm256_and_ps(a, _mm256_castsi256_ps(_mm256_set1_epi32(0x7fffffff)));
#elif defined(NSIMD_AVX)
    return _mm256_and_ps(a, _mm256_castsi256_ps(_mm256_set1_epi32(0x7fffffff)));
#elif defined(NSIMD_SSE4)
    return _mm_and_ps(a, _mm_castsi128_ps(_mm_set1_epi32(0x7fffffff)));
#elif defined(NSIMD_NEON)
    return vabsq_f32(a);
#else
    return fabsf(a);
#endif
}

static inline n_float n_neg_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_xor_ps(a, _mm512_set1_ps(-0.0f));
#elif defined(NSIMD_AVX2)
    return _mm256_xor_ps(a, _mm256_castsi256_ps(_mm256_set1_epi32(0x80000000)));
#elif defined(NSIMD_AVX)
    return _mm256_xor_ps(a, _mm256_castsi256_ps(_mm256_set1_epi32(0x80000000)));
#elif defined(NSIMD_SSE4)
    return _mm_xor_ps(a, _mm_castsi128_ps(_mm_set1_epi32(0x80000000)));
#elif defined(NSIMD_NEON)
    return vnegq_f32(a);
#else
    return -a;
#endif
}

// ============================================================
// Comparison -> mask
// ============================================================
static inline n_mask n_cmp_lt_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_LT_OS);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_LT_OS);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_LT_OS);
#elif defined(NSIMD_SSE4)
    return _mm_cmplt_ps(a, b);
#elif defined(NSIMD_NEON)
    return vcltq_f32(a, b);
#else
    return a < b;
#endif
}

static inline n_mask n_cmp_gt_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_GT_OS);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_GT_OS);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_GT_OS);
#elif defined(NSIMD_SSE4)
    return _mm_cmpgt_ps(a, b);
#elif defined(NSIMD_NEON)
    return vcgtq_f32(a, b);
#else
    return a > b;
#endif
}

// Float a == b
static inline n_mask n_cmp_eq_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_EQ_OS);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_EQ_OS);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_EQ_OS);
#elif defined(NSIMD_SSE4)
    return _mm_cmpeq_ps(a, b);
#elif defined(NSIMD_NEON)
    return vceqq_f32(a, b);
#else
    return a == b;
#endif
}

// 比较运算与 NaN 判定在不同原生宽度下保持相同语义。
static inline n_mask n_is_nan_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, a, _CMP_UNORD_Q);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, a, _CMP_UNORD_Q);
#elif defined(NSIMD_SSE4)
    return _mm_cmpunord_ps(a, a);
#elif defined(NSIMD_NEON)
    return vmvnq_u32(vceqq_f32(a, a));
#else
    return a != a;
#endif
}
static inline n_mask n_cmp_ne_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_NEQ_UQ);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_NEQ_UQ);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_NEQ_UQ);
#elif defined(NSIMD_SSE4)
    return _mm_cmpneq_ps(a, b);
#elif defined(NSIMD_NEON)
    // NEON vcneq requires aarch64; use ~vceqq for aarch32 compatibility
    return vmvnq_u32(vceqq_f32(a, b));
#else
    return a != b;
#endif
}

// Float a >= b
static inline n_mask n_cmp_ge_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_GE_OS);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_GE_OS);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_GE_OS);
#elif defined(NSIMD_SSE4)
    return _mm_cmpge_ps(a, b);
#elif defined(NSIMD_NEON)
    return vcgeq_f32(a, b);
#else
    return a >= b;
#endif
}

// Float a <= b
static inline n_mask n_cmp_le_ps(n_float a, n_float b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_ps_mask(a, b, _CMP_LE_OS);
#elif defined(NSIMD_AVX2)
    return _mm256_cmp_ps(a, b, _CMP_LE_OS);
#elif defined(NSIMD_AVX)
    return _mm256_cmp_ps(a, b, _CMP_LE_OS);
#elif defined(NSIMD_SSE4)
    return _mm_cmple_ps(a, b);
#elif defined(NSIMD_NEON)
    return vcleq_f32(a, b);
#else
    return a <= b;
#endif
}

// ============================================================
// Mask inversion + logic
// ============================================================
static inline n_mask n_not_mask(n_mask m) {
#if defined(NSIMD_AVX512)
    return (n_mask)((~m) & 0xFFFF);
#elif defined(NSIMD_AVX2)
    return _mm256_xor_ps(m, _mm256_castsi256_ps(_mm256_set1_epi32(-1)));
#elif defined(NSIMD_AVX)
    __m128i all_ones = _mm_set1_epi32(-1);
    return _mm256_xor_ps(m, _mm256_castsi256_ps(_mm256_set_m128i(all_ones, all_ones)));
#elif defined(NSIMD_SSE4)
    return _mm_xor_ps(m, _mm_castsi128_ps(_mm_set1_epi32(-1)));
#elif defined(NSIMD_NEON)
    return vmvnq_u32(m);
#else
    return !m;
#endif
}

// ============================================================
// Blend: mask ? b : a (cross-platform)
// ============================================================
static inline n_float n_blendv_ps(n_float a, n_float b, n_mask mask) {
#if defined(NSIMD_AVX512)
    return _mm512_mask_blend_ps(mask, a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_blendv_ps(a, b, mask);
#elif defined(NSIMD_SSE4)
    // MSVC 的 /arch:SSE2 里没有 _mm_blendv_ps，用位运算（SSE2 足够）
    return _mm_or_ps(_mm_and_ps(mask, b), _mm_andnot_ps(mask, a));
#elif defined(NSIMD_NEON)
    return vbslq_f32(mask, b, a);
#else
    return (mask != 0) ? b : a;
#endif
}

// ============================================================
// Integer comparison -> mask (for Full-Width SIMD control flow)
// ============================================================

// Signed int a < b
static inline n_mask n_cmp_lt_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_epi32_mask(a, b, _MM_CMPINT_LT);
#elif defined(NSIMD_AVX2)
    return _mm256_castsi256_ps(_mm256_cmpgt_epi32(b, a));  // a < b  →  b > a
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_cmpgt_epi32(lo_b, lo_a);
    __m128i hi = _mm_cmpgt_epi32(hi_b, hi_a);
    return _mm256_castsi256_ps(_mm256_set_m128i(hi, lo));
#elif defined(NSIMD_SSE4)
    return _mm_castsi128_ps(_mm_cmpgt_epi32(b, a));
#elif defined(NSIMD_NEON)
    return vcltq_s32(a, b);
#else
    return a < b;
#endif
}

// Signed int a > b
static inline n_mask n_cmp_gt_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_epi32_mask(a, b, _MM_CMPINT_GT);
#elif defined(NSIMD_AVX2)
    return _mm256_castsi256_ps(_mm256_cmpgt_epi32(a, b));
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_cmpgt_epi32(lo_a, lo_b);
    __m128i hi = _mm_cmpgt_epi32(hi_a, hi_b);
    return _mm256_castsi256_ps(_mm256_set_m128i(hi, lo));
#elif defined(NSIMD_SSE4)
    return _mm_castsi128_ps(_mm_cmpgt_epi32(a, b));
#elif defined(NSIMD_NEON)
    return vcgtq_s32(a, b);
#else
    return a > b;
#endif
}

// Unsigned int a < b
static inline n_mask n_cmp_ult_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_epu32_mask(a, b, _MM_CMPINT_LT);
#elif defined(NSIMD_AVX2)
    n_int sign = _mm256_set1_epi32(0x80000000);
    return _mm256_castsi256_ps(_mm256_cmpgt_epi32(_mm256_xor_si256(b, sign), _mm256_xor_si256(a, sign)));
#elif defined(NSIMD_AVX)
    n_int sign = _mm256_set1_epi32(0x80000000);
    // Use _mm256_xor_ps (AVX) instead of _mm256_xor_si256 (AVX2)
    n_int bx = _mm256_castps_si256(_mm256_xor_ps(_mm256_castsi256_ps(b), _mm256_castsi256_ps(sign)));
    n_int ax = _mm256_castps_si256(_mm256_xor_ps(_mm256_castsi256_ps(a), _mm256_castsi256_ps(sign)));
    __m128i lo_b = _mm256_castsi256_si128(bx);
    __m128i lo_a = _mm256_castsi256_si128(ax);
    __m128i hi_b = _mm256_extractf128_si256(bx, 1);
    __m128i hi_a = _mm256_extractf128_si256(ax, 1);
    __m128i lo = _mm_cmpgt_epi32(lo_b, lo_a);
    __m128i hi = _mm_cmpgt_epi32(hi_b, hi_a);
    return _mm256_castsi256_ps(_mm256_set_m128i(hi, lo));
#elif defined(NSIMD_SSE4)
    n_int sign = _mm_set1_epi32(0x80000000);
    return _mm_castsi128_ps(_mm_cmpgt_epi32(_mm_xor_si128(b, sign), _mm_xor_si128(a, sign)));
#elif defined(NSIMD_NEON)
    return vcltq_u32(vreinterpretq_u32_s32(a), vreinterpretq_u32_s32(b));
#else
    return (unsigned int)a < (unsigned int)b;
#endif
}

// Unsigned int a > b, a <= b, a >= b
static inline n_mask n_cmp_ugt_epi32(n_int a, n_int b) {
    return n_cmp_ult_epi32(b, a);
}
static inline n_mask n_cmp_ule_epi32(n_int a, n_int b) {
    return n_not_mask(n_cmp_ugt_epi32(a, b));
}
static inline n_mask n_cmp_uge_epi32(n_int a, n_int b) {
    return n_not_mask(n_cmp_ult_epi32(a, b));
}

// Signed int a == b
static inline n_mask n_cmp_eq_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_epi32_mask(a, b, _MM_CMPINT_EQ);
#elif defined(NSIMD_AVX2)
    return _mm256_castsi256_ps(_mm256_cmpeq_epi32(a, b));
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_cmpeq_epi32(lo_a, lo_b);
    __m128i hi = _mm_cmpeq_epi32(hi_a, hi_b);
    return _mm256_castsi256_ps(_mm256_set_m128i(hi, lo));
#elif defined(NSIMD_SSE4)
    return _mm_castsi128_ps(_mm_cmpeq_epi32(a, b));
#elif defined(NSIMD_NEON)
    return vceqq_s32(a, b);
#else
    return a == b;
#endif
}

// Signed int a != b
static inline n_mask n_cmp_ne_epi32(n_int a, n_int b) {
    return n_not_mask(n_cmp_eq_epi32(a, b));
}

// Signed int a >= b
static inline n_mask n_cmp_ge_epi32(n_int a, n_int b) {
    return n_not_mask(n_cmp_lt_epi32(a, b));
}

// Signed int a <= b
static inline n_mask n_cmp_le_epi32(n_int a, n_int b) {
    return n_not_mask(n_cmp_gt_epi32(a, b));
}

// ============================================================
// Integer min / max
// ============================================================
static inline n_int n_min_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_min_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_min_epi32(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_min_epi32(lo_a, lo_b);
    __m128i hi = _mm_min_epi32(hi_a, hi_b);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_min_epi32(a, b);
#elif defined(NSIMD_NEON)
    return vminq_s32(a, b);
#else
    return (a < b) ? a : b;
#endif
}

static inline n_int n_max_epi32(n_int a, n_int b) {
#if defined(NSIMD_AVX512)
    return _mm512_max_epi32(a, b);
#elif defined(NSIMD_AVX2)
    return _mm256_max_epi32(a, b);
#elif defined(NSIMD_AVX)
    __m128i lo_a = _mm256_castsi256_si128(a);
    __m128i lo_b = _mm256_castsi256_si128(b);
    __m128i hi_a = _mm256_extractf128_si256(a, 1);
    __m128i hi_b = _mm256_extractf128_si256(b, 1);
    __m128i lo = _mm_max_epi32(lo_a, lo_b);
    __m128i hi = _mm_max_epi32(hi_a, hi_b);
    return _mm256_set_m128i(hi, lo);
#elif defined(NSIMD_SSE4)
    return _mm_max_epi32(a, b);
#elif defined(NSIMD_NEON)
    return vmaxq_s32(a, b);
#else
    return (a > b) ? a : b;
#endif
}

// ============================================================
// Float floor (Full-Width SIMD cell computation)
// ============================================================
static inline n_float n_floor_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_floor_ps(a);
#elif defined(NSIMD_AVX2)
    return _mm256_floor_ps(a);
#elif defined(NSIMD_AVX)
    return _mm256_floor_ps(a);
#elif defined(NSIMD_SSE4)
    return _mm_floor_ps(a);
#elif defined(NSIMD_NEON)
    return vrndmq_f32(a);
#else
    return floorf(a);
#endif
}

// ============================================================
// Float sqrt (macro — zero function call boundary)
// ============================================================
#if defined(NSIMD_AVX512)
    #define n_sqrt_ps(a) _mm512_sqrt_ps(a)
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    #define n_sqrt_ps(a) _mm256_sqrt_ps(a)
#elif defined(NSIMD_SSE4)
    #define n_sqrt_ps(a) _mm_sqrt_ps(a)
#elif defined(NSIMD_NEON)
    #define n_sqrt_ps(a) vsqrtq_f32(a)
#else
    #define n_sqrt_ps(a) sqrtf(a)
#endif

// ============================================================
// Float ceil / round / trunc (lightweight, native instructions)
// ============================================================

static inline n_float n_ceil_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_ceil_ps(a);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_ceil_ps(a);
#elif defined(NSIMD_SSE4)
    return _mm_ceil_ps(a);
#elif defined(NSIMD_NEON)
    // vrndpq_f32 = round toward +inf (ceil), available on AArch32/AArch64
    return vrndpq_f32(a);
#else
    return ceilf(a);
#endif
}

static inline n_float n_round_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_roundscale_ps(a, _MM_FROUND_TO_NEAREST_INT | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_round_ps(a, _MM_FROUND_TO_NEAREST_INT | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_SSE4)
    return _mm_round_ps(a, _MM_FROUND_TO_NEAREST_INT | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_NEON)
    return vrndnq_f32(a);
#else
    return nearbyintf(a);
#endif
}

static inline n_float n_trunc_ps(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_roundscale_ps(a, _MM_FROUND_TO_ZERO | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_round_ps(a, _MM_FROUND_TO_ZERO | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_SSE4)
    return _mm_round_ps(a, _MM_FROUND_TO_ZERO | _MM_FROUND_NO_EXC);
#elif defined(NSIMD_NEON)
    // vrndq_f32 = round toward zero (trunc)
    return vrndq_f32(a);
#else
    return truncf(a);
#endif
}

// ============================================================
// Float -> int truncation (toward zero)
// ============================================================
static inline n_float n_cvtepi32_ps(n_int a) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtepi32_ps(a);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtepi32_ps(a);
#elif defined(NSIMD_SSE4)
    return _mm_cvtepi32_ps(a);
#elif defined(NSIMD_NEON)
    return vcvtq_f32_s32(a);
#else
    return (float)a;
#endif
}

static inline n_int n_cvttps_epi32(n_float a) {
#if defined(NSIMD_AVX512)
    return _mm512_cvttps_epi32(a);
#elif defined(NSIMD_AVX2)
    return _mm256_cvttps_epi32(a);
#elif defined(NSIMD_AVX)
    return _mm256_cvttps_epi32(a);
#elif defined(NSIMD_SSE4)
    return _mm_cvttps_epi32(a);
#elif defined(NSIMD_NEON)
    return vcvtq_s32_f32(a);
#else
    return (int)a;
#endif
}

// ============================================================
// Mask logic
// ============================================================
static inline n_mask n_and_mask(n_mask a, n_mask b) {
#if defined(NSIMD_AVX512)
    return (n_mask)(a & b);
#elif defined(NSIMD_AVX2)
    return _mm256_and_ps(a, b);
#elif defined(NSIMD_AVX)
    return _mm256_and_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_and_ps(a, b);
#elif defined(NSIMD_NEON)
    return vandq_u32(a, b);
#else
    return a && b;
#endif
}

static inline n_mask n_andnot_mask(n_mask a, n_mask b) {
#if defined(NSIMD_AVX512)
    return (n_mask)(a & (~b & 0xFFFF));
#elif defined(NSIMD_AVX2)
    return _mm256_andnot_ps(a, b);
#elif defined(NSIMD_AVX)
    return _mm256_andnot_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_andnot_ps(a, b);
#elif defined(NSIMD_NEON)
    // H2: vbicq_u32(a,b) = a & ~b, but andnotps(a,b) = ~a & b. Swap operands.
    return vbicq_u32(b, a);
#else
    return !a && b;
#endif
}

// Mask OR
static inline n_mask n_or_mask(n_mask a, n_mask b) {
#if defined(NSIMD_AVX512)
    return (n_mask)(a | b);
#elif defined(NSIMD_AVX2)
    return _mm256_or_ps(a, b);
#elif defined(NSIMD_AVX)
    return _mm256_or_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_or_ps(a, b);
#elif defined(NSIMD_NEON)
    return vorrq_u32(a, b);
#else
    return a || b;
#endif
}

// Mask XOR
static inline n_mask n_xor_mask(n_mask a, n_mask b) {
#if defined(NSIMD_AVX512)
    return (n_mask)(a ^ b);
#elif defined(NSIMD_AVX2)
    return _mm256_xor_ps(a, b);
#elif defined(NSIMD_AVX)
    return _mm256_xor_ps(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_xor_ps(a, b);
#elif defined(NSIMD_NEON)
    return veorq_u32(a, b);
#else
    return a != b;
#endif
}

// ============================================================
// Blend (conditional select)
// ============================================================
static inline n_float n_blend_ps(n_float v_false, n_float v_true, n_mask mask) {
#if defined(NSIMD_AVX512)
    return _mm512_mask_blend_ps(mask, v_false, v_true);
#elif defined(NSIMD_AVX2)
    return _mm256_blendv_ps(v_false, v_true, mask);
#elif defined(NSIMD_AVX)
    return _mm256_blendv_ps(v_false, v_true, mask);
#elif defined(NSIMD_SSE4)
    return _mm_blendv_ps(v_false, v_true, mask);
#elif defined(NSIMD_NEON)
    return vbslq_f32(mask, v_true, v_false);
#else
    return mask ? v_true : v_false;
#endif
}

static inline n_int n_blend_epi32(n_int v_false, n_int v_true, n_mask mask) {
#if defined(NSIMD_AVX512)
    return _mm512_mask_blend_epi32(mask, v_false, v_true);
#elif defined(NSIMD_AVX2)
    return _mm256_castps_si256(
        _mm256_blendv_ps(_mm256_castsi256_ps(v_false), _mm256_castsi256_ps(v_true), mask));
#elif defined(NSIMD_AVX)
    return _mm256_castps_si256(
        _mm256_blendv_ps(_mm256_castsi256_ps(v_false), _mm256_castsi256_ps(v_true), mask));
#elif defined(NSIMD_SSE4)
    return _mm_castps_si128(
        _mm_blendv_ps(_mm_castsi128_ps(v_false), _mm_castsi128_ps(v_true), mask));
#elif defined(NSIMD_NEON)
    return vbslq_s32(mask, v_true, v_false);
#else
    return mask ? v_true : v_false;
#endif
}

// ============================================================
// Gather (AoS stride gather)
// ============================================================
template<int stride>
static inline n_float n_gather_ps(const float* base, n_int indices) {
#if defined(NSIMD_AVX512)
    return _mm512_i32gather_ps(indices, base, stride);
#elif defined(NSIMD_AVX2)
    return _mm256_i32gather_ps(base, indices, stride);
#else
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    float val[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = *(const float*)(cb + idx[i] * stride);
    return n_load_ps(val);
#endif
}

template<int stride = 4>
static inline n_int n_gather_epi32(const int* base, n_int indices) {
#if defined(NSIMD_AVX512)
    return _mm512_i32gather_epi32(indices, base, stride);
#elif defined(NSIMD_AVX2)
    return _mm256_i32gather_epi32(base, indices, stride);
#else
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    int val[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = *(const int*)(cb + idx[i] * stride);
    return n_load_epi32(val);
#endif
}

// ============================================================
// Masked gather (ISPC-style: hardware skips inactive lanes)
// ============================================================
template<int stride>
static inline n_float n_gather_masked_ps(const float* base, n_int indices, n_mask mask) {
#if defined(NSIMD_AVX512)
    n_float src = _mm512_setzero_ps();
    return _mm512_mask_i32gather_ps(src, mask, indices, base, stride);
#elif defined(NSIMD_AVX2)
    // AVX2: _mm256_mask_i32gather_ps takes __m256 mask (n_mask = __m256), pass directly
    n_float src = _mm256_setzero_ps();
    return _mm256_mask_i32gather_ps(src, base, indices, mask, stride);
#elif defined(NSIMD_NEON)
    // NEON: mask is uint32x4_t, store as uint32 to check per lane
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    float val[NSIMD_WIDTH];
    uint32_t maskBits[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    vst1q_u32(maskBits, mask);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = maskBits[i] ? *(const float*)(cb + idx[i] * stride) : 0.0f;
    return n_load_ps(val);
#else
    // SSE4/scalar fallback: mask is float type, store as float bits
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    float val[NSIMD_WIDTH];
    float maskBits[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    n_store_ps(maskBits, mask);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = std::bit_cast<uint32_t>(maskBits[i]) != 0 ? *(const float*)(cb + idx[i] * stride) : 0.0f;
    return n_load_ps(val);
#endif
}

template<int stride = 8>
static inline n_int n_gather_masked_epi32(const int* base, n_int indices, n_mask mask) {
#if defined(NSIMD_AVX512)
    n_int src = _mm512_setzero_si512();
    return _mm512_mask_i32gather_epi32(src, mask, indices, base, stride);
#elif defined(NSIMD_AVX2)
    n_int src = _mm256_setzero_si256();
    return _mm256_mask_i32gather_epi32(src, base, indices, _mm256_castps_si256(mask), stride);
#elif defined(NSIMD_NEON)
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    int val[NSIMD_WIDTH];
    uint32_t maskBits[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    vst1q_u32(maskBits, mask);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = maskBits[i] ? *(const int*)(cb + idx[i] * stride) : 0;
    return n_load_epi32(val);
#else
    int w = NSIMD_WIDTH;
    int idx[NSIMD_WIDTH];
    int val[NSIMD_WIDTH];
    float maskBits[NSIMD_WIDTH];
    n_store_epi32(idx, indices);
    n_store_ps(maskBits, mask);
    const char* cb = (const char*)base;
    for (int i = 0; i < w; i++)
        val[i] = std::bit_cast<uint32_t>(maskBits[i]) != 0 ? *(const int*)(cb + idx[i] * stride) : 0;
    return n_load_epi32(val);
#endif
}

// ============================================================
// Lane extraction (SIMD register -> scalar)
// ============================================================
static inline float n_extract_lane_f32(n_float v, int lane) {
    // M2: clamp lane to valid range to prevent buffer overrun
    lane = lane & (NSIMD_WIDTH - 1);
#if defined(NSIMD_AVX512)
    alignas(64) float buf16[16];
    _mm512_storeu_ps(buf16, v);
    return buf16[lane];
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    // AVX2: extract the right 128-bit half then store+index
    // (store approach avoids _MM_SHUFFLE's compile-time constant requirement)
    __m128 lo = _mm256_castps256_ps128(v);
    __m128 hi = _mm256_extractf128_ps(v, 1);
    __m128 sel = lane < 4 ? lo : hi;
    int idx = lane & 3;
    alignas(16) float buf[4];
    _mm_store_ps(buf, sel);
    return buf[idx];
#elif defined(NSIMD_SSE4)
    alignas(16) float buf[4];
    _mm_store_ps(buf, v);
    return buf[lane];
#elif defined(NSIMD_NEON)
    float values[NSIMD_WIDTH];
    vst1q_f32(values, v);
    return values[lane];
#else
    (void)lane;
    return v;
#endif
}

static inline int n_extract_lane_epi32(n_int v, int lane) {
    // M2: clamp lane to valid range to prevent buffer overrun
    lane = lane & (NSIMD_WIDTH - 1);
#if defined(NSIMD_AVX512)
    alignas(64) int buf16[16];
    _mm512_storeu_si512((__m512i*)buf16, v);
    return buf16[lane];
#elif defined(NSIMD_AVX2)
    __m128i lo = _mm256_castsi256_si128(v);
    __m128i hi = _mm256_extractf128_si256(v, 1);
    __m128i sel = lane < 4 ? lo : hi;
    int idx = lane & 3;
    alignas(16) int buf[4];
    _mm_store_si128((__m128i*)buf, sel);
    return buf[idx];
#elif defined(NSIMD_AVX)
    alignas(32) int buf[8];
    _mm256_storeu_si256((__m256i*)buf, v);
    return buf[lane];
#elif defined(NSIMD_SSE4)
    alignas(16) int buf[4];
    _mm_store_si128((__m128i*)buf, v);
    return buf[lane];
#elif defined(NSIMD_NEON)
    int values[NSIMD_WIDTH];
    vst1q_s32(values, v);
    return values[lane];
#else
    (void)lane;
    return v;
#endif
}

// ============================================================
// Int→float lane extraction: extract int lane, convert to float
// (numeric conversion, not bit reinterpretation).
// Used when storing int expressions into float arrays (E7/int-overflow fix).
// ============================================================
static inline float n_extract_lane_i2f(n_int v, int lane) {
    return (float)n_extract_lane_epi32(v, lane);
}

// ============================================================
// All-zero test
// ============================================================
static inline int n_all_zero(n_mask mask) {
#if defined(NSIMD_AVX512)
    return (mask == 0);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_testz_ps(mask, mask);
#elif defined(NSIMD_SSE4)
    // 掩码 lane 只会是全 1（真）或全 0（假），取符号位即可；纯 SSE2，不依赖 __SSE4_1__
    return _mm_movemask_ps(mask) == 0;
#elif defined(NSIMD_NEON)
    uint32x2_t lo = vget_low_u32(mask);
    uint32x2_t hi = vget_high_u32(mask);
    uint32x2_t orr = vorr_u32(lo, hi);
    return (vget_lane_u32(orr, 0) == 0 && vget_lane_u32(orr, 1) == 0) ? 1 : 0;
#else
    return mask ? 0 : 1;
#endif
}

static inline int n_any_true(n_mask mask) { return !n_all_zero(mask); }

// ============================================================
// Mask → integer bitmask (converts SIMD mask to per-lane bits)
// Used for per-lane scatter guards: each bit = 1 means lane is active
// ============================================================
static inline int n_mask_to_bitmask(n_mask mask) {
#if defined(NSIMD_AVX512)
    return (int)mask;
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_movemask_ps(mask);
#elif defined(NSIMD_SSE4)
    return _mm_movemask_ps(mask);
#elif defined(NSIMD_NEON)
    // NEON: extract each lane's sign bit (MSB of float32)
    uint32x4_t u = mask;
    uint32_t tmp[4];
    vst1q_u32(tmp, u);
    return (int)((tmp[0] >> 31)) | ((int)(tmp[1] >> 31) << 1)
         | ((int)(tmp[2] >> 31) << 2) | ((int)(tmp[3] >> 31) << 3);
#else
    return mask ? 1 : 0;
#endif
}

// ============================================================
// Horizontal reduction
// ============================================================

static inline float n_hmin_ps(n_float v) {
#if defined(NSIMD_AVX512)
    return _mm512_reduce_min_ps(v);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128 lo = _mm256_castps256_ps128(v);
    __m128 hi = _mm256_extractf128_ps(v, 1);
    __m128 m = _mm_min_ps(lo, hi);
    m = _mm_min_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(2, 3, 0, 1)));
    m = _mm_min_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(m);
#elif defined(NSIMD_SSE4)
    __m128 m = v;
    m = _mm_min_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(2, 3, 0, 1)));
    m = _mm_min_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(m);
#elif defined(NSIMD_NEON)
    float32x2_t lo = vget_low_f32(v);
    float32x2_t hi = vget_high_f32(v);
    float32x2_t m = vpmin_f32(lo, hi);
    m = vpmin_f32(m, m);
    return vget_lane_f32(m, 0);
#else
    return v;
#endif
}

static inline float n_hmax_ps(n_float v) {
#if defined(NSIMD_AVX512)
    return _mm512_reduce_max_ps(v);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128 lo = _mm256_castps256_ps128(v);
    __m128 hi = _mm256_extractf128_ps(v, 1);
    __m128 m = _mm_max_ps(lo, hi);
    m = _mm_max_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(2, 3, 0, 1)));
    m = _mm_max_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(m);
#elif defined(NSIMD_SSE4)
    __m128 m = v;
    m = _mm_max_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(2, 3, 0, 1)));
    m = _mm_max_ps(m, _mm_shuffle_ps(m, m, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(m);
#elif defined(NSIMD_NEON)
    float32x2_t lo = vget_low_f32(v);
    float32x2_t hi = vget_high_f32(v);
    float32x2_t m = vpmax_f32(lo, hi);
    m = vpmax_f32(m, m);
    return vget_lane_f32(m, 0);
#else
    return v;
#endif
}

static inline float n_hsum_ps(n_float v) {
#if defined(NSIMD_AVX512)
    return _mm512_reduce_add_ps(v);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128 lo = _mm256_castps256_ps128(v);
    __m128 hi = _mm256_extractf128_ps(v, 1);
    __m128 s = _mm_add_ps(lo, hi);
    s = _mm_add_ps(s, _mm_shuffle_ps(s, s, _MM_SHUFFLE(2, 3, 0, 1)));
    s = _mm_add_ps(s, _mm_shuffle_ps(s, s, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(s);
#elif defined(NSIMD_SSE4)
    __m128 s = v;
    s = _mm_add_ps(s, _mm_shuffle_ps(s, s, _MM_SHUFFLE(2, 3, 0, 1)));
    s = _mm_add_ps(s, _mm_shuffle_ps(s, s, _MM_SHUFFLE(1, 0, 3, 2)));
    return _mm_cvtss_f32(s);
#elif defined(NSIMD_NEON)
    float32x2_t lo = vget_low_f32(v);
    float32x2_t hi = vget_high_f32(v);
    float32x2_t s = vpadd_f32(lo, hi);
    s = vpadd_f32(s, s);
    return vget_lane_f32(s, 0);
#else
    return v;
#endif
}

// Integer horizontal reduction (store+scalar, most portable)
static inline int n_hsum_epi32(n_int v) {
    int buf[NSIMD_WIDTH];
    n_store_epi32(buf, v);
    int s = 0;
    for (int i = 0; i < NSIMD_WIDTH; i++) s += buf[i];
    return s;
}

static inline int n_hmax_epi32(n_int v) {
    int buf[NSIMD_WIDTH];
    n_store_epi32(buf, v);
    int m = buf[0];
    for (int i = 1; i < NSIMD_WIDTH; i++)
        if (buf[i] > m) m = buf[i];
    return m;
}

static inline int n_hmin_epi32(n_int v) {
    int buf[NSIMD_WIDTH];
    n_store_epi32(buf, v);
    int m = buf[0];
    for (int i = 1; i < NSIMD_WIDTH; i++)
        if (buf[i] < m) m = buf[i];
    return m;
}

// n_hmin_idx: vector min + corresponding index from v_idx
static inline int n_hmin_idx(n_float v_val, n_int v_idx) {
    float val[NSIMD_WIDTH];
    int idx[NSIMD_WIDTH];
    n_store_ps(val, v_val);
    n_store_epi32(idx, v_idx);
    float best_v = val[0];
    int best_i = idx[0];
    for (int i = 1; i < NSIMD_WIDTH; i++) {
        if (val[i] < best_v) {
            best_v = val[i];
            best_i = idx[i];
        }
    }
    return best_i;
}

// ============================================================
// n_double operations (double precision SIMD)
// ============================================================

static inline n_double n_set1_pd(double s) {
#if defined(NSIMD_AVX512)
    return _mm512_set1_pd(s);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_set1_pd(s);
#elif defined(NSIMD_SSE4)
    return _mm_set1_pd(s);
#elif defined(NSIMD_NEON)
    return vdupq_n_f64(s);
#else
    return s;
#endif
}

static inline n_double n_load_pd(const double* p) {
#if defined(NSIMD_AVX512)
    return _mm512_loadu_pd(p);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_loadu_pd(p);
#elif defined(NSIMD_SSE4)
    return _mm_loadu_pd(p);
#elif defined(NSIMD_NEON)
    return vld1q_f64(p);
#else
    return *p;
#endif
}

static inline void n_store_pd(double* p, n_double v) {
#if defined(NSIMD_AVX512)
    _mm512_storeu_pd(p, v);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    _mm256_storeu_pd(p, v);
#elif defined(NSIMD_SSE4)
    _mm_storeu_pd(p, v);
#elif defined(NSIMD_NEON)
    vst1q_f64(p, v);
#else
    *p = v;
#endif
}

template<bool upper>
static inline n_double n_widen_ps(n_float value) {
#if defined(NSIMD_AVX512)
    return _mm512_cvtps_pd(_mm512_extractf32x8_ps(value, upper ? 1 : 0));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_cvtps_pd(_mm256_extractf128_ps(value, upper ? 1 : 0));
#elif defined(NSIMD_SSE4)
    if constexpr (upper) value = _mm_movehl_ps(value, value);
    return _mm_cvtps_pd(value);
#elif defined(NSIMD_NEON)
    return vcvt_f64_f32(upper ? vget_high_f32(value) : vget_low_f32(value));
#else
    return static_cast<double>(value);
#endif
}

static inline n_float n_narrow_pd(n_double lower, n_double upper) {
#if defined(NSIMD_AVX512)
    return _mm512_insertf32x8(_mm512_castps256_ps512(_mm512_cvtpd_ps(lower)), _mm512_cvtpd_ps(upper), 1);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_insertf128_ps(_mm256_castps128_ps256(_mm256_cvtpd_ps(lower)), _mm256_cvtpd_ps(upper), 1);
#elif defined(NSIMD_SSE4)
    return _mm_movelh_ps(_mm_cvtpd_ps(lower), _mm_cvtpd_ps(upper));
#elif defined(NSIMD_NEON)
    return vcombine_f32(vcvt_f32_f64(lower), vcvt_f32_f64(upper));
#else
    (void)upper;
    return static_cast<float>(lower);
#endif
}

static inline n_double n_add_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_add_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_add_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_add_pd(a, b);
#elif defined(NSIMD_NEON)
    return vaddq_f64(a, b);
#else
    return a + b;
#endif
}

static inline n_double n_sub_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_sub_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_sub_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_sub_pd(a, b);
#elif defined(NSIMD_NEON)
    return vsubq_f64(a, b);
#else
    return a - b;
#endif
}

static inline n_double n_mul_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_mul_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_mul_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_mul_pd(a, b);
#elif defined(NSIMD_NEON)
    return vmulq_f64(a, b);
#else
    return a * b;
#endif
}

static inline n_double n_div_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_div_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_div_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_div_pd(a, b);
#elif defined(NSIMD_NEON)
    return vdivq_f64(a, b);
#else
    return a / b;
#endif
}

static inline n_double n_sqrt_pd(n_double a) {
#if defined(NSIMD_AVX512)
    return _mm512_sqrt_pd(a);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_sqrt_pd(a);
#elif defined(NSIMD_SSE4)
    return _mm_sqrt_pd(a);
#elif defined(NSIMD_NEON)
    return vsqrtq_f64(a);
#else
    return sqrt(a);
#endif
}

// Double FMA
static inline n_double n_fmadd_pd(n_double a, n_double b, n_double c) {
#if defined(NSIMD_AVX512)
    return _mm512_fmadd_pd(a, b, c);
#elif defined(NSIMD_AVX2) && defined(__FMA__)
    return _mm256_fmadd_pd(a, b, c);
#elif defined(NSIMD_SSE4) && defined(__FMA__)
    return _mm_fmadd_pd(a, b, c);
#else
    return n_add_pd(n_mul_pd(a, b), c);
#endif
}

// Double min/max
static inline n_double n_min_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_min_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_min_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_min_pd(a, b);
#elif defined(NSIMD_NEON)
    return vminq_f64(a, b);
#else
    return (a < b) ? a : b;
#endif
}

static inline n_double n_max_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_max_pd(a, b);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_max_pd(a, b);
#elif defined(NSIMD_SSE4)
    return _mm_max_pd(a, b);
#elif defined(NSIMD_NEON)
    return vmaxq_f64(a, b);
#else
    return (a > b) ? a : b;
#endif
}

// Double comparison → mask (cast between __m256d and __m256 for n_mask)
static inline n_mask n_cmp_lt_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_pd_mask(a, b, _CMP_LT_OS);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_castpd_ps(_mm256_cmp_pd(a, b, _CMP_LT_OS));
#elif defined(NSIMD_SSE4)
    return _mm_castpd_ps(_mm_cmplt_pd(a, b));
#elif defined(NSIMD_NEON)
        return vreinterpretq_u32_u64(vcltq_f64(a, b));
#else
    return a < b;
#endif
}



static inline n_double n_neg_pd(n_double a) {
#if defined(NSIMD_AVX512)
    return _mm512_castsi512_pd(_mm512_xor_si512(_mm512_castpd_si512(a),
        _mm512_set1_epi64(static_cast<long long>(0x8000000000000000ULL))));
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_xor_pd(_mm256_set1_pd(-0.0), a);
#elif defined(NSIMD_SSE4)
    return _mm_xor_pd(_mm_set1_pd(-0.0), a);
#elif defined(NSIMD_NEON)
    return vnegq_f64(a);
#else
    return -a;
#endif
}
static inline n_mask n_cmp_eq_pd(n_double a, n_double b) {
#if defined(NSIMD_AVX512)
    return _mm512_cmp_pd_mask(a, b, _CMP_EQ_OS);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_castpd_ps(_mm256_cmp_pd(a, b, _CMP_EQ_OS));
#elif defined(NSIMD_SSE4)
    return _mm_castpd_ps(_mm_cmpeq_pd(a, b));
#elif defined(NSIMD_NEON)
        return vreinterpretq_u32_u64(vceqq_f64(a, b));
#else
    return a == b;
#endif
}

// Double blend (cast n_mask→__m256d)
static inline n_double n_blend_pd(n_double f, n_double t, n_mask m) {
#if defined(NSIMD_AVX512)
    return _mm512_mask_blend_pd(m, f, t);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    return _mm256_blendv_pd(f, t, _mm256_castps_pd(m));
#elif defined(NSIMD_SSE4)
    // MSVC 的 /arch:SSE2 里没有 _mm_blendv_pd
    __m128d mk = _mm_castps_pd(m);
    return _mm_or_pd(_mm_and_pd(mk, t), _mm_andnot_pd(mk, f));
#elif defined(NSIMD_NEON)
        return vbslq_f64(vreinterpretq_u64_u32(m), t, f);
#else
    return (m != 0) ? t : f;
#endif
}

// Double horizontal operations
static inline double n_hmin_pd(n_double v) {
#if defined(NSIMD_AVX512)
    return _mm512_reduce_min_pd(v);
#elif defined(NSIMD_AVX2) || defined(NSIMD_AVX)
    __m128d lo = _mm256_castpd256_pd128(v);
    __m128d hi = _mm256_extractf128_pd(v, 1);
    __m128d m = _mm_min_pd(lo, hi);
    m = _mm_min_pd(m, _mm_shuffle_pd(m, m, 1));
    return _mm_cvtsd_f64(m);
#elif defined(NSIMD_SSE4)
    __m128d m = _mm_min_pd(v, _mm_shuffle_pd(v, v, 1));
    return _mm_cvtsd_f64(m);
#elif defined(NSIMD_NEON)
    return vminvq_f64(v);
#else
    return v;
#endif
}
