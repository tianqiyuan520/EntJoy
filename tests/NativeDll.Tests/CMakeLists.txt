cmake_minimum_required(VERSION 3.20)
project(EntJoyJobSystemTests LANGUAGES CXX)

# PROJECT_UTF8_APPLIED: 源文件为 UTF-8 无 BOM 且含中文注释；统一按 UTF-8 读，
# 否则 MSVC 按本地代码页解释会让注释吃掉换行（C2059/C2143 级联错误）。
if(MSVC)
    add_compile_options(/utf-8)
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# NativeDll 源码按职责分目录；这里统一给出包含路径，测试源里就不必逐个写子目录。
set(NATIVE_DLL_INCLUDE_DIRS
    ../../src/NativeDll
    ../../src/NativeDll/api
    ../../src/NativeDll/scheduler
    ../../src/NativeDll/jobsystem
    ../../src/NativeDll/ecs
    ../../src/NativeDll/simd
    ../../src/NativeDll/include
    ../../src/NativeDll/runtime
    ../../src/NativeDll/debug
)
# 作业核心的源清单由 src/NativeDll/JobsCoreSources.cmake 统一维护。
include("${CMAKE_CURRENT_SOURCE_DIR}/../../src/NativeDll/JobsCoreSources.cmake")

include_directories(${NATIVE_DLL_INCLUDE_DIRS})

add_library(EntJoyJobSystemCore OBJECT ${ENTJOY_JOBSYSTEM_CORE_SOURCES})
add_library(EntJoyJobSystemExports OBJECT ${ENTJOY_NATIVEDLL_EXPORTS_SOURCE})
target_compile_definitions(EntJoyJobSystemCore PRIVATE ENTJOY_TESTING NOMINMAX)
target_compile_definitions(EntJoyJobSystemExports PRIVATE ENTJOY_TESTING JOB_SYSTEM_EXPORT NOMINMAX)
if(MSVC)
    foreach(core_target IN ITEMS EntJoyJobSystemCore EntJoyJobSystemExports)
        target_compile_options(${core_target} PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2)
        target_compile_definitions(${core_target} PRIVATE NDEBUG)
    endforeach()
endif()

add_executable(JobSystemTests
    JobSystemTests.cpp
)
target_link_libraries(JobSystemTests PRIVATE EntJoyJobSystemCore)

add_executable(ConfigStartupTests
    ConfigStartupTests.cpp
)
target_link_libraries(ConfigStartupTests PRIVATE EntJoyJobSystemCore)

add_executable(AssistLifetimeTests
    AssistLifetimeTests.cpp
)
target_link_libraries(AssistLifetimeTests PRIVATE EntJoyJobSystemCore)

add_executable(ChaseLevIntegrationTests
    ChaseLevIntegrationTests.cpp
)
target_link_libraries(ChaseLevIntegrationTests PRIVATE EntJoyJobSystemCore)

add_executable(SparseTileDequeTests
    SparseTileDequeTests.cpp
)

add_executable(SparseTileDequeSmoketest
    SparseTileDequeSmoketest.cpp
)

add_executable(SparseTileDequeTrace
    SparseTileDequeTrace.cpp
)

add_executable(MPMCInjectorTests
    MPMCInjectorTests.cpp
)

add_executable(JobContextPoolTests JobContextPoolTests.cpp)
add_executable(EntityMatchMaskTests EntityMatchMaskTests.cpp)
add_executable(NativeListGrowthTests NativeListGrowthTests.cpp)
target_compile_definitions(NativeListGrowthTests PRIVATE JOB_SYSTEM_EXPORT)
target_include_directories(JobContextPoolTests PRIVATE ../../src/NativeDll)
if(MSVC)
    target_compile_options(JobContextPoolTests PRIVATE /utf-8 /O2)
    target_compile_definitions(JobContextPoolTests PRIVATE NOMINMAX)
endif()

# Item 8：亲和掩码纯函数（ThreadAffinity.h）单测 —— 纯头文件，不链接 JobSystem 源码。
add_executable(AffinityMaskTests
    AffinityMaskTests.cpp
)

# Test3 覆盖"提交 defer 窗口"的**公开**契约（JobSystem_SubmitDeferBump/Flush）⇒ 需链接 Exports.cpp。
add_executable(ShutdownFinalizeTests
    ShutdownFinalizeTests.cpp
)
target_link_libraries(ShutdownFinalizeTests PRIVATE EntJoyJobSystemCore EntJoyJobSystemExports)

