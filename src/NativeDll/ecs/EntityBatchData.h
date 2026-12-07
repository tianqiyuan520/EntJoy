#pragma once
#include "EntityFilterData.h"

struct EntityBatchData {
    void** componentArrays;   // 0: 8 bytes
    void** enableBitMaps;     // 8: 8 bytes (per-component, nullptr = all enabled)
    int entityCount;          // 16: 4 bytes
    int enableBitmapCount;    // 20: 4 bytes (entries in enableBitMaps, 0 = no filtering)
    EntityFilterData filter{};
    uint64_t* changedColumnMask;   // 48: 8 bytes (nullptr = 未启用变更追踪)
    int* requiredColumnIndices;    // 56: 8 bytes (与 required 序对应的块内列下标，-1 = 该原型无此列)
};
static_assert(sizeof(EntityBatchData) == 64, "EntityBatchData must match the managed x64 layout.");
