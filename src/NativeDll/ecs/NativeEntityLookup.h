#pragma once

#include <cstdint>
#include <cstddef>
#include <atomic>

// ============================================================================
// 原生侧「跨 chunk 随机访问」原语 —— 与 C# 的
//   EntJoy.ECS.EntityLocateB / NativeComponentLookup<T> / NativeEntityLookup
// 一一对应（src/EntJoy.ECS/Storage/NativeEntityLocate.cs）。
//
// 为什么需要它：EntJoy 原生内核（NativeTranspile 生成）此前只拿到"当前 chunk"的
// 组件数组（ChunkJobData.componentArrays / requiredComponentArrays），无法访问别的 chunk；
// 而托管位置表 EntityIndexInWorld 含托管 Archetype 引用，原生读不到。
// 本文件提供 blittable 定位表的解析函数，使原生内核能做与 Unity DOTS
// ComponentLookup<T> 等价的随机访问。
//
// 解析公式（与 C# NativeComponentLookup<T>.UnsafeResolve 逐字一致）：
//   T* p = (T*)((char*)locate[entityId].ChunkMemory
//               + locate[entityId].ChunkOffsets[componentIndex]
//               + locate[entityId].SlotInChunk * sizeof(T));
// ============================================================================

struct EntityLocateB {
    void* ChunkMemory;   // +0   chunk 数据块首址（nullptr = 未分配 / 已销毁）
    int*  ChunkOffsets;  // +8   该 Archetype 的组件列字节偏移（非托管镜像），按 componentIndex 索引
    int   SlotInChunk;   // +16
    int   Version;       // +20
};

struct NativeEntityLocations {
    EntityLocateB* Dense;
    intptr_t* Root;
    int RowShift;
    int DirectoryShift;
    int RootShift;

    EntityLocateB* Find(int id) const
    {
        if (id < 0) return nullptr;
        if (Dense != nullptr) return Dense + id;
        auto* directory = Root;
        if (directory == nullptr) return nullptr;
        int page = id >> RowShift;
        int directoryMask = (1 << DirectoryShift) - 1;
        for (int shift = RootShift; shift > 0; shift -= DirectoryShift) {
            int entry = (page >> shift) & directoryMask;
            directory = reinterpret_cast<intptr_t*>(std::atomic_ref(directory[entry]).load(std::memory_order_acquire));
            if (directory == nullptr) return nullptr;
        }
        auto* rows = reinterpret_cast<EntityLocateB*>(std::atomic_ref(directory[page & directoryMask]).load(std::memory_order_acquire));
        return rows == nullptr ? nullptr : rows + (id & ((1 << RowShift) - 1));
    }

    const EntityLocateB& operator[](int id) const
    {
        static constexpr EntityLocateB empty{nullptr, nullptr, -1, 0};
        const auto* location = Find(id);
        return location == nullptr ? empty : *location;
    }
};

namespace EntJoy
{
    namespace EntityLookup
    {
        /// <summary>实体槽位是否已被分配（越界一律 false）。</summary>
        inline bool IsAllocated(const EntityLocateB* locate, int length, int entityId)
        {
            if (locate == nullptr || entityId < 0 || entityId >= length) return false;
            const EntityLocateB& e = locate[entityId];
            return e.ChunkMemory != nullptr && e.SlotInChunk >= 0;
        }

        /// <summary>无校验解析（调用方保证实体有效）。热路径用。</summary>
        template <typename T>
        inline T* Resolve(const EntityLocateB* locate, int length, int componentIndex, int entityId)
        {
            if (!IsAllocated(locate, length, entityId)) return nullptr;
            const EntityLocateB& e = locate[entityId];
            return reinterpret_cast<T*>(
                reinterpret_cast<char*>(e.ChunkMemory)
                + static_cast<std::ptrdiff_t>(e.ChunkOffsets[componentIndex])
                + static_cast<std::ptrdiff_t>(e.SlotInChunk) * static_cast<std::ptrdiff_t>(sizeof(T)));
        }

