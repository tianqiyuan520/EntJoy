#pragma once

#include "ChunkJobData.h"
#include "NativeAtomics.h"
#include "NativeAutoSimdSupport.h"
#include "NativeInterlockedCompat.h"
#include <type_traits>

// NativeTranspiler 生成代码的公共前导：导出/原子/内联宏，chunk 上下文与事件缓冲结构体。
// 与手写代码的分工：本文件只服务生成物；NativeContainers.h / NativeMath.h / ChunkJobData.h
// 仍由生成物按需 include。

#ifdef __cplusplus
#define EXTERNC extern "C"
#else
#define EXTERNC
#endif

#ifdef _WIN32
#define CALLINGCONVENTION __cdecl
#ifdef DLL_IMPORT
#define HEAD EXTERNC __declspec(dllimport)
#define GENERATED_API EXTERNC __declspec(dllimport)
#else
// NativeDll 核心导出（默认 dllexport，旧语义保留）
#define HEAD EXTERNC __declspec(dllexport)
// NativeTranspiled.dll 专用导出宏（生成代码独立 DLL）。
// GENERATED_EXPORTS 由 CMake 对 NativeTranspiled 目标定义 → dllexport；被包含声明时 → dllimport。
#ifdef GENERATED_EXPORTS
#define GENERATED_API EXTERNC __declspec(dllexport)
#else
#define GENERATED_API EXTERNC __declspec(dllimport)
#endif
#endif
#else
#define CALLINGCONVENTION
#define HEAD EXTERNC
#define GENERATED_API EXTERNC
#endif

// 生成的分量指针不加 __restrict：别名判定未逐处完成，宏保持空定义。
#define RESTRICT

// 批入口的内联约定：dllexport 会阻止内联（clang 实测），这里用强制内联把批函数摊进
// 同 TU 的 adapter。两者都由生成物使用，定义随本文件只出现一次。
#ifndef EJ_BATCH_FORCEINLINE_PRE
#  if defined(_MSC_VER) && !defined(__clang__)
#    define EJ_BATCH_FORCEINLINE_PRE __forceinline
#  else
#    define EJ_BATCH_FORCEINLINE_PRE
#  endif
#endif
#ifndef EJ_BATCH_ALWAYS_INLINE
#  if defined(__clang__)
#    define EJ_BATCH_ALWAYS_INLINE __attribute__((always_inline))
#  else
#    define EJ_BATCH_ALWAYS_INLINE
#  endif
#endif

// Chunk 上下文包头（非托管布局）。与 C# EntJoy.ECS.JobSystem.ChunkContextHeader 逐字段对应：
// 生成代码按此偏移读取 context，字段顺序或宽度改动必须同步两侧。
struct __EntJoyChunkContextHeader
{
    int chunkCount;
    int hasEnabledFilter;
    void* queryAllEnabledTypes;
    int allEnabledCount;
    int gcHandleStartIndex;
    void* chunksPtr;
    int cleanupInProgress;
    int ownsChunkData;
    void* requiredComponentTypeIds;
    int requiredComponentTypeIdCount;
    int jobIsBoxed;
    void* chunkArrayHandle;
    // Event Buffer
    int eventBufferCount;
    void* eventBufferHeaders;
    void* eventWorldHandle;
};

// 事件缓冲区描述（SendEvent 生成的代码按此解引用）。
struct __EntJoyEventBuffer
{
    void* data;
    int* count;
    int capacity;
    int elementSize;
};

#ifdef __cplusplus
// 布局按 64 位指针假设计算：32 位工具链下这两个断言会直接失败（不支持该目标）。
static_assert(sizeof(__EntJoyChunkContextHeader) == 88,
    "ChunkContextHeader must match the managed x64 layout (see NativeChunkJobs.cs).");
static_assert(sizeof(__EntJoyEventBuffer) == 24,
    "EventBufferHeader must match the managed x64 layout.");

#include <cstddef>
#include <type_traits>
#include "NativeExecutionError.h"

namespace EntJoy
{
    template<auto Function> struct CheckedEntry;

    template<typename Result, typename... Args, Result (CALLINGCONVENTION* Function)(Args...)>
    struct CheckedEntry<Function>
    {
        static const char* CALLINGCONVENTION Invoke(void* result, Args... args) noexcept
        {
            const auto function = Function;
            return CaptureExecutionError([function, result, args...] {
                if constexpr (std::is_void_v<Result>)
                    function(args...);
                else
                    *static_cast<Result*>(result) = function(args...);
            });
        }
    };
}

#define EJ_CHECKED_ENTRY(name) \
    GENERATED_API void* CALLINGCONVENTION name##_Checked() noexcept \
    { return reinterpret_cast<void*>(&EntJoy::CheckedEntry<&name>::Invoke); }

