#pragma once

// The job's index and mask have 32-bit lanes. Two double registers keep the
// same lane numbering for a double value, including in mixed-type jobs.
namespace EntJoy::Simd::Scalar {
    template<typename Derived>
    struct DoubleValue : Value<Derived, double> {
        using Base = Value<Derived, double>;
        using Base::Base;
        using Base::operator=;

        static Derived from_float(simd_value<float> value) {
            return Derived{ n_widen_ps<false>(value.v), n_widen_ps<true>(value.v) };
        }
        simd_value<float> to_float() const { return simd_value<float>{ n_narrow_pd(this->v.lower, this->v.high()) }; }

        template<typename T>
        static Derived from_int(simd_value<int> value) {
            int lanes[NSIMD_WIDTH];
            double values[NSIMD_WIDTH];
            value.store(lanes);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                values[i] = static_cast<double>(static_cast<T>(lanes[i]));
            return Derived::load(values);
        }

        template<typename T>
        simd_value<int> to_int() const {
            double values[NSIMD_WIDTH];
            int lanes[NSIMD_WIDTH];
            this->store(values);
            for (int i = 0; i < NSIMD_WIDTH; ++i) {
                double value = std::trunc(values[i]);
                if (value >= std::numeric_limits<T>::lowest() && value <= std::numeric_limits<T>::max())
                    lanes[i] = static_cast<int>(static_cast<T>(value));
                else
                    lanes[i] = std::numeric_limits<int>::min();
            }
            return simd_value<int>::load(lanes);
        }

        template<typename T, typename Read>
        static Derived gather(const T* input, simd_value<int> index, simd_mask active, Read read) {
            int indices[NSIMD_WIDTH];
            double values[NSIMD_WIDTH]{};
            index.store(indices);
            unsigned bits = n_mask_to_bitmask(active.m);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                if (bits & (1u << i)) values[i] = read(input[indices[i]]);
            return Derived::load(values);
        }
        static Derived gather(const double* input, simd_value<int> index, simd_mask active) {
            return gather(input, index, active, [](double value) { return value; });
        }

        template<typename T, typename Write>
        void scatter(T* output, simd_value<int> index, simd_mask active, Write write) const {
            int indices[NSIMD_WIDTH];
            double values[NSIMD_WIDTH];
            index.store(indices);
            this->store(values);
            unsigned bits = n_mask_to_bitmask(active.m);
            for (int i = 0; i < NSIMD_WIDTH; ++i)
                if (bits & (1u << i)) write(output[indices[i]], values[i]);
        }
        Derived sqrt() const { return Derived{ n_sqrt_pd(this->v.lower), n_sqrt_pd(this->v.high()) }; }
    };
}

template<>
struct simd_value<double> : EntJoy::Simd::Scalar::DoubleValue<simd_value<double>> {
    using Base = EntJoy::Simd::Scalar::DoubleValue<simd_value<double>>;
    using Register = typename Base::Register;
    using Base::Base;
    using Base::operator=;
    simd_value() = default;
    simd_value(n_double lo, n_double hi) : Base(Register(lo, hi)) {}
    n_double high() const { return this->v.high(); }
};

namespace EntJoy::Simd::Rules {
    template<>
    struct ArithmeticFor<double> {
        static simd_value<double> neg(simd_value<double> a) {
            return { n_neg_pd(a.v.lower), n_neg_pd(a.v.high()) };
        }
        static simd_value<double> add(simd_value<double> a, simd_value<double> b) {
            return { n_add_pd(a.v.lower, b.v.lower), n_add_pd(a.v.high(), b.v.high()) };
        }
        static simd_value<double> sub(simd_value<double> a, simd_value<double> b) {
            return { n_sub_pd(a.v.lower, b.v.lower), n_sub_pd(a.v.high(), b.v.high()) };
        }
        static simd_value<double> mul(simd_value<double> a, simd_value<double> b) {
            return { n_mul_pd(a.v.lower, b.v.lower), n_mul_pd(a.v.high(), b.v.high()) };
        }
        static simd_value<double> div(simd_value<double> a, simd_value<double> b) {
            return { n_div_pd(a.v.lower, b.v.lower), n_div_pd(a.v.high(), b.v.high()) };
        }
    };
}