# Item 1（打包 plain IJob 批）：链接 Exports.cpp 以便同时覆盖导出层的 run 分组逻辑。
add_executable(PackedBatchTests
    PackedBatchTests.cpp
)
target_link_libraries(PackedBatchTests PRIVATE EntJoyJobSystemCore EntJoyJobSystemExports)

add_executable(CopiedContextTests
    CopiedContextTests.cpp
)
target_link_libraries(CopiedContextTests PRIVATE EntJoyJobSystemCore EntJoyJobSystemExports)
target_include_directories(CopiedContextTests PRIVATE ../../src/NativeDll)
target_compile_definitions(CopiedContextTests PRIVATE ENTJOY_TESTING JOB_SYSTEM_EXPORT NOMINMAX)
if(MSVC)
    target_compile_options(CopiedContextTests PRIVATE /utf-8 /O2 /arch:AVX2)
endif()

add_executable(NativeHandleLifecycleFuzzTests
    NativeHandleLifecycleFuzzTests.cpp
)
target_link_libraries(NativeHandleLifecycleFuzzTests PRIVATE EntJoyJobSystemCore EntJoyJobSystemExports)
target_include_directories(NativeHandleLifecycleFuzzTests PRIVATE ../../src/NativeDll)
target_compile_definitions(NativeHandleLifecycleFuzzTests PRIVATE JOB_SYSTEM_EXPORT NOMINMAX)
if(MSVC)
    target_compile_options(NativeHandleLifecycleFuzzTests PRIVATE /utf-8 /O2 /arch:AVX2 /MP)
endif()

# N12 `ENTJOY_WAKE_POLL` 的存活/饥饿回归测试：丢唤醒是"死锁"而不是崩溃，所以它必须有独立超时判据
# （RunWithTimeout → DumpState → abort）。见该文件头部的形态说明。
add_executable(WakeLivenessTests
    WakeLivenessTests.cpp
)
target_link_libraries(WakeLivenessTests PRIVATE EntJoyJobSystemCore)

