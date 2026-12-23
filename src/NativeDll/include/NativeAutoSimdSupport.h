#pragma once

#include <cstdint>

namespace EntJoy::Simd::AutoSimd {
    // Byte-range disjointness for two NativeArray views; false means the loop must stay scalar.
    template <typename TLeft, typename TRight>
    inline bool ranges_disjoint(const TLeft* left, int left_length,
                                const TRight* right, int right_length) noexcept {
        const uint64_t left_start = reinterpret_cast<uint64_t>(left);
        const uint64_t right_start = reinterpret_cast<uint64_t>(right);
        const uint64_t left_end = left_start + static_cast<uint64_t>(left_length) * sizeof(TLeft);
        const uint64_t right_end = right_start + static_cast<uint64_t>(right_length) * sizeof(TRight);
        return left_end <= right_start || right_end <= left_start;
    }

    // Elementwise same-index reads/writes are safe when both views are identical.
    template <typename TLeft, typename TRight>
    inline bool ranges_disjoint_or_same_view(const TLeft* left, int left_length,
                                             const TRight* right, int right_length) noexcept {
        if (ranges_disjoint(left, left_length, right, right_length)) return true;
        return left_length == right_length && sizeof(TLeft) == sizeof(TRight)
            && static_cast<const void*>(left) == static_cast<const void*>(right);
    }
}
