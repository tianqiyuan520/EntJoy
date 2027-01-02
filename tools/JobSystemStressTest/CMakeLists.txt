cmake_minimum_required(VERSION 3.20)
project(JobSystemStressTest LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# ── 源文件 ──
set(NATIVE_DLL_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../src/NativeDll")
include("${NATIVE_DLL_DIR}/JobsCoreSources.cmake")

add_executable(JobSystemStressTest
    src/StressTest.cpp
    ${ENTJOY_JOBSYSTEM_CORE_SOURCES}
)

target_include_directories(JobSystemStressTest PRIVATE
    ${NATIVE_DLL_DIR} ${NATIVE_DLL_DIR}/jobsystem ${NATIVE_DLL_DIR}/scheduler
    ${NATIVE_DLL_DIR}/debug ${NATIVE_DLL_DIR}/include ${NATIVE_DLL_DIR}/ecs ${NATIVE_DLL_DIR}/simd
)

if(MSVC)
    target_compile_options(JobSystemStressTest PRIVATE /utf-8 /O2 /Ob2 /Oi /Ot /arch:AVX2 /MP)
    target_compile_definitions(JobSystemStressTest PRIVATE NDEBUG NOMINMAX)
else()
    target_compile_options(JobSystemStressTest PRIVATE -O3 -march=native -pthread)
    target_compile_definitions(JobSystemStressTest PRIVATE NDEBUG NOMINMAX)
endif()
