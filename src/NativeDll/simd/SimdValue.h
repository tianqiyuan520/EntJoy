// SimdValue.h — SIMD types aligned with EntJoy.Mathematics
// simd_value<float>  = WIDTH-wide float
// simd_value<int>    = WIDTH-wide int
// simd_value<float2> = pair of simd_value<float> (x,y)
// simd_value<int2>   = pair of simd_value<int> (x,y)
#pragma once
#include <array>
#include <atomic>
#include <cmath>
#include <cstring>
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

namespace EntJoy::Simd::Rules {
    template<typename T>
    struct ArithmeticFor;
    template<typename T>
    struct BitwiseFor;
    template<typename T>
    struct MathFor;
}

namespace EntJoy::Simd::Lanes {
    template<typename T>
    struct LaneStorage;

    template<>
    struct LaneStorage<float> {
        using Register = n_float;
        static Register broadcast(float s) { return n_set1_ps(s); }
        static Register load(const float* p) { return n_load_ps(p); }
        static void store(float* p, Register v) { n_store_ps(p, v); }
        static float extract(Register v, int lane) { return n_extract_lane_f32(v, lane); }
    };

    template<>
    struct LaneStorage<int> {
        using Register = n_int;
        static Register broadcast(int s) { return n_set1_epi32(s); }
        static Register load(const int* p) { return n_load_epi32(p); }
        static void store(int* p, Register v) { n_store_epi32(p, v); }
        static int extract(Register v, int lane) { return n_extract_lane_epi32(v, lane); }
    };

    struct DoubleRegisters {
        n_double lower;
#if !defined(NSIMD_SCALAR)
        n_double upper;
#endif
        DoubleRegisters() = default;
        DoubleRegisters(n_double low, n_double high) : lower(low)
#if !defined(NSIMD_SCALAR)
            , upper(high)
#endif
        { (void)high; }
        n_double high() const {
#if defined(NSIMD_SCALAR)
            return lower;
#else
            return upper;
#endif
        }
    };

    template<>
    struct LaneStorage<double> {
        using Register = DoubleRegisters;
        static constexpr int Half = (NSIMD_WIDTH + 1) / 2;
        static Register broadcast(double s) { return Register(n_set1_pd(s), n_set1_pd(s)); }
        static Register load(const double* p) {
            return Register(n_load_pd(p), n_load_pd(p + (NSIMD_WIDTH == 1 ? 0 : Half)));
        }
        static void store(double* p, Register v) {
            n_store_pd(p, v.lower);
            if constexpr (NSIMD_WIDTH > 1) n_store_pd(p + Half, v.high());
        }
        static double extract(Register v, int lane) {
            double values[NSIMD_WIDTH];
            store(values, v);
            return values[lane];
        }
    };

    template<typename Derived, typename Lane>
    struct LaneValueBase {
        using Rules = LaneStorage<Lane>;
        using Register = typename Rules::Register;
        Register v;
        LaneValueBase() = default;
        explicit LaneValueBase(Register value) requires (!std::is_same_v<Register, Lane>) : v(value) {}
        LaneValueBase(Lane scalar) : v(Rules::broadcast(scalar)) {}
        Derived& operator=(Lane scalar) { v = Rules::broadcast(scalar); return static_cast<Derived&>(*this); }
        static Derived broadcast(Lane value) { return Derived{ Rules::broadcast(value) }; }
        static Derived load(const Lane* p) { return Derived{ Rules::load(p) }; }
        void store(Lane* p) const { Rules::store(p, v); }
        Lane lane(int index) const { return Rules::extract(v, index); }
        friend Derived operator-(Derived a) {
            return EntJoy::Simd::Rules::ArithmeticFor<Lane>::neg(a);
        }
        Derived& operator+=(Derived other) {
            v = EntJoy::Simd::Rules::ArithmeticFor<Lane>::add(static_cast<Derived&>(*this), other).v;
            return static_cast<Derived&>(*this);
        }
        Derived& operator-=(Derived other) {
            v = EntJoy::Simd::Rules::ArithmeticFor<Lane>::sub(static_cast<Derived&>(*this), other).v;
            return static_cast<Derived&>(*this);
        }
        Derived& operator*=(Derived other) {
            v = EntJoy::Simd::Rules::ArithmeticFor<Lane>::mul(static_cast<Derived&>(*this), other).v;
            return static_cast<Derived&>(*this);
        }
    };
}

namespace EntJoy::Simd::Scalar {
    template<typename Derived, typename Lane>
    struct Value : EntJoy::Simd::Lanes::LaneValueBase<Derived, Lane> {
        using Base = EntJoy::Simd::Lanes::LaneValueBase<Derived, Lane>;
        using Base::Base;
        using Base::operator=;
        static constexpr int Half = (NSIMD_WIDTH + 1) / 2;
    protected:
        Derived self() const { return static_cast<const Derived&>(*this); }
    };
}

namespace EntJoy::Simd::Scalar {
    template<typename Derived, typename MathForType = EntJoy::Simd::Rules::MathFor<float>>
    struct FloatValue : Value<Derived, float> {
        using Base = Value<Derived, float>;
        using Math = MathForType;
        using Base::Base;
        using Base::operator=;
        using Base::self;

  template<typename Tarr>
  static Derived gathf(const Tarr* base, n_int idx) {
  return Derived{ n_gather_ps<sizeof(Tarr)>((const float*)base, idx) };
  }
        template<typename Tarr>
        static Derived gathfy(const Tarr* base, n_int idx) {
            return Derived{ n_gather_ps<sizeof(Tarr)>(((const float*)base) + 1, idx) };
        }
        Derived floor() const { return Math::floor(self()); }
        Derived ceil() const { return Math::ceil(self()); }
        Derived round() const { return Math::round(self()); }
        Derived trunc() const { return Math::trunc(self()); }
        Derived sin() const { return Math::sin(self()); }
        Derived cos() const { return Math::cos(self()); }
        Derived tan() const { return Math::tan(self()); }
        Derived asin() const { return Math::asin(self()); }
        Derived acos() const { return Math::acos(self()); }
        Derived atan() const { return Math::atan(self()); }
        Derived sinh() const { return Math::sinh(self()); }
        Derived cosh() const { return Math::cosh(self()); }
        Derived tanh() const { return Math::tanh(self()); }
        Derived exp() const { return Math::exp(self()); }
        Derived log() const { return Math::log(self()); }
        Derived log10() const { return Math::log10(self()); }
        friend Derived atan2(Derived a, Derived b) { return Math::atan2(a, b); }
        friend Derived pow(Derived a, Derived b) { return Math::pow(a, b); }
        void sincos(Derived* s, Derived* c) const { Math::sincos(self(), s, c); }

        friend Derived min(Derived a, Derived b) { return Derived{ n_min_ps(a.v, b.v) }; }
        friend Derived max(Derived a, Derived b) { return Derived{ n_max_ps(a.v, b.v) }; }
    };
}

// ============================================================
// simd_value<float>
// ============================================================
template<>
struct simd_value<float> : EntJoy::Simd::Scalar::FloatValue<simd_value<float>> {
    using Base = EntJoy::Simd::Scalar::FloatValue<simd_value<float>>;
    using Base::Base;
    using Base::operator=;
    simd_value() = default;
    static simd_value<float> gather(const float* base, n_int idx, simd_mask active);
};

