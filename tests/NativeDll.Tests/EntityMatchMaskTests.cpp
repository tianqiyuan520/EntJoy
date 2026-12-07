#include "../../src/NativeDll/ecs/EntityFilterData.h"
#include <cstdio>
#include <type_traits>
#include <vector>

static_assert(!std::is_copy_constructible_v<EntityMatchMask>);
static_assert(!std::is_move_constructible_v<EntityMatchMask>);

static bool CheckMask(int count)
{
    int wordCount = 1 + (count - 1) / 64;
    std::vector<uint64_t> relationships(wordCount), firstEnabled(wordCount), secondEnabled(wordCount);
    for (int i = 0; i < count; ++i) {
        if (i % 2 == 0) relationships[i >> 6] |= uint64_t(1) << (i & 63);
        if (i % 3 != 0) firstEnabled[i >> 6] |= uint64_t(1) << (i & 63);
        if (i % 5 != 0) secondEnabled[i >> 6] |= uint64_t(1) << (i & 63);
    }
    if (count & 63) {
        uint64_t padding = UINT64_MAX << (count & 63);
        relationships.back() |= padding;
        firstEnabled.back() |= padding;
        secondEnabled.back() |= padding;
    }
    void* columns[] = { firstEnabled.data(), nullptr, secondEnabled.data() };
    EntityMatchMask mask({ relationships.data(), columns, 3 }, count);
    // Filtering is a snapshot even if a job changes its enabled columns during execution.
    std::fill(firstEnabled.begin(), firstEnabled.end(), 0);
    int expectedCount = 0;
    for (int i = 0; i < count; ++i) {
        bool expected = i % 2 == 0 && i % 3 != 0 && i % 5 != 0;
        expectedCount += expected;
        if (mask.IsEnabled(i) != expected) return false;
    }
    if (mask.HasMatches() != (expectedCount != 0) || mask.Length != count || mask.UlongCount != wordCount) return false;
    if ((count & 63) && (mask.Bits[(count - 1) >> 6] >> (count & 63)) != 0) return false;

    int cursor = 0, first, end, previousEnd = 0, actualCount = 0;
    while (mask.TryGetNextRange(cursor, first, end)) {
        if (first < previousEnd || first >= end || end > count) return false;
        for (int i = first; i < end; ++i)
            if (!mask.IsEnabled(i)) return false;
        actualCount += end - first;
        previousEnd = end;
    }
    return cursor == count && actualCount == expectedCount;
}

// 无过滤：整块参与。Length 为 0（位图不存在），但 IsEnabled/TryGetNextRange 必须覆盖全部实体——
// 否则同一份 IJobChunk 源码在原生下会静默处理 0 个实体。
static bool CheckUnfiltered(int count)
{
    EntityMatchMask mask({ nullptr, nullptr, 0 }, count);
    if (mask.HasFilter()) return false;
    if (mask.Length != 0 || mask.Bits != nullptr) return false;
    if (!mask.HasMatches()) return false;
    for (int i = 0; i < count; ++i)
        if (!mask.IsEnabled(i)) return false;

    int cursor = 0, first = -1, end = -1;
    if (!mask.TryGetNextRange(cursor, first, end)) return false;
    if (first != 0 || end != count || cursor != count) return false;
    if (mask.TryGetNextRange(cursor, first, end)) return false;   // 整块只给一次
    return true;
}

int main()
{
    for (int count : { 1, 63, 64, 65, 255, 256, 257, 299, 4095, 4096, 4097, 8193 }) {
        if (!CheckMask(count)) {
            std::fprintf(stderr, "mask failed for %d entities\n", count);
            return 1;
        }
        if (count >= 1 && !CheckUnfiltered(count)) {
            std::fprintf(stderr, "unfiltered mask failed for %d entities\n", count);
            return 1;
        }
    }
    EntityMatchMask empty({ nullptr, nullptr, 0 }, 0);
    EntityMatchMask unfiltered({ nullptr, nullptr, 0 }, 1);
    uint64_t disabled = 0;
    void* columns[] = { &disabled };
    EntityMatchMask none({ nullptr, columns, 1 }, 1);
    if (empty.HasMatches() || !unfiltered.HasMatches() || unfiltered.Bits != nullptr || none.HasMatches()) return 1;
    disabled = 1;
    EntityMatchMask enabled({ nullptr, columns, 1 }, 1);
    if (!enabled.HasMatches() || !enabled.IsEnabled(0)) return 1;
    void* absent[] = { nullptr };
    EntityMatchMask all({ nullptr, absent, 1 }, 65);
    if (!all.HasFilter() || !all.HasMatches() || all.Bits[0] != UINT64_MAX || all.Bits[1] != 1) return 1;
    const uint64_t tailOnly[] = { 0, UINT64_MAX << 1 };
    EntityMatchMask padding({ tailOnly, nullptr, 0 }, 65);
    if (!padding.HasFilter() || padding.HasMatches() || padding.Bits[1] != 0) return 1;
    std::puts("EntityMatchMask tests passed");
}