inline simd_mask simd_mask_from_bits(unsigned bits)
{
#if defined(NSIMD_AVX512) || defined(NSIMD_SCALAR)
    return simd_mask{static_cast<n_mask>(bits)};
#else
    constexpr int laneBits[] = {1, 2, 4, 8, 16, 32, 64, 128};
    return simd_mask{n_cmp_ne_epi32(n_and_epi32(n_set1_epi32(bits), n_load_epi32(laneBits)), n_set1_epi32(0))};
#endif
}

inline unsigned double_mask_bits(n_mask mask)
{
    unsigned bits = n_mask_to_bitmask(mask);
#if !defined(NSIMD_AVX512) && !defined(NSIMD_SCALAR)
    bits &= 0x55;
    bits = (bits | (bits >> 1)) & 0x33;
    bits = (bits | (bits >> 2)) & 0x0f;
#endif
    return bits;
}

inline n_mask expand_double_mask(unsigned bits)
{
#if defined(NSIMD_AVX512) || defined(NSIMD_SCALAR)
    return static_cast<n_mask>(bits);
#else
    bits = (bits | (bits << 2)) & 0x33;
    bits = (bits | (bits << 1)) & 0x55;
    return simd_mask_from_bits(bits | (bits << 1)).m;
#endif
}

inline simd_mask compare_double(simd_value<double> a, simd_value<double> b, n_mask (*compare)(n_double, n_double))
{
    unsigned bits = double_mask_bits(compare(a.v.lower, b.v.lower));
    if constexpr (NSIMD_WIDTH > 1)
        bits |= double_mask_bits(compare(a.v.high(), b.v.high())) << simd_value<double>::Half;
    return simd_mask_from_bits(bits);
}

namespace EntJoy::Simd::Rules {
    template<>
    struct ComparisonFor<double> {
        static simd_mask lt(simd_value<double> a, simd_value<double> b) { return compare_double(a, b, n_cmp_lt_pd); }
        static simd_mask le(simd_value<double> a, simd_value<double> b) { return lt(a, b) | eq(a, b); }
        static simd_mask gt(simd_value<double> a, simd_value<double> b) { return lt(b, a); }
        static simd_mask ge(simd_value<double> a, simd_value<double> b) { return le(b, a); }
        static simd_mask eq(simd_value<double> a, simd_value<double> b) { return compare_double(a, b, n_cmp_eq_pd); }
        static simd_mask ne(simd_value<double> a, simd_value<double> b) { return ~eq(a, b); }
    };
}

namespace EntJoy::Simd::Rules {
    template<>
    struct SelectFor<double> {
        static simd_value<double> select(simd_value<double> f, simd_value<double> t, simd_mask mask) {
            unsigned bits = n_mask_to_bitmask(mask.m);
            constexpr int half = simd_value<double>::Half;
            return {n_blend_pd(f.v.lower, t.v.lower, expand_double_mask(bits & ((1u << half) - 1))),
                    n_blend_pd(f.v.high(), t.v.high(), expand_double_mask(bits >> half))};
        }
    };
}

template<typename F, typename... Args>
inline auto map_simd_double(F function, Args... args)
{
    struct Lanes {
        double data[NSIMD_WIDTH];
        explicit Lanes(simd_value<double> value) { value.store(data); }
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
        double values[NSIMD_WIDTH];
        for (int lane = 0; lane < NSIMD_WIDTH; ++lane) values[lane] = evaluate(lane);
        return simd_value<double>::load(values);
    }
}

inline simd_value<double> operator%(simd_value<double> a, simd_value<double> b)
{
    return map_simd_double([](double x, double y) { return std::fmod(x, y); }, a, b);
}