template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator+(simd_value<T> a, int b) {
    return simd_value<T>{ n_add_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator-(simd_value<T> a, int b) {
    return simd_value<T>{ n_sub_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator*(simd_value<T> a, int b) {
    return simd_value<T>{ n_mul_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator/(simd_value<T> a, int b) {
    return simd_value<T>{ n_div_ps(a.v, n_cvtepi32_ps(n_set1_epi32(b))) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator+(int a, simd_value<T> b) {
    return simd_value<T>{ n_add_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator-(int a, simd_value<T> b) {
    return simd_value<T>{ n_sub_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator*(int a, simd_value<T> b) {
    return simd_value<T>{ n_mul_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) };
}
template<typename T> requires std::is_same_v<T, float>
inline simd_value<T> operator/(int a, simd_value<T> b) {
    return simd_value<T>{ n_div_ps(n_cvtepi32_ps(n_set1_epi32(a)), b.v) };
}

namespace EntJoy::Simd::Rules {
    template<>
    struct MathFor<float> {
        static simd_value<float> floor(simd_value<float> a) { return simd_value<float>{ n_floor_ps(a.v) }; }
        static simd_value<float> ceil(simd_value<float> a) { return simd_value<float>{ n_ceil_ps(a.v) }; }
        static simd_value<float> round(simd_value<float> a) { return simd_value<float>{ n_round_ps(a.v) }; }
        static simd_value<float> trunc(simd_value<float> a) { return simd_value<float>{ n_trunc_ps(a.v) }; }
        static simd_value<float> sin(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::sin(a.v) }; }
        static simd_value<float> cos(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::cos(a.v) }; }
        static simd_value<float> tan(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::tan(a.v) }; }
        static simd_value<float> asin(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::asin(a.v) }; }
        static simd_value<float> acos(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::acos(a.v) }; }
        static simd_value<float> atan(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::atan(a.v) }; }
        static simd_value<float> sinh(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::sinh(a.v) }; }
        static simd_value<float> cosh(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::cosh(a.v) }; }
        static simd_value<float> tanh(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::tanh(a.v) }; }
        static simd_value<float> exp(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::exp(a.v) }; }
        static simd_value<float> log(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::log(a.v) }; }
        static simd_value<float> log10(simd_value<float> a) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::log10(a.v) }; }
        static simd_value<float> atan2(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::atan2(a.v, b.v) }; }
        static simd_value<float> pow(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::pow(a.v, b.v) }; }
        static void sincos(simd_value<float> a, simd_value<float>* s, simd_value<float>* c) {
            EntJoy::Mathematics::Simd::Fastest::sincos(a.v, &s->v, &c->v);
        }
    };
}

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
    static simd_mask from_bool(bool value) { return value ? all_true() : ~all_true(); }
    bool all_false() const { return n_all_zero(m) != 0; }
    bool any_true() const { return n_any_true(m) != 0; }
    bool test(int lane) const { return (n_mask_to_bitmask(m) & (1 << lane)) != 0; }

    friend simd_mask operator&(simd_mask a, simd_mask b) { return simd_mask{ n_and_mask(a.m, b.m) }; }
    friend simd_mask operator|(simd_mask a, simd_mask b) { return simd_mask{ n_or_mask(a.m, b.m) }; }
    friend simd_mask operator^(simd_mask a, simd_mask b) { return simd_mask{ n_xor_mask(a.m, b.m) }; }
    simd_mask operator~() const { return simd_mask{ n_not_mask(m) }; }
    simd_mask& operator&=(simd_mask other) { m = n_and_mask(m, other.m); return *this; }
    simd_mask& operator|=(simd_mask other) { m = n_or_mask(m, other.m); return *this; }
    simd_mask& operator^=(simd_mask other) { m = n_xor_mask(m, other.m); return *this; }
};

inline simd_value<float> simd_value<float>::gather(const float* base, n_int idx, simd_mask active) {
    int indices[NSIMD_WIDTH]; float values[NSIMD_WIDTH]{};
    n_store_epi32(indices, idx);
    unsigned bits = n_mask_to_bitmask(active.m);
    for (int i = 0; i < NSIMD_WIDTH; ++i)
        if (bits & (1u << i)) values[i] = base[indices[i]];
    return simd_value<float>::load(values);
}

namespace EntJoy::Simd::Rules {
    template<typename T>
    struct ComparisonFor;

    template<>
    struct ComparisonFor<float> {
        static simd_mask lt(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_lt_ps(a.v, b.v) }; }
        static simd_mask le(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_le_ps(a.v, b.v) }; }
        static simd_mask gt(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_gt_ps(a.v, b.v) }; }
        static simd_mask ge(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_ge_ps(a.v, b.v) }; }
        static simd_mask eq(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_eq_ps(a.v, b.v) }; }
        static simd_mask ne(simd_value<float> a, simd_value<float> b) { return simd_mask{ n_cmp_ne_ps(a.v, b.v) }; }
    };

}

