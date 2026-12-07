#pragma once

#include "ChunkJobData.h"
#include "EntityBatchData.h"
#include "NativeEntityLookup.h"
#include "NativeGeneratedSupport.h"

namespace EntJoy::EcsLayouts {
    constexpr uint64_t basis = 14695981039346656037ull;
    constexpr uint64_t prime = 1099511628211ull;

    constexpr uint64_t field(const char* name, size_t offset, size_t width)
    {
        uint64_t hash = basis;
        while (*name) hash = (hash ^ static_cast<unsigned char>(*name++)) * prime;
        return ((hash ^ offset) * prime ^ width) * prime;
    }

    template<typename T>
    constexpr uint64_t layout(uint64_t fields)
    {
        return ((basis ^ sizeof(T)) * prime ^ alignof(T)) * prime + fields;
    }

    #define EJ_LAYOUT_MEMBER(T, F) field(#F, offsetof(T, F), sizeof(T::F))
    inline constexpr uint64_t fingerprint(int index)
    {
        switch (index) {
        case 0:
            #define F(name) EJ_LAYOUT_MEMBER(EntityFilterData, name)
            return layout<EntityFilterData>(F(relationshipBits) + F(enabledBitMaps) + F(enabledCount));
            #undef F
        case 1:
            #define F(name) EJ_LAYOUT_MEMBER(ChunkJobData, name)
            return layout<ChunkJobData>(F(entityArray) + F(entityCount) + F(componentCount) + F(componentArrays)
                + F(componentSizes) + F(enableBitMaps) + F(componentTypeIndices) + F(chunkHandle)
                + F(requiredComponentArrays) + F(requiredComponentCount) + F(sharedValuePtrs) + F(sharedValueCount)
                + F(requiredEnableBitMaps) + F(requiredColumnIndices) + F(changedColumnMask) + F(filter));
            #undef F
        case 2:
            #define F(name) EJ_LAYOUT_MEMBER(ChunkData, name)
            return layout<ChunkData>(F(entityArray) + F(componentArrays) + F(entityCount) + F(requiredComponentCount)
                + F(enableBitMaps) + F(enableBitmapCount) + F(sharedValuePtrs) + F(sharedValueCount) + F(filter));
            #undef F
        case 3:
            #define F(name) EJ_LAYOUT_MEMBER(EntityBatchData, name)
            return layout<EntityBatchData>(F(componentArrays) + F(enableBitMaps) + F(entityCount) + F(enableBitmapCount)
                + F(filter) + F(changedColumnMask) + F(requiredColumnIndices));
            #undef F
        case 4:
            #define F(name) EJ_LAYOUT_MEMBER(EntityLocateB, name)
            return layout<EntityLocateB>(F(ChunkMemory) + F(ChunkOffsets) + F(SlotInChunk) + F(Version));
            #undef F
        case 5:
            #define F(name) EJ_LAYOUT_MEMBER(__EntJoyChunkContextHeader, name)
            return layout<__EntJoyChunkContextHeader>(F(chunkCount) + F(hasEnabledFilter) + F(queryAllEnabledTypes)
                + F(allEnabledCount) + F(gcHandleStartIndex) + F(chunksPtr) + F(cleanupInProgress) + F(ownsChunkData)
                + F(requiredComponentTypeIds) + F(requiredComponentTypeIdCount) + F(jobIsBoxed) + F(chunkArrayHandle)
                + F(eventBufferCount) + F(eventBufferHeaders) + F(eventWorldHandle));
            #undef F
        case 6:
            #define F(name) EJ_LAYOUT_MEMBER(__EntJoyEventBuffer, name)
            return layout<__EntJoyEventBuffer>(
                field("dataPtr", offsetof(__EntJoyEventBuffer, data), sizeof(__EntJoyEventBuffer::data))
                + field("countPtr", offsetof(__EntJoyEventBuffer, count), sizeof(__EntJoyEventBuffer::count))
                + F(capacity) + F(elementSize));
            #undef F
        case 7:
            #define F(name) EJ_LAYOUT_MEMBER(NativeEntityLocations, name)
            return layout<NativeEntityLocations>(F(Dense) + F(Root) + F(RowShift) + F(DirectoryShift) + F(RootShift));
            #undef F
        case 8:
            #define F(name) EJ_LAYOUT_MEMBER(NativeEntityLookupB, name)
            return layout<NativeEntityLookupB>(F(Locate) + F(Length));
            #undef F
        case 9:
            #define F(name) EJ_LAYOUT_MEMBER(NativeComponentLookupB<int>, name)
            return layout<NativeComponentLookupB<int>>(F(Locate) + F(ComponentIndex) + F(Length) + F(ColumnCount) + F(ExpectedOffsets));
            #undef F
        default: return 0;
        }
    }
    #undef EJ_LAYOUT_MEMBER
}
