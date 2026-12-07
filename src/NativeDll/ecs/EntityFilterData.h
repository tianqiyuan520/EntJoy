#pragma once
#include <cstdint>
#if defined(_MSC_VER) && !defined(__clang__)
#include <intrin.h>
#endif
#include <vector>

struct EntityFilterData {
    const uint64_t* relationshipBits;
    void** enabledBitMaps;
    int enabledCount;
};

// Combined at execution time so dependency jobs can update Enabled bits.
class EntityMatchMask {
    uint64_t inlineStorage[4];
    std::vector<uint64_t> storage;
    bool anyMatch = true;
public:
    const uint64_t* Bits = nullptr;
    int Length = 0;
    int UlongCount = 0;

    EntityMatchMask(const EntityFilterData& filter, int entityCount) {
        if (entityCount <= 0) { anyMatch = false; return; }
        if (filter.relationshipBits == nullptr && filter.enabledCount == 0) return;
        Length = entityCount;
        UlongCount = (entityCount + 63) / 64;
        uint64_t* words = inlineStorage;
        if (UlongCount > 4) {
            storage.resize(UlongCount);
            words = storage.data();
        }
        anyMatch = false;
        for (int word = 0; word < UlongCount; ++word) {
            uint64_t value = filter.relationshipBits ? filter.relationshipBits[word] : ~uint64_t(0);
            for (int column = 0; column < filter.enabledCount; ++column) {
                auto* enabled = static_cast<const uint64_t*>(filter.enabledBitMaps[column]);
                if (enabled) value &= enabled[word];
            }
            if (word == UlongCount - 1 && (entityCount & 63)) value &= (uint64_t(1) << (entityCount & 63)) - 1;
            words[word] = value;
            anyMatch |= value != 0;
        }
        Bits = words;
    }

    bool HasMatches() const { return anyMatch; }
    // True when every slot is enabled (padding bits treated as enabled).
    bool AllEnabled() const {
        if (Bits == nullptr) return true;
        for (int word = 0; word < UlongCount; ++word) {
            uint64_t value = Bits[word];
            if (word == UlongCount - 1 && (Length & 63)) value |= ~((uint64_t(1) << (Length & 63)) - 1);
            if (value != ~uint64_t(0)) return false;
        }
        return true;
    }
    // Index of the lowest set bit (used to walk enabled slots inside a mixed word).
    static int LowestBit(uint64_t bits) {
#if defined(_MSC_VER) && !defined(__clang__)
        unsigned long index = 0;
        _BitScanForward64(&index, bits);
        return static_cast<int>(index);
#else
        return __builtin_ctzll(bits);
#endif
    }
    bool IsEnabled(int index) const { return (Bits[index >> 6] & (uint64_t(1) << (index & 63))) != 0; }
    uint64_t Word(int word) const { return Bits[word]; }
    bool TryGetNextRange(int& start, int& first, int& end) const {
        while (start < Length && !IsEnabled(start)) ++start;
        if (start >= Length) { first = end = 0; return false; }
        first = start;
        while (start < Length && IsEnabled(start)) ++start;
        end = start;
        return true;
    }
};