template<typename T> inline simd_mask operator<(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::lt(a, b);
}
template<typename T> inline simd_mask operator<=(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::le(a, b);
}
template<typename T> inline simd_mask operator>(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::gt(a, b);
}
template<typename T> inline simd_mask operator>=(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ge(a, b);
}
template<typename T> inline simd_mask operator==(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::eq(a, b);
}
template<typename T> inline simd_mask operator!=(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ne(a, b);
}
template<typename T> inline simd_mask operator<(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::lt(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator<=(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::le(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator>(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::gt(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator>=(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ge(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator==(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::eq(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator!=(simd_value<T> a, T b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ne(a, simd_value<T>::broadcast(b));
}
template<typename T> inline simd_mask operator<(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::lt(simd_value<T>::broadcast(a), b);
}
template<typename T> inline simd_mask operator<=(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::le(simd_value<T>::broadcast(a), b);
}
template<typename T> inline simd_mask operator>(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::gt(simd_value<T>::broadcast(a), b);
}
template<typename T> inline simd_mask operator>=(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ge(simd_value<T>::broadcast(a), b);
}
template<typename T> inline simd_mask operator==(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::eq(simd_value<T>::broadcast(a), b);
}
template<typename T> inline simd_mask operator!=(T a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ComparisonFor<T>::ne(simd_value<T>::broadcast(a), b);
}

namespace EntJoy::Simd::Rules {
    template<typename T>
    struct ArithmeticFor;

    template<>
    struct ArithmeticFor<float> {
        static simd_value<float> neg(simd_value<float> a) { return simd_value<float>{ n_neg_ps(a.v) }; }
        static simd_value<float> add(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_add_ps(a.v, b.v) }; }
        static simd_value<float> sub(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_sub_ps(a.v, b.v) }; }
        static simd_value<float> mul(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_mul_ps(a.v, b.v) }; }
        static simd_value<float> div(simd_value<float> a, simd_value<float> b) { return simd_value<float>{ n_div_ps(a.v, b.v) }; }
    };

    template<typename T>
    struct BitwiseFor;

    template<>
    struct BitwiseFor<int> {
        static n_int bitAnd(n_int a, n_int b) { return n_and_epi32(a, b); }
        static n_int bitOr(n_int a, n_int b) { return n_or_epi32(a, b); }
        static n_int bitXor(n_int a, n_int b) { return n_xor_epi32(a, b); }
    };

    template<typename T>
    struct ShiftFor;

    template<>
    struct ShiftFor<int> {
        static n_int rightArithmetic(n_int value, int shift) { return n_srai_epi32(value, shift); }
        static n_int rightLogical(n_int value, unsigned int shift) { return n_srli_epi32(value, shift); }
        static n_int left(n_int value, int shift) { return n_slli_epi32(value, shift); }
        static n_int leftByVector(n_int value, n_int shift) {
            n_int counts = n_and_epi32(shift, n_set1_epi32(31));
#if defined(NSIMD_AVX512)
            return _mm512_sllv_epi32(value, counts);
#elif defined(NSIMD_AVX2)
            return _mm256_sllv_epi32(value, counts);
#else
            int values[NSIMD_WIDTH], shifts[NSIMD_WIDTH], result[NSIMD_WIDTH];
            n_store_epi32(values, value);
            n_store_epi32(shifts, counts);
            for (int i = 0; i < NSIMD_WIDTH; i++)
                result[i] = static_cast<int>(static_cast<unsigned int>(values[i]) << shifts[i]);
            return n_load_epi32(result);
#endif
        }
        static n_int rightArithmeticByVector(n_int value, n_int shift) {
            n_int counts = n_and_epi32(shift, n_set1_epi32(31));
#if defined(NSIMD_AVX512)
            return _mm512_srav_epi32(value, counts);
#elif defined(NSIMD_AVX2)
            return _mm256_srav_epi32(value, counts);
#else
            int values[NSIMD_WIDTH], shifts[NSIMD_WIDTH], result[NSIMD_WIDTH];
            n_store_epi32(values, value);
            n_store_epi32(shifts, counts);
            for (int i = 0; i < NSIMD_WIDTH; i++)
                result[i] = values[i] >> shifts[i];
            return n_load_epi32(result);
#endif
        }
        static n_int rightLogicalByVector(n_int value, n_int shift) {
            n_int counts = n_and_epi32(shift, n_set1_epi32(31));
#if defined(NSIMD_AVX512)
            return _mm512_srlv_epi32(value, counts);
#elif defined(NSIMD_AVX2)
            return _mm256_srlv_epi32(value, counts);
#else
            int values[NSIMD_WIDTH], shifts[NSIMD_WIDTH], result[NSIMD_WIDTH];
            n_store_epi32(values, value);
            n_store_epi32(shifts, counts);
            for (int i = 0; i < NSIMD_WIDTH; i++)
                result[i] = static_cast<int>(static_cast<unsigned int>(values[i]) >> shifts[i]);
            return n_load_epi32(result);
#endif
        }
    };

    template<typename T>
    struct NativeMinMaxFor;

    template<>
    struct NativeMinMaxFor<float> {
        static simd_value<float> min(simd_value<float> a, simd_value<float> b) {
            return simd_value<float>{ n_min_ps(a.v, b.v) };
        }
        static simd_value<float> max(simd_value<float> a, simd_value<float> b) {
            return simd_value<float>{ n_max_ps(a.v, b.v) };
        }
    };
}

template<typename T> inline simd_value<T> operator+(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ArithmeticFor<T>::add(a, b);
}
template<typename T> inline simd_value<T> operator-(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ArithmeticFor<T>::sub(a, b);
}
template<typename T> inline simd_value<T> operator*(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ArithmeticFor<T>::mul(a, b);
}
template<typename T> inline simd_value<T> operator/(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::ArithmeticFor<T>::div(a, b);
}
template<typename T> inline simd_value<T> operator+(simd_value<T> a, T b) {
    return a + simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator-(simd_value<T> a, T b) {
    return a - simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator*(simd_value<T> a, T b) {
    return a * simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator/(simd_value<T> a, T b) {
    return a / simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator+(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) + b;
}
template<typename T> inline simd_value<T> operator-(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) - b;
}
template<typename T> inline simd_value<T> operator*(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) * b;
}
template<typename T> inline simd_value<T> operator/(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) / b;
}
template<typename T> inline simd_value<T> operator&(simd_value<T> a, simd_value<T> b) {
    return simd_value<T>{ EntJoy::Simd::Rules::BitwiseFor<T>::bitAnd(a.v, b.v) };
}
template<typename T> inline simd_value<T> operator|(simd_value<T> a, simd_value<T> b) {
    return simd_value<T>{ EntJoy::Simd::Rules::BitwiseFor<T>::bitOr(a.v, b.v) };
}
template<typename T> inline simd_value<T> operator^(simd_value<T> a, simd_value<T> b) {
    return simd_value<T>{ EntJoy::Simd::Rules::BitwiseFor<T>::bitXor(a.v, b.v) };
}
template<typename T> inline simd_value<T> operator&(simd_value<T> a, T b) {
    return a & simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator|(simd_value<T> a, T b) {
    return a | simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator^(simd_value<T> a, T b) {
    return a ^ simd_value<T>::broadcast(b);
}
template<typename T> inline simd_value<T> operator&(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) & b;
}
template<typename T> inline simd_value<T> operator|(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) | b;
}
template<typename T> inline simd_value<T> operator^(T a, simd_value<T> b) {
    return simd_value<T>::broadcast(a) ^ b;
}

template<typename T> inline simd_value<T> operator&(simd_value<T> a, unsigned int b) {
    return a & simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator|(simd_value<T> a, unsigned int b) {
    return a | simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator^(simd_value<T> a, unsigned int b) {
    return a ^ simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator&(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) & b;
}
template<typename T> inline simd_value<T> operator|(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) | b;
}
template<typename T> inline simd_value<T> operator^(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) ^ b;
}
template<typename T> inline simd_value<T> operator+(simd_value<T> a, unsigned int b) {
    return a + simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator-(simd_value<T> a, unsigned int b) {
    return a - simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator*(simd_value<T> a, unsigned int b) {
    return a * simd_value<T>::broadcast(static_cast<T>(b));
}
template<typename T> inline simd_value<T> operator+(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) + b;
}
template<typename T> inline simd_value<T> operator-(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) - b;
}
template<typename T> inline simd_value<T> operator*(unsigned int a, simd_value<T> b) {
    return simd_value<T>::broadcast(static_cast<T>(a)) * b;
}
template<typename T> inline simd_value<T> operator>>(simd_value<T> a, int shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::rightArithmetic(a.v, shift) };
}
template<typename T> inline simd_value<T> operator>>(simd_value<T> a, unsigned int shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::rightLogical(a.v, shift) };
}
template<typename T> inline simd_value<T> operator<<(simd_value<T> a, int shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::left(a.v, shift) };
}
template<typename T> inline simd_value<T> operator<<(simd_value<T> a, simd_value<T> shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::leftByVector(a.v, shift.v) };
}
template<typename T> inline simd_value<T> operator>>(simd_value<T> a, simd_value<T> shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::rightArithmeticByVector(a.v, shift.v) };
}
template<typename T> inline simd_value<T> logical_right_shift(simd_value<T> a, simd_value<T> shift) {
    return simd_value<T>{ EntJoy::Simd::Rules::ShiftFor<T>::rightLogicalByVector(a.v, shift.v) };
}
template<typename T> inline simd_value<T> logical_right_shift(simd_value<T> a, unsigned int shift) {
    return a >> shift;
}
template<typename T, typename U>
inline T entjoy_unsigned_right_shift_assign(T& target, U shift) {
    using Unsigned = std::conditional_t<sizeof(T) <= 4, unsigned int, unsigned long long>;
    target = static_cast<T>(static_cast<Unsigned>(target) >> shift);
    return target;
}
template<typename T, typename U>
inline T entjoy_div_assign(T& target, U rhs) {
    if constexpr (std::is_integral_v<T> && std::is_integral_v<U>) {
        if constexpr (std::is_signed_v<T> != std::is_signed_v<U>) {
            const long long left = static_cast<long long>(target);
            const long long right = static_cast<long long>(rhs);
            EntJoy::Arithmetic::CheckIntegerDivisor(left, right);
            target = static_cast<T>(left / right);
        } else {
            using Common = std::common_type_t<T, U>;
            const Common left = static_cast<Common>(target);
            const Common right = static_cast<Common>(rhs);
            EntJoy::Arithmetic::CheckIntegerDivisor(left, right);
            target = static_cast<T>(left / right);
        }
    }
    else
        target /= rhs;
    return target;
}
template<typename T, typename U>
inline T entjoy_mod_assign(T& target, U rhs) {
    if constexpr (std::is_integral_v<T> && std::is_integral_v<U>) {
        if constexpr (std::is_signed_v<T> != std::is_signed_v<U>) {
            const long long left = static_cast<long long>(target);
            const long long right = static_cast<long long>(rhs);
            EntJoy::Arithmetic::CheckIntegerDivisor(left, right);
            target = static_cast<T>(left % right);
        } else {
            using Common = std::common_type_t<T, U>;
            const Common left = static_cast<Common>(target);
            const Common right = static_cast<Common>(rhs);
            EntJoy::Arithmetic::CheckIntegerDivisor(left, right);
            target = static_cast<T>(left % right);
        }
    }
    else if constexpr (std::is_floating_point_v<T>)
        target = static_cast<T>(std::fmod(target, rhs));
    else
        target = static_cast<T>(target % rhs);
    return target;
}
inline simd_value<float> entjoy_simd_fmod(simd_value<float> a, simd_value<float> b) {
    float va[NSIMD_WIDTH], vb[NSIMD_WIDTH], vr[NSIMD_WIDTH];
    n_store_ps(va, a.v);
    n_store_ps(vb, b.v);
    for (int i = 0; i < NSIMD_WIDTH; i++)
        vr[i] = std::fmod(va[i], vb[i]);
    return simd_value<float>{ n_load_ps(vr) };
}
inline simd_value<float> operator%(simd_value<float> a, simd_value<float> b) {
    return entjoy_simd_fmod(a, b);
}
inline simd_value<float> operator%(simd_value<float> a, float b) {
    return entjoy_simd_fmod(a, simd_value<float>(b));
}
inline simd_value<float> operator%(float a, simd_value<float> b) {
    return entjoy_simd_fmod(simd_value<float>(a), b);
}

// ============================================================
// simd_value<int>
// ============================================================
namespace EntJoy::Simd::Scalar {
    template<typename Derived>
    struct IntValue : Value<Derived, int> {
        using Base = Value<Derived, int>;
        using Base::Base;
        using Base::operator=;
        using Base::v;

        static Derived sequence(int base) {
            int tmp[kMaxSimdWidth];
            for (int i = 0; i < kMaxSimdWidth; i++) tmp[i] = base + i;
            return Derived::load(tmp);
        }
        static Derived sequence(int base, int width) {
            int tmp[kMaxSimdWidth] = {0};
            for (int i = 0; i < width && i < kMaxSimdWidth; i++) tmp[i] = base + i;
            return Derived::load(tmp);
        }
        static Derived gather(const int* base, Derived idx) {
            return Derived{ n_gather_epi32(base, idx.v) };
        }
        static Derived gather(const int* base, Derived idx, simd_mask active) {
            int indices[NSIMD_WIDTH], values[NSIMD_WIDTH]{};
            idx.store(indices);
            unsigned bits = n_mask_to_bitmask(active.m);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                if (bits & (1u << i)) values[i] = base[indices[i]];
            return Derived::load(values);
        }

        friend Derived& operator&=(Derived& a, Derived b) { a.v = n_and_epi32(a.v, b.v); return a; }
        friend Derived& operator|=(Derived& a, Derived b) { a.v = n_or_epi32(a.v, b.v); return a; }
        Derived& operator^=(Derived other) { v = n_xor_epi32(v, other.v); return static_cast<Derived&>(*this); }
        friend Derived operator*(Derived a, unsigned int b) {
            return Derived{ n_mullo_epu32(a.v, n_set1_epi32(static_cast<int>(b))) };
        }
        friend Derived operator+(Derived a, unsigned int b) { return Derived{ n_add_epi32(a.v, n_set1_epi32(static_cast<int>(b))) }; }
        friend Derived operator-(Derived a, unsigned int b) { return Derived{ n_sub_epi32(a.v, n_set1_epi32(static_cast<int>(b))) }; }
        friend Derived operator%(Derived a, unsigned int b) {
            int la[NSIMD_WIDTH], lr[NSIMD_WIDTH];
            n_store_epi32(la, a.v);
            for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = (int)((unsigned int)la[i] % b);
            return Derived{ n_load_epi32(lr) };
        }

        friend simd_value<float> operator*(Derived a, float b) {
            return simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
        }
        friend simd_value<float> operator*(float a, Derived b) {
            return simd_value<float>{ n_mul_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
        }
        friend simd_value<float> operator+(Derived a, float b) {
            return simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
        }
        friend simd_value<float> operator+(float a, Derived b) {
            return simd_value<float>{ n_add_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
        }
        friend simd_value<float> operator-(Derived a, float b) {
            return simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
        }
        friend simd_value<float> operator-(float a, Derived b) {
            return simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
        }
        friend simd_value<float> operator/(Derived a, float b) {
            return simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.v), n_set1_ps(b)) };
        }
        friend simd_value<float> operator/(float a, Derived b) {
            return simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.v)) };
        }

        operator simd_value<float>() const { return simd_value<float>{ n_cvtepi32_ps(this->v) }; }

        friend Derived operator%(Derived a, Derived b) {
            int la[NSIMD_WIDTH], lb[NSIMD_WIDTH], lr[NSIMD_WIDTH];
            n_store_epi32(la, a.v); n_store_epi32(lb, b.v);
            for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] % lb[i];
            return Derived{ n_load_epi32(lr) };
        }
        friend Derived operator%(Derived a, int b) {
            int la[NSIMD_WIDTH], lr[NSIMD_WIDTH];
            n_store_epi32(la, a.v);
            for (int i = 0; i < NSIMD_WIDTH; i++) lr[i] = la[i] % b;
            return Derived{ n_load_epi32(lr) };
        }

        static Derived convert(Derived i) { return i; }
        static Derived convert(simd_value<float> f) { return Derived{ n_cvttps_epi32(f.v) }; }

        friend Derived min(Derived a, Derived b) { return Derived{ n_min_epi32(a.v, b.v) }; }
        friend Derived max(Derived a, Derived b) { return Derived{ n_max_epi32(a.v, b.v) }; }
    };
}

