#include "NativeContainers.h"

using namespace EntJoy::Collections;

namespace {
    int oldBuffer[] = { 23 };
    int newBuffer[4];
    int32_t requestedBytes;

    void* Allocate(int32_t bytes) {
        requestedBytes = bytes;
        return newBuffer;
    }

    void Release(void* ptr) {
        if (ptr == oldBuffer) oldBuffer[0] = -1;
    }

    struct LargeElement { uint8_t bytes[INT32_MAX / 4 + 1]; };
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

    UnsafeList<LargeElement> large{nullptr, 0, 0, Allocator::Persistent};
    large.EnsureCapacity(2);
    int32_t maxCapacity = INT32_MAX / sizeof(LargeElement);
    if (large.Capacity < 2 || large.Capacity > maxCapacity ||
        requestedBytes != large.Capacity * sizeof(LargeElement))
        return 2;
    large.EnsureCapacity(maxCapacity + 1);
    if (large.Capacity > maxCapacity) return 3;
    return 0;
}
