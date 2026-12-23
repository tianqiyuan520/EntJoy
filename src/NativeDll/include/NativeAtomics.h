#pragma once

#include <atomic>
#include <cstdint>
#include <type_traits>

namespace EntJoy::Atomics {
    inline void or_value(uint64_t* location, uint64_t value) noexcept {
        std::atomic_ref<uint64_t>(*location).fetch_or(value, std::memory_order_relaxed);
    }

    template<typename T>
    inline T add(T* location, std::type_identity_t<T> value) noexcept {
        using Unsigned = std::make_unsigned_t<T>;
        T old = std::atomic_ref<T>(*location).fetch_add(value);
        return static_cast<T>(static_cast<Unsigned>(old) + static_cast<Unsigned>(value));
    }

    template<typename T>
    inline T increment(T* location) noexcept { return add(location, T{1}); }

    template<typename T>
    inline T decrement(T* location) noexcept { return add(location, static_cast<T>(-1)); }

    template<typename T>
    inline T exchange(T* location, std::type_identity_t<T> value) noexcept {
        return std::atomic_ref<T>(*location).exchange(value);
    }

    template<typename T>
    inline T compare_exchange(T* location, std::type_identity_t<T> value, std::type_identity_t<T> comparand) noexcept {
        std::atomic_ref<T>(*location).compare_exchange_strong(comparand, value);
        return comparand;
    }

    template<typename T>
    inline T read(T* location) noexcept { return std::atomic_ref<T>(*location).load(); }
}