template<>
struct simd_value<int> : EntJoy::Simd::Scalar::IntValue<simd_value<int>> {
    using Base = EntJoy::Simd::Scalar::IntValue<simd_value<int>>;
    using Base::Base;
    using Base::operator=;
    simd_value() = default;
};

namespace EntJoy::Simd {
    inline simd_mask prefix_through_first(simd_mask mask) {
        unsigned bits = static_cast<unsigned>(n_mask_to_bitmask(mask.m));
        if (bits == 0) return mask;
        int first = 0;
        while ((bits & (1u << first)) == 0) ++first;
        return simd_value<int>::sequence(0) >= simd_value<int>(first);
    }

    inline simd_mask prefix_through_first_return(simd_mask returned) {
        unsigned bits = static_cast<unsigned>(n_mask_to_bitmask(returned.m));
        if (bits == 0) return simd_mask::from_bool(false);
        int first = 0;
        while ((bits & (1u << first)) == 0) ++first;
        return simd_value<int>::sequence(0) <= simd_value<int>(first);
    }
}

namespace EntJoy::Simd::Rules {
    template<>
    struct NativeMinMaxFor<int> {
        static simd_value<int> min(simd_value<int> a, simd_value<int> b) {
            return simd_value<int>{ n_min_epi32(a.v, b.v) };
        }
        static simd_value<int> max(simd_value<int> a, simd_value<int> b) {
            return simd_value<int>{ n_max_epi32(a.v, b.v) };
        }
    };

    template<typename T>
    struct HorizontalFor;

    template<>
    struct HorizontalFor<float> {
        static float min(simd_value<float> v) { return n_hmin_ps(v.v); }
        static float max(simd_value<float> v) { return n_hmax_ps(v.v); }
        static float sum(simd_value<float> v) { return n_hsum_ps(v.v); }
    };
    template<>
    struct HorizontalFor<int> {
        static int min(simd_value<int> v) { return n_hmin_epi32(v.v); }
        static int max(simd_value<int> v) { return n_hmax_epi32(v.v); }
        static int sum(simd_value<int> v) { return n_hsum_epi32(v.v); }
    };

    template<>
    struct ArithmeticFor<int> {
        static simd_value<int> neg(simd_value<int> a) { return simd_value<int>{ n_sub_epi32(n_set1_epi32(0), a.v) }; }
        static simd_value<int> add(simd_value<int> a, simd_value<int> b) { return simd_value<int>{ n_add_epi32(a.v, b.v) }; }
        static simd_value<int> sub(simd_value<int> a, simd_value<int> b) { return simd_value<int>{ n_sub_epi32(a.v, b.v) }; }
        static simd_value<int> mul(simd_value<int> a, simd_value<int> b) { return simd_value<int>{ n_mullo_epi32(a.v, b.v) }; }
        static simd_value<int> div(simd_value<int> a, simd_value<int> b) {
            int left[NSIMD_WIDTH], right[NSIMD_WIDTH], result[NSIMD_WIDTH];
            n_store_epi32(left, a.v);
            n_store_epi32(right, b.v);
            for (int i = 0; i < NSIMD_WIDTH; ++i) result[i] = left[i] / right[i];
            return simd_value<int>{ n_load_epi32(result) };
        }
    };

    template<>
    struct ComparisonFor<int> {
        static simd_mask lt(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_cmp_lt_epi32(a.v, b.v) }; }
        static simd_mask le(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_cmp_le_epi32(a.v, b.v) }; }
        static simd_mask gt(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_cmp_gt_epi32(a.v, b.v) }; }
        static simd_mask ge(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_cmp_ge_epi32(a.v, b.v) }; }
        static simd_mask eq(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_cmp_eq_epi32(a.v, b.v) }; }
        static simd_mask ne(simd_value<int> a, simd_value<int> b) { return simd_mask{ n_not_mask(n_cmp_eq_epi32(a.v, b.v)) }; }
    };
}

// ============================================================
// Type-specific SIMD operations: unsigned integer modulo
// ============================================================

inline simd_value<float> simd_convert_u32_to_float(simd_value<int> value) {
    int lanes[NSIMD_WIDTH];
    float converted[NSIMD_WIDTH];
    value.store(lanes);
    for (int i = 0; i < NSIMD_WIDTH; ++i)
        converted[i] = static_cast<float>(static_cast<unsigned int>(lanes[i]));
    return simd_value<float>::load(converted);
}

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