// IJobEntity 生成物共用的窄化视图：ChunkJobData → ChunkData。
// 逐字段规则与调度器写入 ChunkJobData 的方式一一对应，改动必须同步 NativeChunkJobs.cs。
inline ChunkData __EntJoyMakeChunkLite(const ChunkJobData& source)
{
    ChunkData lite{};
    lite.entityArray = source.entityArray;
    lite.componentArrays = source.requiredComponentArrays;
    lite.entityCount = source.entityCount;
    lite.requiredComponentCount = source.requiredComponentCount;
    lite.enableBitMaps = source.requiredEnableBitMaps != nullptr ? source.requiredEnableBitMaps : source.enableBitMaps;
    lite.enableBitmapCount = source.requiredEnableBitMaps != nullptr ? source.requiredComponentCount : source.componentCount;
    lite.filter = source.filter;
    return lite;
}

// chunk 上下文的头部解算：跳过 header、全启用类型表、必需类型表，得到 job 字段起点。
// 布局由 __EntJoyChunkContextHeader 决定；C++ 与 ISPC 两个后端共用同一段解码。
inline char* __EntJoyJobContext(void* context)
{
    const auto* header = static_cast<const __EntJoyChunkContextHeader*>(context);
    const size_t typesBytes = header->allEnabledCount * sizeof(int);
    const size_t requiredTypesBytes = header->requiredComponentTypeIdCount * sizeof(int);
    constexpr auto alignment = alignof(void*);
    const size_t aligned = (sizeof(__EntJoyChunkContextHeader) + typesBytes + requiredTypesBytes + alignment - 1) & ~(alignment - 1);
    return static_cast<char*>(context) + aligned;
}

// 布局指纹：字段名 + 类型名（都忽略大小写）+ 偏移 + 宽度，FNV-1a 后按加法合成（与字段枚举顺序无关）。
// 托管侧 NativeChunkJobs.ComputeChunkContextHeaderFingerprint 用同值常量算出同一结果；
// 只比总大小抓不到"同宽换序"，所以加载时还要比指纹。
#define __ENTJOY_CHUNK_CONTEXT_FIELDS(X) \
    X(chunkCount, int) X(hasEnabledFilter, int) X(queryAllEnabledTypes, void*) X(allEnabledCount, int) \
    X(gcHandleStartIndex, int) X(chunksPtr, void*) X(cleanupInProgress, int) X(ownsChunkData, int) \
    X(requiredComponentTypeIds, void*) X(requiredComponentTypeIdCount, int) X(jobIsBoxed, int) \
    X(chunkArrayHandle, void*) X(eventBufferCount, int) X(eventBufferHeaders, void*) X(eventWorldHandle, void*)

inline constexpr unsigned long long __EntJoyLayoutFnvBasis = 1469598103934665603ull;
inline constexpr unsigned long long __EntJoyLayoutFnvPrime = 1099511628211ull;
inline constexpr unsigned long long __EntJoyLayoutSalt = 0x9e3779b97f4a7c15ull;

inline constexpr unsigned long long __EntJoyChunkContextFieldHash(
    const char* name, const char* type, unsigned long long offset, unsigned long long size)
{
    unsigned long long hash = __EntJoyLayoutFnvBasis;
    for (const char* c = name; *c != '\0'; ++c)
    {
        const char lower = (*c >= 'A' && *c <= 'Z') ? static_cast<char>(*c + 32) : *c;
        hash ^= static_cast<unsigned char>(lower);
        hash *= __EntJoyLayoutFnvPrime;
    }
    // 名字与类型之间夹一次空推进，避免两者拼接后产生歧义。
    hash *= __EntJoyLayoutFnvPrime;
    for (const char* c = type; *c != '\0'; ++c)
    {
        if (*c == ' ') continue;
        const char lower = (*c >= 'A' && *c <= 'Z') ? static_cast<char>(*c + 32) : *c;
        hash ^= static_cast<unsigned char>(lower);
        hash *= __EntJoyLayoutFnvPrime;
    }
    hash = (hash ^ offset) * __EntJoyLayoutFnvPrime;
    hash = (hash ^ size) * __EntJoyLayoutFnvPrime;
    return hash;
}

inline constexpr unsigned long long __EntJoyChunkContextHeaderFingerprint()
{
    unsigned long long sum = 0;
#define __ENTJOY_CHUNK_FIELD_HASH(name, type) \
    sum += __EntJoyChunkContextFieldHash(#name, #type, \
        offsetof(__EntJoyChunkContextHeader, name), \
        sizeof((static_cast<__EntJoyChunkContextHeader*>(nullptr))->name));
    __ENTJOY_CHUNK_CONTEXT_FIELDS(__ENTJOY_CHUNK_FIELD_HASH)
#undef __ENTJOY_CHUNK_FIELD_HASH
#undef __ENTJOY_CHUNK_CONTEXT_FIELDS
    return sum + (__EntJoyLayoutSalt ^ static_cast<unsigned long long>(sizeof(__EntJoyChunkContextHeader)));
}
#endif
