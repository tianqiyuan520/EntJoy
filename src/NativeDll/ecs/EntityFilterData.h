#pragma once
#include <algorithm>
#include <bit>
#include <cstdint>
#include <memory>

struct EntityFilterData {
    const uint64_t* relationshipBits;
    void** enabledBitMaps;
    int enabledCount;
};

// Combined at execution time so dependency jobs can update Enabled bits.
class EntityMatchMask {
    static constexpr int InlineWords = 64;
    uint64_t inlineStorage[InlineWords];
    std::unique_ptr<uint64_t[]> overflow;
    bool anyMatch;

    void Combine(const EntityFilterData& filter) {
        Length = EntityCount;
        UlongCount = 1 + (EntityCount - 1) / 64;
        uint64_t* words = inlineStorage;
        if (UlongCount > InlineWords) {
            overflow.reset(new uint64_t[UlongCount]);
            words = overflow.get();
        }

        int column = 0;
        const uint64_t* initial = filter.relationshipBits;
        while (!initial && column < filter.enabledCount)
            initial = static_cast<const uint64_t*>(filter.enabledBitMaps[column++]);
        if (initial) std::copy_n(initial, UlongCount, words);
        else std::fill_n(words, UlongCount, UINT64_MAX);
        for (; column < filter.enabledCount; ++column) {
            auto* enabled = static_cast<const uint64_t*>(filter.enabledBitMaps[column]);
            if (!enabled) continue;
            for (int word = 0; word < UlongCount; ++word) words[word] &= enabled[word];
        }

        int tail = EntityCount & 63;
        if (tail) words[UlongCount - 1] &= (uint64_t(1) << tail) - 1;
        anyMatch = std::any_of(words, words + UlongCount, [](uint64_t word) { return word != 0; });
        Bits = words;
    }

public:
    const uint64_t* Bits = nullptr;
    // 位图长度：无过滤时为 0（整块参与，与托管 ChunkEnabledMask.Length 一致）。
    int Length = 0;
    int UlongCount = 0;
    // 块内实体数：无过滤时它决定整块区间，因为此时 Length 为 0。
    int EntityCount;

    EntityMatchMask(const EntityFilterData& filter, int entityCount)
        : anyMatch(entityCount > 0), EntityCount(std::max(0, entityCount)) {
        if (anyMatch && (filter.relationshipBits || filter.enabledCount != 0)) Combine(filter);
    }

    EntityMatchMask(const EntityMatchMask&) = delete;
    EntityMatchMask& operator=(const EntityMatchMask&) = delete;

    // 逐实体判定：无过滤时整块参与；有过滤时按位图取位。
    bool IsEnabled(int index) const
    {
        if (Bits == nullptr) return true;
        return ((Bits[index >> 6] >> (index & 63)) & 1ull) != 0;
    }
    bool HasFilter() const { return Bits != nullptr; }
    bool HasMatches() const { return anyMatch; }
    // 无过滤时给出覆盖整块的一个区间；有过滤时按连续启用位推进。
    bool TryGetNextRange(int& start, int& first, int& end) const {
        if (start < 0 || start >= EntityCount) { first = end = 0; return false; }
        if (!HasFilter()) {
            if (start > 0) { start = EntityCount; first = end = 0; return false; }
            first = 0;
            end = EntityCount;
            start = EntityCount;
            return true;
        }
        int wordIndex = start >> 6;
        int startBit = start & 63;
        uint64_t word = Bits[wordIndex] & (~uint64_t(0) << startBit);
        while (word == 0 && ++wordIndex < UlongCount) word = Bits[wordIndex];
        if (word == 0) { start = Length; first = end = 0; return false; }
        int bit = std::countr_zero(word);
        first = (wordIndex << 6) + bit;
        end = first + std::countr_one(word >> bit);
        while (end < Length && (end & 63) == 0) {
            int ones = std::countr_one(Bits[++wordIndex]);
            end += ones;
            if (ones < 64) break;
        }
        end = std::min(end, Length);
        start = end;
        return true;
    }
};