template<typename TField, typename TOut>
inline simd_value<TOut> entjoy_gather_field(const TField* base, simd_value<int> index, simd_mask active, int stride)
{
    static_assert((std::is_integral_v<TField> && std::is_integral_v<TOut>)
        || (std::is_floating_point_v<TField> && std::is_floating_point_v<TOut>));
    int indices[NSIMD_WIDTH];
    TOut values[NSIMD_WIDTH]{};
    index.store(indices);
    unsigned bits = n_mask_to_bitmask(active.m);
    const unsigned char* bytes = reinterpret_cast<const unsigned char*>(base);
    for (int i = 0; i < NSIMD_WIDTH; ++i)
    {
        if ((bits & (1u << i)) != 0)
        {
            TField value{};
            std::memcpy(&value, bytes + static_cast<size_t>(indices[i]) * static_cast<size_t>(stride), sizeof(TField));
            values[i] = static_cast<TOut>(value);
        }
    }
    return simd_value<TOut>::load(values);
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

namespace EntJoy::Simd::Components {
    template<typename T>
    struct ComponentLayout;

    // Component storage keeps x/y names for the two-component specializations.
    template<typename Lane, int Components>
    struct ComponentStorage {
        std::array<simd_value<Lane>, Components> values;

        simd_value<Lane>& operator[](int index) { return values[index]; }
        const simd_value<Lane>& operator[](int index) const { return values[index]; }
    };

    template<typename Lane>
    struct ComponentStorage<Lane, 2> {
        simd_value<Lane> x;
        simd_value<Lane> y;

        simd_value<Lane>& operator[](int index) { return index == 0 ? x : y; }
        const simd_value<Lane>& operator[](int index) const { return index == 0 ? x : y; }
    };

    template<typename Derived, typename Value, int Components>
    struct ComponentValue : ComponentStorage<typename ComponentLayout<Value>::Lane, Components> {
        using Rules = ComponentLayout<Value>;
        using Lane = typename Rules::Lane;
        using Storage = ComponentStorage<Lane, Components>;

        ComponentValue() = default;
        ComponentValue(const std::array<simd_value<Lane>, Components>& values) : Storage{} {
            for (int i = 0; i < Components; ++i) (*this)[i] = values[i];
        }
        ComponentValue(simd_value<Lane> first, simd_value<Lane> second) requires (Components == 2)
            : Storage{} {
            (*this)[0] = first;
            (*this)[1] = second;
        }
        ComponentValue(Value value) {
            for (int i = 0; i < Components; ++i)
                (*this)[i] = simd_value<Lane>::broadcast(Rules::component(value, i));
        }

        template<typename Function>
        static Derived combine(Derived a, Derived b, Function function) {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = function(a[i], b[i]);
            return Derived{ result };
        }
        template<typename Function>
        static Derived combineRight(Derived a, Lane b, Function function) {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = function(a[i], b);
            return Derived{ result };
        }
        template<typename Function>
        static Derived combineLeft(Lane a, Derived b, Function function) {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = function(a, b[i]);
            return Derived{ result };
        }

        static Derived broadcast(Value value) { return Derived{ value }; }
        static Derived gather(const Value* base, simd_value<int> index) {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = Rules::gather(base, index, i);
            return Derived{ result };
        }
        static Derived gather(const Value* base, simd_value<int> index, simd_mask active) {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = Rules::gather(base, index, i, active);
            return Derived{ result };
        }

        Derived floor() const {
            std::array<simd_value<Lane>, Components> result;
            for (int i = 0; i < Components; ++i) result[i] = Rules::floor((*this)[i]);
            return Derived{ result };
        }

        friend Derived operator+(Derived a, Derived b) { return combine(a, b, [](auto x, auto y) { return x + y; }); }
        friend Derived operator-(Derived a, Derived b) { return combine(a, b, [](auto x, auto y) { return x - y; }); }
        friend Derived operator*(Derived a, Derived b) { return combine(a, b, [](auto x, auto y) { return x * y; }); }
        friend Derived operator/(Derived a, Derived b) { return combine(a, b, [](auto x, auto y) { return x / y; }); }
        friend Derived operator+(Derived a, Lane b) { return combineRight(a, b, [](auto x, auto y) { return x + y; }); }
        friend Derived operator-(Derived a, Lane b) { return combineRight(a, b, [](auto x, auto y) { return x - y; }); }
        friend Derived operator*(Derived a, Lane b) { return combineRight(a, b, [](auto x, auto y) { return x * y; }); }
        friend Derived operator/(Derived a, Lane b) { return combineRight(a, b, [](auto x, auto y) { return x / y; }); }
        friend Derived operator+(Lane a, Derived b) { return combineLeft(a, b, [](auto x, auto y) { return x + y; }); }
        friend Derived operator-(Lane a, Derived b) { return combineLeft(a, b, [](auto x, auto y) { return x - y; }); }
        friend Derived operator*(Lane a, Derived b) { return combineLeft(a, b, [](auto x, auto y) { return x * y; }); }
        friend Derived operator/(Lane a, Derived b) { return combineLeft(a, b, [](auto x, auto y) { return x / y; }); }
    };
}

template<typename T>
struct simd_value : EntJoy::Simd::Components::ComponentValue<
    simd_value<T>, T, EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount> {
    using Base = EntJoy::Simd::Components::ComponentValue<
        simd_value<T>, T, EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount>;
    using Rules = EntJoy::Simd::Components::ComponentLayout<T>;
    using Base::Base;
    simd_value() = default;

    template<typename From>
    static simd_value convert(simd_value<From> value) {
        std::array<simd_value<typename Rules::Lane>, Rules::ComponentCount> result;
        for (int i = 0; i < Rules::ComponentCount; ++i) result[i] = Rules::convert(value[i], i);
        return simd_value{ result };
    }
};

namespace EntJoy::Simd::Components {
    template<>
    struct ComponentLayout<EntJoy::Mathematics::float2> {
        using Lane = float;
        static constexpr int ComponentCount = 2;
        static float component(EntJoy::Mathematics::float2 value, int index) {
            return index == 0 ? value.x : value.y;
        }
        static simd_value<float> gather(const EntJoy::Mathematics::float2* base,
            simd_value<int> index, int component) {
            return component == 0 ? simd_value<float>::gathf(base, index.v)
                                  : simd_value<float>::gathfy(base, index.v);
        }
        static simd_value<float> gather(const EntJoy::Mathematics::float2* base,
            simd_value<int> index, int component, simd_mask active) {
            int indices[NSIMD_WIDTH]; float values[NSIMD_WIDTH]{};
            index.store(indices);
            unsigned bits = n_mask_to_bitmask(active.m);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                if (bits & (1u << i))
                    values[i] = component == 0 ? base[indices[i]].x : base[indices[i]].y;
            return simd_value<float>::load(values);
        }
        static simd_value<float> floor(simd_value<float> value) { return value.floor(); }
        static simd_value<float> div(simd_value<float> a, simd_value<float> b) { return a / b; }
        static simd_value<float> convert(simd_value<float> value, int) { return value; }
    };

    template<>
    struct ComponentLayout<EntJoy::Mathematics::int2> {
        using Lane = int;
        static constexpr int ComponentCount = 2;
        static int component(EntJoy::Mathematics::int2 value, int index) {
            return index == 0 ? value.x : value.y;
        }
        static simd_value<int> gather(const EntJoy::Mathematics::int2* base,
            simd_value<int> index, int component) {
#if defined(NSIMD_AVX2)
            return simd_value<int>{ _mm256_castps_si256(_mm256_i32gather_ps(
                reinterpret_cast<const float*>(base) + component, index.v, 8)) };
#else
            int indices[NSIMD_WIDTH];
            int values[NSIMD_WIDTH];
            index.store(indices);
            const int* componentBase = reinterpret_cast<const int*>(base) + component;
            for (int i = 0; i < NSIMD_WIDTH; ++i) values[i] = componentBase[indices[i] * 2];
            return simd_value<int>::load(values);
#endif
        }
        static simd_value<int> gather(const EntJoy::Mathematics::int2* base,
            simd_value<int> index, int component, simd_mask active) {
            int indices[NSIMD_WIDTH], values[NSIMD_WIDTH]{};
            index.store(indices);
            unsigned bits = n_mask_to_bitmask(active.m);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                if (bits & (1u << i))
                    values[i] = component == 0 ? base[indices[i]].x : base[indices[i]].y;
            return simd_value<int>::load(values);
        }
        static simd_value<int> div(simd_value<int> a, simd_value<int> b) { return a / b; }
        static simd_value<int> convert(simd_value<float> value, int) { return simd_value<int>::convert(value); }
    };
}

// Type-specific mixed operators stay templates so scalar values do not convert into a
// simd_value candidate and compete with the scalar type's own operators.
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator+(simd_value<T> a, int b) { return { a.x + b, a.y + b }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator-(simd_value<T> a, int b) { return { a.x - b, a.y - b }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator*(simd_value<T> a, int b) { return { a.x * b, a.y * b }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator/(simd_value<T> a, int b) { return { a.x / b, a.y / b }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator+(int a, simd_value<T> b) { return { a + b.x, a + b.y }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator-(int a, simd_value<T> b) { return { a - b.x, a - b.y }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator*(int a, simd_value<T> b) { return { a * b.x, a * b.y }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<T> operator/(int a, simd_value<T> b) { return { a / b.x, a / b.y }; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<float> operator-(simd_value<float> a, T b) { return a - b.x; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<float> operator+(simd_value<float> a, T b) { return a + b.x; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::float2>
inline simd_value<float> operator*(simd_value<float> a, T b) { return a * b.x; }

template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<T> operator*(simd_value<T> a, unsigned int b) {
    return { a.x * static_cast<int>(b), a.y * static_cast<int>(b) };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<T> operator*(unsigned int b, simd_value<T> a) { return a * b; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator*(simd_value<T> a, float b) {
    return { simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
             simd_value<float>{ n_mul_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) } };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator*(float a, simd_value<T> b) { return b * a; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator+(simd_value<T> a, float b) {
    return { simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
             simd_value<float>{ n_add_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) } };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator+(float a, simd_value<T> b) { return b + a; }
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator-(simd_value<T> a, float b) {
    return { simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
             simd_value<float>{ n_sub_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) } };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator-(float a, simd_value<T> b) {
    return { simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.x.v)) },
             simd_value<float>{ n_sub_ps(n_set1_ps(a), n_cvtepi32_ps(b.y.v)) } };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator/(simd_value<T> a, float b) {
    return { simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.x.v), n_set1_ps(b)) },
             simd_value<float>{ n_div_ps(n_cvtepi32_ps(a.y.v), n_set1_ps(b)) } };
}
template<typename T> requires std::is_same_v<T, EntJoy::Mathematics::int2>
inline simd_value<EntJoy::Mathematics::float2> operator/(float a, simd_value<T> b) {
    return { simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.x.v)) },
             simd_value<float>{ n_div_ps(n_set1_ps(a), n_cvtepi32_ps(b.y.v)) } };
}
// ============================================================
// Global SIMD operations
// ============================================================
namespace EntJoy::Simd::Rules {
    template<typename T>
    struct SelectFor;

    template<>
    struct SelectFor<float> {
        static simd_value<float> select(simd_value<float> f, simd_value<float> t, simd_mask m) {
            return simd_value<float>{ n_blend_ps(f.v, t.v, m.m) };
        }
    };
    template<>
    struct SelectFor<int> {
        static simd_value<int> select(simd_value<int> f, simd_value<int> t, simd_mask m) {
            return simd_value<int>{ n_blend_epi32(f.v, t.v, m.m) };
        }
    };
}

// Unsigned int comparisons use the sign-flipped signed ordering of the same bit patterns.
inline simd_mask simd_lt_u32(simd_value<int> a, simd_value<int> b) {
    return (a ^ 0x80000000u) < (b ^ 0x80000000u);
}
inline simd_mask simd_le_u32(simd_value<int> a, simd_value<int> b) {
    return (a ^ 0x80000000u) <= (b ^ 0x80000000u);
}
inline simd_mask simd_gt_u32(simd_value<int> a, simd_value<int> b) {
    return (a ^ 0x80000000u) > (b ^ 0x80000000u);
}
inline simd_mask simd_ge_u32(simd_value<int> a, simd_value<int> b) {
    return (a ^ 0x80000000u) >= (b ^ 0x80000000u);
}

#include "SimdDouble.h"

template<typename F, typename... Args>
inline auto map_simd_float(F function, Args... args)
{
    struct Lanes {
        float data[NSIMD_WIDTH];
        explicit Lanes(simd_value<float> value) { value.store(data); }
    };
    auto inputs = std::tuple{Lanes(args)...};
    auto evaluate = [&](int lane) {
        return std::apply([&](const auto&... input) { return function(input.data[lane]...); }, inputs);
    };
    if constexpr (std::is_same_v<decltype(evaluate(0)), bool>) {
        unsigned bits = 0;
        for (int lane = 0; lane < NSIMD_WIDTH; ++lane)
            if (evaluate(lane)) bits |= 1u << lane;
        return simd_mask_from_bits(bits);
    } else {
        float values[NSIMD_WIDTH];
        for (int lane = 0; lane < NSIMD_WIDTH; ++lane) values[lane] = evaluate(lane);
        return simd_value<float>::load(values);
    }
}

template<typename T>
inline simd_value<T> blend(simd_value<T> f, simd_value<T> t, simd_mask m) {
    if constexpr (requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }) {
        using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
        std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
        for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = blend(f[i], t[i], m);
        return simd_value<T>{ result };
    } else {
        return EntJoy::Simd::Rules::SelectFor<T>::select(f, t, m);
    }
}
template<typename T>
inline simd_value<T> blend(simd_value<T> f, T t, simd_mask m) {
    return blend(f, simd_value<T>::broadcast(t), m);
}
template<typename T>
inline simd_value<T> blend(T f, simd_value<T> t, simd_mask m) {
    return blend(simd_value<T>::broadcast(f), t, m);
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
template<typename T> requires requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }
static inline simd_value<T> simd_div_u32(simd_value<T> a, simd_value<T> b) {
    using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
    std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
    for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = simd_div_u32(a[i], b[i]);
    return simd_value<T>{ result };
}
template<typename T> requires requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }
static inline simd_value<T> simd_div_u32(simd_value<T> a, unsigned int b) {
    using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
    std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
    for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = simd_div_u32(a[i], b);
    return simd_value<T>{ result };
}
template<typename T> requires requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }
static inline simd_value<T> simd_mod_u32(simd_value<T> a, simd_value<T> b) {
    using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
    std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
    for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = simd_mod_u32(a[i], b[i]);
    return simd_value<T>{ result };
}
template<typename T> requires requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }
static inline simd_value<T> simd_mod_u32(simd_value<T> a, unsigned int b) {
    using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
    std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
    for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = simd_mod_u32(a[i], b);
    return simd_value<T>{ result };
}
template<typename T> requires requires { EntJoy::Simd::Components::ComponentLayout<T>::ComponentCount; }
static inline simd_value<T> simd_shr_u32(simd_value<T> a, int shift) {
    using Shape = EntJoy::Simd::Components::ComponentLayout<T>;
    std::array<simd_value<typename Shape::Lane>, Shape::ComponentCount> result;
    for (int i = 0; i < Shape::ComponentCount; ++i) result[i] = simd_shr_u32(a[i], shift);
    return simd_value<T>{ result };
}
static inline EntJoy::Mathematics::int2 simd_div_u32(EntJoy::Mathematics::int2 a, EntJoy::Mathematics::int2 b) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x / (unsigned int)b.x),
        (int)((unsigned int)a.y / (unsigned int)b.y));
}
static inline EntJoy::Mathematics::int2 simd_mod_u32(EntJoy::Mathematics::int2 a, EntJoy::Mathematics::int2 b) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x % (unsigned int)b.x),
        (int)((unsigned int)a.y % (unsigned int)b.y));
}
static inline EntJoy::Mathematics::int2 simd_shr_u32(EntJoy::Mathematics::int2 a, int shift) {
    return EntJoy::Mathematics::int2(
        (int)((unsigned int)a.x >> (shift & 31)),
        (int)((unsigned int)a.y >> (shift & 31)));
}

