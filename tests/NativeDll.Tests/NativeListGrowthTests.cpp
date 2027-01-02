#include "NativeContainers.h"

using namespace EntJoy::Collections;

namespace {
    int oldBuffer[] = { 23 };
    int newBuffer[4];
    alignas(64) unsigned char alignedStorage[256];
    int32_t requestedBytes;
    int32_t requestedAlignment;
    uint64_t requestedOwnerToken;
    uint64_t nextOwnerToken = 1;

    void* Allocate(int32_t bytes, int32_t alignment, uint64_t* outOwnerToken) {
        requestedBytes = bytes;
        requestedAlignment = alignment;
        if (outOwnerToken) *outOwnerToken = nextOwnerToken++;
        if (alignment >= 64) return alignedStorage;
        return newBuffer;
    }

    void Release(void* ptr, uint64_t ownerToken) {
        requestedOwnerToken = ownerToken;
        if (ptr == oldBuffer) oldBuffer[0] = -1;
    }

    struct LargeElement { uint8_t bytes[INT32_MAX / 4 + 1]; };
    struct alignas(64) AlignedElement { uint64_t lanes[8]; };
    static_assert(alignof(AlignedElement) == 64, "test must exercise >16 byte alignment");
}

namespace EntJoy::Collections {
    PersistentAllocCallback EntJoy_GetAllocatorAlloc(int32_t) { return Allocate; }
    PersistentFreeCallback EntJoy_GetAllocatorFree(int32_t) { return Release; }
}

int main() {
    UnsafeList<int> storage{oldBuffer, 1, 1, Allocator::Persistent};
    NativeList<int> list{&storage, {}};
    list.Add(list[0]);
    if (list.length() != 2 || newBuffer[0] != 23 || newBuffer[1] != 23 || oldBuffer[0] != -1)
        return 1;
    if (requestedAlignment != static_cast<int32_t>(alignof(int)))
        return 1;
    if (requestedOwnerToken != 0 || storage.AllocationToken == 0)
        return 1;
    const uint64_t grownToken = storage.AllocationToken;
    storage.Dispose();
    if (requestedOwnerToken != grownToken || storage.AllocationToken != 0 || storage.Ptr != nullptr)
        return 6;

    UnsafeList<LargeElement> large{nullptr, 0, 0, Allocator::Persistent};
    large.EnsureCapacity(2);
    int32_t maxCapacity = INT32_MAX / sizeof(LargeElement);
    if (large.Capacity < 2 || large.Capacity > maxCapacity ||
        requestedBytes != large.Capacity * sizeof(LargeElement))
        return 2;
    large.EnsureCapacity(maxCapacity);
    if (large.Capacity != maxCapacity || requestedBytes != large.Capacity * sizeof(LargeElement))
        return 3;

    UnsafeList<AlignedElement> aligned{nullptr, 0, 0, Allocator::Persistent};
    aligned.EnsureCapacity(2);
    if (requestedAlignment != static_cast<int32_t>(alignof(AlignedElement)) ||
        reinterpret_cast<uintptr_t>(aligned.Ptr) % alignof(AlignedElement) != 0 ||
        aligned.Capacity < 2)
        return 4;
    aligned.Resize(2, NativeArrayOptions::ClearMemory);
    if (aligned.length() != 2)
        return 5;
    return 0;
}