        /// <summary>解析并校验版本（防悬垂 / 防读到 Id 被复用后的新实体）。</summary>
        template <typename T>
        inline T* ResolveValidated(const EntityLocateB* locate, int length, int componentIndex,
                                   int entityId, int version)
        {
            if (!IsAllocated(locate, length, entityId)) return nullptr;
            if (locate[entityId].Version != version) return nullptr;
            return Resolve<T>(locate, length, componentIndex, entityId);
        }

        /// <summary>取出 chunk 基址 / 槽位 / 版本（对齐 Unity EntityStorageInfoLookup 的用途）。</summary>
        inline bool TryGet(const EntityLocateB* locate, int length, int entityId,
                           void** chunkMemory, int* slotInChunk, int* version)
        {
            if (!IsAllocated(locate, length, entityId)) return false;
            const EntityLocateB& e = locate[entityId];
            *chunkMemory = e.ChunkMemory;
            *slotInChunk = e.SlotInChunk;
            *version = e.Version;
            return true;
        }
    }
}

template <typename T>
struct NativeComponentLookupB {
    NativeEntityLocations Locate;
    int ComponentIndex;
    int Length;
    int ColumnCount;
    int* ExpectedOffsets;

    EntityLocateB* Find(int id) const { return id >= 0 && id < Length ? Locate.Find(id) : nullptr; }

    bool IsAllocated(int id) const
    {
        const auto* location = Find(id);
        return location != nullptr && location->ChunkMemory != nullptr && location->SlotInChunk >= 0;
    }

    T* UnsafeResolve(int id) const { return Resolve(Locate[id]); }

    T* Resolve(const EntityLocateB& location) const
    {
        return reinterpret_cast<T*>(static_cast<char*>(location.ChunkMemory)
            + location.ChunkOffsets[ComponentIndex]
            + static_cast<std::ptrdiff_t>(location.SlotInChunk) * static_cast<std::ptrdiff_t>(sizeof(T)));
    }

    bool CanResolve(const EntityLocateB* location) const
    {
        return location != nullptr && location->ChunkMemory != nullptr && location->SlotInChunk >= 0
            && location->ChunkOffsets != nullptr && (ExpectedOffsets == nullptr || location->ChunkOffsets == ExpectedOffsets)
            && ComponentIndex >= 0 && (ColumnCount == 0 || ComponentIndex < ColumnCount);
    }

    bool TryResolve(int id, T** out) const
    {
        const auto* location = Find(id);
        *out = CanResolve(location) ? Resolve(*location) : nullptr;
        return *out != nullptr;
    }

    bool TryResolveValidated(int id, int version, T** out) const
    {
        const auto* location = Find(id);
        *out = CanResolve(location) && location->Version == version ? Resolve(*location) : nullptr;
        return *out != nullptr;
    }
};

struct NativeEntityLookupB {
    NativeEntityLocations Locate;
    int Length;

    bool IsAllocated(int id) const
    {
        const auto* location = id >= 0 && id < Length ? Locate.Find(id) : nullptr;
        return location != nullptr && location->ChunkMemory != nullptr && location->SlotInChunk >= 0;
    }

    bool TryGet(int id, void** chunkMemory, int* slotInChunk, int* version) const
    {
        const auto* location = id >= 0 && id < Length ? Locate.Find(id) : nullptr;
        if (location == nullptr || location->ChunkMemory == nullptr || location->SlotInChunk < 0) {
            *chunkMemory = nullptr;
            *slotInChunk = -1;
            *version = 0;
            return false;
        }
        *chunkMemory = location->ChunkMemory;
        *slotInChunk = location->SlotInChunk;
        *version = location->Version;
        return true;
    }
};

namespace EntJoy::ECS {
    using ::EntityLocateB;
    using ::NativeEntityLocations;
    using NativeEntityLookup = ::NativeEntityLookupB;
    template <typename T> using NativeComponentLookup = ::NativeComponentLookupB<T>;
}