template<typename T> static inline auto hmin(simd_value<T> v) {
    return EntJoy::Simd::Rules::HorizontalFor<T>::min(v);
}
template<typename T> static inline auto hmax(simd_value<T> v) {
    return EntJoy::Simd::Rules::HorizontalFor<T>::max(v);
}
template<typename T> static inline auto hsum(simd_value<T> v) {
    return EntJoy::Simd::Rules::HorizontalFor<T>::sum(v);
}
static inline int hmin_idx(simd_value<float> val, simd_value<int> idx) { return n_hmin_idx(val.v, idx.v); }

// 向量数学入口（ADL 目标，供 AutoSIMD 生成的代码按名调用）
// Native SIMD values use the Fastest math kernels by default.
#include <cmath>
static inline simd_value<float> sin(simd_value<float> v)   { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::sin(v.v) }; }
static inline simd_value<float> cos(simd_value<float> v)   { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::cos(v.v) }; }
static inline simd_value<float> tan(simd_value<float> v)   { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::tan(v.v) }; }
static inline simd_value<float> asin(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::asin(v.v) }; }
static inline simd_value<float> acos(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::acos(v.v) }; }
static inline simd_value<float> atan(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::atan(v.v) }; }
static inline simd_value<float> sinh(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::sinh(v.v) }; }
static inline simd_value<float> cosh(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::cosh(v.v) }; }
static inline simd_value<float> tanh(simd_value<float> v)  { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::tanh(v.v) }; }
static inline simd_value<float> exp(simd_value<float> v)   { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::exp(v.v) }; }
static inline simd_value<float> log(simd_value<float> v)   { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::log(v.v) }; }
static inline simd_value<float> log10(simd_value<float> v) { return simd_value<float>{ EntJoy::Mathematics::Simd::Fastest::log10(v.v) }; }

// SIMD element-wise min/max (named to avoid Windows min/max macro conflict)
template<typename T>
static inline simd_value<T> simd_max(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::NativeMinMaxFor<T>::max(a, b);
}
template<typename T>
static inline simd_value<T> simd_min(simd_value<T> a, simd_value<T> b) {
    return EntJoy::Simd::Rules::NativeMinMaxFor<T>::min(a, b);
}

namespace EntJoy::Mathematics {
    template<typename T>
    inline simd_value<T> clampOrdered(simd_value<T> x, simd_value<T> lo, simd_value<T> hi) {
        if ((lo > hi).any_true())
            throw ExecutionError{ ExecutionErrorKind::Argument, "Minimum cannot be greater than maximum." };
        return blend(blend(x, hi, x > hi), lo, x < lo);
    }