target_include_directories(JobSystemTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(ConfigStartupTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(AssistLifetimeTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(ChaseLevIntegrationTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(SparseTileDequeTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(SparseTileDequeSmoketest PRIVATE
    ../../src/NativeDll
)

target_include_directories(SparseTileDequeTrace PRIVATE
    ../../src/NativeDll
)

target_include_directories(MPMCInjectorTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(AffinityMaskTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(ShutdownFinalizeTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(PackedBatchTests PRIVATE
    ../../src/NativeDll
)

target_include_directories(WakeLivenessTests PRIVATE
    ../../src/NativeDll
)

# ── 平台无关的编译定义（`if(MSVC)` 之外！）────────────────────────────────────
# 这两处曾只写在 `if(MSVC)` 分支里 ⇒ Linux/clang 腿（CI 的 linux-sanitizers）编译失败：
#   `PackedBatchTests.cpp:389` / `JobSystemTests.cpp:130` 会**不带门控**直接调用
#   `JobSystem::FailNextBatchStorageAcquireForTests`，而它的声明/定义都在
#   `#ifdef ENTJOY_TESTING` 下（JobSystemInternal.h:912、JobSystem_Tiles.cpp:19/465）
#   ⇒ 该宏在**每个平台**都必须定义，否则报 "no member named ..."。
# `JOB_SYSTEM_EXPORT`：把 Exports.cpp 链进 EXE 的目标用。Windows 上不定义会让 JOB_API
#   展开成 `__declspec(dllimport)` ⇒ C2491；非 Windows 下 JOB_API 是
#   `__attribute__((visibility("default")))`，该宏无副作用（这里一并定义以保持一致）。
target_compile_definitions(JobSystemTests PRIVATE ENTJOY_TESTING)
target_compile_definitions(ShutdownFinalizeTests PRIVATE JOB_SYSTEM_EXPORT)
target_compile_definitions(PackedBatchTests PRIVATE ENTJOY_TESTING JOB_SYSTEM_EXPORT)

if(MSVC)
    # MSVC SDL 会把 CRT deprecated 警告（C4996，如 getenv）升级为 error；
    # _CRT_SECURE_NO_WARNINGS 统一抑制（Clang 不识别该宏，无副作用）。
    add_compile_definitions(_CRT_SECURE_NO_WARNINGS)
    # 源文件为 UTF-8 无 BOM（含中文注释）。不加 /utf-8 时 MSVC 按本地代码页
    # (936) 解析，多字节注释破坏行结构，报出大量与磁盘内容对不上的伪错误。
    target_compile_options(JobSystemTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(JobSystemTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(ConfigStartupTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(ConfigStartupTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(AssistLifetimeTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2)
    target_compile_definitions(AssistLifetimeTests PRIVATE NOMINMAX)

    target_compile_options(ChaseLevIntegrationTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(ChaseLevIntegrationTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(SparseTileDequeTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(SparseTileDequeTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(SparseTileDequeSmoketest PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(SparseTileDequeSmoketest PRIVATE NDEBUG NOMINMAX)

    target_compile_options(SparseTileDequeTrace PRIVATE /utf-8 /Od /arch:AVX2 /MP)
    target_compile_definitions(SparseTileDequeTrace PRIVATE NOMINMAX)

    target_compile_options(MPMCInjectorTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(MPMCInjectorTests PRIVATE NDEBUG NOMINMAX)


    target_compile_options(ShutdownFinalizeTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(ShutdownFinalizeTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(PackedBatchTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(PackedBatchTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(WakeLivenessTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(WakeLivenessTests PRIVATE NDEBUG NOMINMAX)

    target_compile_options(AffinityMaskTests PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2)
    target_compile_definitions(AffinityMaskTests PRIVATE NDEBUG NOMINMAX)
else()
    # Linux/Clang：std::thread 需要 pthread；sanitizer flags 由 CI 的 CMAKE_CXX_FLAGS 传入。
    add_compile_options(-pthread)
    add_link_options(-pthread)
endif()

# All native suites share one CTest manifest across Windows, sanitizers and ARM64.
if(WIN32)
    foreach(level IN ITEMS SSE4 AVX2)
        add_executable(SimdValueShift${level}Tests SimdValueShiftTests.cpp)
        target_include_directories(SimdValueShift${level}Tests PRIVATE ../../src/NativeDll)
        target_compile_definitions(SimdValueShift${level}Tests PRIVATE NOMINMAX)
        if(MSVC)
            target_compile_options(SimdValueShift${level}Tests PRIVATE /utf-8 /O2)
            if(level STREQUAL "AVX2")
                target_compile_options(SimdValueShift${level}Tests PRIVATE /arch:AVX2)
            endif()
        elseif(level STREQUAL "AVX2")
            target_compile_options(SimdValueShift${level}Tests PRIVATE -mavx2)
        else()
            target_compile_options(SimdValueShift${level}Tests PRIVATE -msse4.1)
        endif()
    endforeach()
endif()

add_executable(RoundDigitsBoundaryTests RoundDigitsBoundaryTests.cpp)
target_include_directories(RoundDigitsBoundaryTests PRIVATE ../../src/NativeDll)
if(MSVC)
    target_compile_options(RoundDigitsBoundaryTests PRIVATE /utf-8 /O2)
    target_compile_definitions(RoundDigitsBoundaryTests PRIVATE NOMINMAX)
endif()

add_executable(IntegerDivisionGuardTests IntegerDivisionGuardTests.cpp)
target_include_directories(IntegerDivisionGuardTests PRIVATE ../../src/NativeDll)
if(MSVC)
    target_compile_options(IntegerDivisionGuardTests PRIVATE /utf-8 /O2)
    target_compile_definitions(IntegerDivisionGuardTests PRIVATE NOMINMAX)
endif()

enable_testing()
get_property(test_targets DIRECTORY PROPERTY BUILDSYSTEM_TARGETS)
foreach(test IN LISTS test_targets)
    get_target_property(test_type ${test} TYPE)
    if(test_type STREQUAL "EXECUTABLE")
        add_test(NAME ${test} COMMAND ${test})
        set_tests_properties(${test} PROPERTIES TIMEOUT 180)
    endif()
endforeach()

set_tests_properties(JobSystemTests ChaseLevIntegrationTests PROPERTIES LABELS "JobSystem;Dependencies;Concurrency")
set_tests_properties(AssistLifetimeTests WakeLivenessTests PROPERTIES LABELS "JobSystem;Concurrency;Deadlock")
set_tests_properties(JobContextPoolTests PROPERTIES LABELS "JobSystem;Memory;Concurrency")
set_tests_properties(AffinityMaskTests PROPERTIES LABELS "JobSystem;Affinity")
set_tests_properties(ShutdownFinalizeTests PackedBatchTests CopiedContextTests PROPERTIES LABELS "JobSystem;Lifetime;Memory")
set_tests_properties(MPMCInjectorTests SparseTileDequeTests SparseTileDequeSmoketest SparseTileDequeTrace PROPERTIES LABELS "JobSystem;Concurrency")
if(WIN32)
    set_tests_properties(SimdValueShiftSSE4Tests SimdValueShiftAVX2Tests PROPERTIES LABELS "NativeTranspiler;SIMD")
endif()
