#pragma once

#include "ChunkJobData.h"
#include "NativeContainers.h"

namespace EntJoy
{
    namespace ChunkNativeArray
    {
        inline void* GetChunkComponentArray(const ChunkJobData* chunkData, int componentTypeId)
        {
            if (!chunkData) return nullptr;
            for (int i = 0; i < chunkData->componentCount; ++i)
            {
                if (chunkData->componentTypeIndices[i] == componentTypeId)
                {
                    return chunkData->componentArrays[i];
                }
            }

            return nullptr;
        }

        inline void* GetRequiredChunkComponentArray(const ChunkJobData* chunkData, int requiredSlot, int componentTypeId)
        {
            if (!chunkData) return nullptr;
            if (chunkData->requiredComponentArrays != nullptr &&
                requiredSlot >= 0 &&
                requiredSlot < chunkData->requiredComponentCount)
            {
                void* ptr = chunkData->requiredComponentArrays[requiredSlot];
                if (ptr != nullptr)
                {
                    return ptr;
                }
            }

            return GetChunkComponentArray(chunkData, componentTypeId);
        }

        template<typename T>
        inline EntJoy::Collections::NativeArrayView<T> GetChunkNativeView(const ChunkJobData* chunkData, int componentTypeId)
        {
            if (!chunkData)
                return { nullptr, 0 };
            for (int i = 0; i < chunkData->componentCount; ++i)
            {
                if (chunkData->componentTypeIndices[i] == componentTypeId)
                {
                    return { static_cast<T*>(chunkData->componentArrays[i]), chunkData->entityCount };
                }
            }

            return { nullptr, 0 };
        }

        template<typename T>
        inline EntJoy::Collections::NativeArrayView<T> GetChunkNativeArray(const ChunkJobData* chunkData, int componentTypeId)
        {
            return GetChunkNativeView<T>(chunkData, componentTypeId);
        }
    }
}