    inline simd_value<int> sign(simd_value<float> value) {
        const simd_value<float> zero = simd_value<float>(0.0f);
        return blend(blend(simd_value<int>(0), simd_value<int>(1), value > zero),
                     simd_value<int>(-1), value < zero);
    }

    inline simd_value<int> sign(simd_value<double> value) {
        const simd_value<double> zero = simd_value<double>(0.0);
        return blend(blend(simd_value<int>(0), simd_value<int>(1), value > zero),
                     simd_value<int>(-1), value < zero);
    }

    inline simd_value<float> roundMode(simd_value<float> value, int mode) {
        switch (mode) {
            case 1: {
                auto sign = n_and_epi32(std::bit_cast<n_int>(value.v), n_set1_epi32(INT32_MIN));
                auto step = std::bit_cast<n_float>(n_or_epi32(sign, n_set1_epi32(0x3effffff)));
                return (value + simd_value<float>{ step }).trunc();
            }
            case 2: return value.trunc();
            case 3: return value.floor();
            case 4: return value.ceil();
            case 0: return value.round();
            default: throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
        }
    }

    inline simd_value<float> roundDigitsMode(simd_value<float> value, int digits, int mode) {
        if (digits < 0 || digits > 6)
            throw ExecutionError{ ExecutionErrorKind::Digits, "Rounding digits are out of range." };
        if (mode < 0 || mode > 4)
            throw ExecutionError{ ExecutionErrorKind::RoundingMode, "Invalid midpoint rounding mode." };
        static constexpr float powers[] = { 1e0f, 1e1f, 1e2f, 1e3f, 1e4f, 1e5f, 1e6f };
        float power = powers[digits];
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

    namespace Implementation {
        inline n_double widenedLength(n_double x, n_double y) {
            return n_sqrt_pd(n_add_pd(n_mul_pd(x, x), n_mul_pd(y, y)));
        }
    }

    inline simd_value<float> length(simd_value<float2> v) {
        auto lower = Implementation::widenedLength(n_widen_ps<false>(v.x.v), n_widen_ps<false>(v.y.v));
        auto upper = Implementation::widenedLength(n_widen_ps<true>(v.x.v), n_widen_ps<true>(v.y.v));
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
        auto inverseLo = n_div_pd(one, Implementation::widenedLength(xLo, yLo));
        auto inverseHi = n_div_pd(one, Implementation::widenedLength(xHi, yHi));
        auto unitX = simd_value<float>{ n_narrow_pd(n_mul_pd(xLo, inverseLo), n_mul_pd(xHi, inverseHi)) };
        auto unitY = simd_value<float>{ n_narrow_pd(n_mul_pd(yLo, inverseLo), n_mul_pd(yHi, inverseHi)) };
        auto zero = simd_value<float>(0.f);
        return { blend(zero, unitX, valid), blend(zero, unitY, valid) };
    }

    namespace Implementation {
        inline simd_mask negativeMask(simd_value<float> value) {
            return simd_mask{ n_cmp_lt_epi32(std::bit_cast<n_int>(value.v), n_set1_epi32(0)) };
        }

        inline simd_value<float> minimumValue(simd_value<float> a, simd_value<float> b) {
            auto unequal = a != b;
            auto notNaN = ~simd_mask{ n_is_nan_ps(a.v) };
            auto unequalValue = blend(b, a, a < b);
            unequalValue = blend(a, unequalValue, notNaN);
            auto equalValue = blend(b, a, negativeMask(a));
            return blend(equalValue, unequalValue, unequal);
        }

        inline simd_value<float> maximumValue(simd_value<float> a, simd_value<float> b) {
            auto unequal = a != b;
            auto notNaN = ~simd_mask{ n_is_nan_ps(a.v) };
            auto unequalValue = blend(b, a, b < a);
            unequalValue = blend(a, unequalValue, notNaN);
            auto equalValue = blend(b, a, negativeMask(b));
            return blend(equalValue, unequalValue, unequal);
        }

        template<typename T>
        struct MinMaxFor;

        template<>
        struct MinMaxFor<float> {
            static simd_value<float> min(simd_value<float> a, simd_value<float> b) { return minimumValue(a, b); }
            static simd_value<float> max(simd_value<float> a, simd_value<float> b) { return maximumValue(a, b); }
        };

        template<>
        struct MinMaxFor<int> {
            static simd_value<int> min(simd_value<int> a, simd_value<int> b) { return simd_min(a, b); }
            static simd_value<int> max(simd_value<int> a, simd_value<int> b) { return simd_max(a, b); }
        };
    }

    template<typename T> inline simd_value<T> min(simd_value<T> a, simd_value<T> b) {
        return Implementation::MinMaxFor<T>::min(a, b);
    }
    template<typename T> inline simd_value<T> max(simd_value<T> a, simd_value<T> b) {
        return Implementation::MinMaxFor<T>::max(a, b);
    }
    template<typename T> inline simd_value<T> min(simd_value<T> a, T b) {
        return min(a, simd_value<T>::broadcast(b));
    }
    template<typename T> inline simd_value<T> max(simd_value<T> a, T b) {
        return max(a, simd_value<T>::broadcast(b));
    }
    template<typename T> inline simd_value<T> min(T a, simd_value<T> b) {
        return min(simd_value<T>::broadcast(a), b);
    }
    template<typename T> inline simd_value<T> max(T a, simd_value<T> b) {
        return max(simd_value<T>::broadcast(a), b);
    }
    inline simd_value<float> minIeeeF(simd_value<float> a, simd_value<float> b) {
        return Implementation::minimumValue(a, b);
    }
    inline simd_value<float> maxIeeeF(simd_value<float> a, simd_value<float> b) {
        return Implementation::maximumValue(a, b);
    }

    namespace Implementation {
        template<>
        struct MinMaxFor<int2> {
            static simd_value<int2> min(simd_value<int2> a, simd_value<int2> b) {
                return { EntJoy::Mathematics::min(a.x, b.x), EntJoy::Mathematics::min(a.y, b.y) };
            }
            static simd_value<int2> max(simd_value<int2> a, simd_value<int2> b) {
                return { EntJoy::Mathematics::max(a.x, b.x), EntJoy::Mathematics::max(a.y, b.y) };
            }
        };
        template<>
        struct MinMaxFor<float2> {
            static simd_value<float2> min(simd_value<float2> a, simd_value<float2> b) {
                return { minIeeeF(a.x, b.x), minIeeeF(a.y, b.y) };
            }
            static simd_value<float2> max(simd_value<float2> a, simd_value<float2> b) {
                return { maxIeeeF(a.x, b.x), maxIeeeF(a.y, b.y) };
            }
        };
    }

    namespace Implementation {
        // 极值归约把初始值复制到各 lane；尾部与水平合并继续使用精确 .NET 极值语义。
        template<bool Minimum, typename T>
        inline T extremumValue(T a, T b) {
            if constexpr (std::is_same_v<T, float2> || std::is_same_v<T, int2>)
                return Minimum ? Mathematics::min(a, b) : Mathematics::max(a, b);
            else
                return Minimum ? minimumValue(a, b) : maximumValue(a, b);
        }

        // 一个类型的极值归约只需要描述 lane 类型、每元素 lane 数、装载和拆分方式。
        template<typename T>
        struct ExtremumFor {
            static constexpr bool vectorizable = false;
        };

        template<>
        struct ExtremumFor<float> {
            using Lane = float;
            static constexpr bool vectorizable = true;
            static constexpr int lanesPerValue = 1;
            static simd_value<Lane> load(const float* values, int index) {
                return simd_value<Lane>::load(values + index);
            }
            static void fillInitial(float value, Lane* lanes) {
                for (int lane = 0; lane < NSIMD_WIDTH; ++lane) lanes[lane] = value;
            }
            static float laneValue(const Lane* lanes, int lane) { return lanes[lane]; }
        };

        template<>
        struct ExtremumFor<int> {
            using Lane = int;
            static constexpr bool vectorizable = true;
            static constexpr int lanesPerValue = 1;
            static simd_value<Lane> load(const int* values, int index) {
                return simd_value<Lane>::load(values + index);
            }
            static void fillInitial(int value, Lane* lanes) {
                for (int lane = 0; lane < NSIMD_WIDTH; ++lane) lanes[lane] = value;
            }
            static int laneValue(const Lane* lanes, int lane) { return lanes[lane]; }
        };

        template<>
        struct ExtremumFor<float2> {
            using Lane = float;
            static constexpr bool vectorizable = true;
            static constexpr int lanesPerValue = 2;
            static simd_value<Lane> load(const float2* values, int index) {
                return simd_value<Lane>::load(reinterpret_cast<const float*>(values + index));
            }
            static void fillInitial(float2 value, Lane* lanes) {
                for (int lane = 0; lane < NSIMD_WIDTH; lane += 2) {
                    lanes[lane] = value.x;
                    lanes[lane + 1] = value.y;
                }
            }
            static float2 laneValue(const Lane* lanes, int lane) {
                return float2(lanes[lane], lanes[lane + 1]);
            }
        };

        template<>
        struct ExtremumFor<int2> {
            using Lane = int;
            static constexpr bool vectorizable = true;
            static constexpr int lanesPerValue = 2;
            static simd_value<Lane> load(const int2* values, int index) {
                return simd_value<Lane>::load(reinterpret_cast<const int*>(values + index));
            }
            static void fillInitial(int2 value, Lane* lanes) {
                for (int lane = 0; lane < NSIMD_WIDTH; lane += 2) {
                    lanes[lane] = value.x;
                    lanes[lane + 1] = value.y;
                }
            }
            static int2 laneValue(const Lane* lanes, int lane) {
                return int2(lanes[lane], lanes[lane + 1]);
            }
        };

        // 向量归约保持逐轮极值语义：有多个 NaN 时仍返回原顺序中的第一个 NaN。
        template<typename T>
        inline T firstNaNResult(const T* values, int start, int bound, T initial, T result) {
            if constexpr (std::is_same_v<T, float2>) {
                float x = result.x;
                float y = result.y;
                bool needX = x != x && initial.x == initial.x;
                bool needY = y != y && initial.y == initial.y;
                if (needX || needY) {
                    for (int index = start; index < bound && (needX || needY); ++index) {
                        if (needX && values[index].x != values[index].x) {
                            x = values[index].x;
                            needX = false;
                        }
                        if (needY && values[index].y != values[index].y) {
                            y = values[index].y;
                            needY = false;
                        }
                    }
                }
                return float2(x, y);
            } else if constexpr (std::is_same_v<T, int2>) {
                return result;
            } else {
                if (result == result || initial != initial) return result;
                for (int index = start; index < bound; ++index)
                    if (values[index] != values[index]) return values[index];
                return result;
            }
        }

        template<bool Minimum, typename T>
        inline T reduceExtremum(const T* values, int start, int bound, T result) {
            if (bound <= start) return result;
            T initial = result;
            using Rules = ExtremumFor<T>;
            int index = start;
            if constexpr (Rules::vectorizable) {
                if constexpr (NSIMD_WIDTH >= Rules::lanesPerValue) {
                    using Lane = typename Rules::Lane;
                    constexpr int laneCount = Rules::lanesPerValue;
                    constexpr int valuesPerVector = NSIMD_WIDTH / laneCount;
                    long long span = static_cast<long long>(bound) - start;
                    if (span >= valuesPerVector) {
                        Lane initialLanes[NSIMD_WIDTH];
                        Rules::fillInitial(result, initialLanes);
                        auto accumulator = simd_value<Lane>::load(initialLanes);
                        int vectorEnd = bound - static_cast<int>(span % valuesPerVector);
                        for (; index < vectorEnd; index += valuesPerVector) {
                            auto value = Rules::load(values, index);
                            accumulator = Minimum ? Mathematics::min(accumulator, value)
                                                  : Mathematics::max(accumulator, value);
                        }
                        Lane lanes[NSIMD_WIDTH];
                        accumulator.store(lanes);
                        for (int lane = 0; lane < NSIMD_WIDTH; lane += laneCount)
                            result = extremumValue<Minimum>(result, Rules::laneValue(lanes, lane));
                    }
                }
            }
            for (; index < bound; ++index)
                result = extremumValue<Minimum>(result, values[index]);
            return firstNaNResult(values, start, bound, initial, result);
        }

        template<typename T>
        inline void reduceMinMax(const T* values, int start, int bound, T& minimum, T& maximum) {
            if (bound <= start) return;
            T initialMinimum = minimum;
            T initialMaximum = maximum;
            using Rules = ExtremumFor<T>;
            int index = start;
            if constexpr (Rules::vectorizable) {
                if constexpr (NSIMD_WIDTH >= Rules::lanesPerValue) {
                    using Lane = typename Rules::Lane;
                    constexpr int laneCount = Rules::lanesPerValue;
                    constexpr int valuesPerVector = NSIMD_WIDTH / laneCount;
                    long long span = static_cast<long long>(bound) - start;
                    if (span >= valuesPerVector) {
                        Lane minInitial[NSIMD_WIDTH], maxInitial[NSIMD_WIDTH];
                        Rules::fillInitial(minimum, minInitial);
                        Rules::fillInitial(maximum, maxInitial);
                        auto low = simd_value<Lane>::load(minInitial);
                        auto high = simd_value<Lane>::load(maxInitial);
                        int vectorEnd = bound - static_cast<int>(span % valuesPerVector);
                        for (; index < vectorEnd; index += valuesPerVector) {
                            auto value = Rules::load(values, index);
                            low = Mathematics::min(low, value);
                            high = Mathematics::max(high, value);
                        }
                        Lane lowLanes[NSIMD_WIDTH], highLanes[NSIMD_WIDTH];
                        low.store(lowLanes);
                        high.store(highLanes);
                        for (int lane = 0; lane < NSIMD_WIDTH; lane += laneCount) {
                            minimum = extremumValue<true>(minimum, Rules::laneValue(lowLanes, lane));
                            maximum = extremumValue<false>(maximum, Rules::laneValue(highLanes, lane));
                        }
                    }
                }
            }
            for (; index < bound; ++index) {
                minimum = extremumValue<true>(minimum, values[index]);
                maximum = extremumValue<false>(maximum, values[index]);
            }
            minimum = firstNaNResult(values, start, bound, initialMinimum, minimum);
            maximum = firstNaNResult(values, start, bound, initialMaximum, maximum);
        }
        // C# unchecked int 累加按 unsigned 回绕；跨 lane 合并保持同一加法语义。
        inline int reduceIntegerSum(const int* values, int start, int bound, int result) {
            unsigned sum = static_cast<unsigned>(result);
            int index = start;
            long long span = static_cast<long long>(bound) - start;
            constexpr int width = NSIMD_WIDTH;
            if (span >= width) {
                auto accumulator = simd_value<int>::broadcast(0);
                int vectorEnd = bound - static_cast<int>(span % width);
                for (; index < vectorEnd; index += width) {
                    auto value = simd_value<int>::load(values + index);
                    accumulator = accumulator + value;
                }
                int lanes[width];
                accumulator.store(lanes);
                for (int lane = 0; lane < width; ++lane)
                    sum += static_cast<unsigned>(lanes[lane]);
            }
            for (; index < bound; ++index)
                sum += static_cast<unsigned>(values[index]);
            return static_cast<int>(sum);
        }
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
        return { Implementation::absWrapping(v.x.v), Implementation::absWrapping(v.y.v) };
#else
        return { simd_max(v.x, -v.x), simd_max(v.y, -v.y) };
#endif
    }
    inline simd_value<int> abs(simd_value<int> v) {
        return simd_max(v, simd_value<int>(0) - v);
    }
    inline simd_value<float> floor(simd_value<float> v) { return v.floor(); }
    inline simd_value<float2> floor(simd_value<float2> v) { return v.floor(); }
    inline simd_value<float> ceil(simd_value<float> v) { return v.ceil(); }
    inline simd_value<float2> ceil(simd_value<float2> v) { return { v.x.ceil(), v.y.ceil() }; }
    inline simd_value<float2> lerp(simd_value<float2> a, simd_value<float2> b, simd_value<float> t) {
        return { a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t };
    }
    inline simd_value<double> abs(simd_value<double> v) {
        return map_simd_double([](double x) { return std::fabs(x); }, v);
    }
    inline simd_mask isNaN(simd_value<float> v) { return simd_mask{ n_is_nan_ps(v.v) }; }
    inline simd_mask isNaN(simd_value<double> v) {
        return map_simd_double([](double x) { return std::isnan(x); }, v);
    }
    inline simd_mask isInfinity(simd_value<float> v) {
        return simd_value<float>{ n_fabs_ps(v.v) } == INFINITY;
    }
    inline simd_mask isInfinity(simd_value<double> v) {
        return map_simd_double([](double x) { return std::isinf(x); }, v);
    }
    inline simd_value<float> logBase(simd_value<float> value, simd_value<float> base) {
        return simd_value<float>{ EntJoy::Mathematics::Simd::map_lanes<&EntJoy::Mathematics::logBase<float>>(value.v, base.v) };
    }
    inline simd_value<double> logBase(simd_value<double> value, simd_value<double> base) {
        return map_simd_double([](double x, double y) { return EntJoy::Mathematics::logBase<double>(x, y); }, value, base);
    }
}
