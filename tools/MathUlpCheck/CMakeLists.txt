cmake_minimum_required(VERSION 3.20)
project(MathUlpCheck CXX)

# PROJECT_UTF8_APPLIED: 源文件为 UTF-8 无 BOM 且含中文注释；统一按 UTF-8 读，
# 否则 MSVC 按本地代码页解释会让注释吃掉换行（C2059/C2143 级联错误）。
if(MSVC)
    add_compile_options(/utf-8)
endif()

# 量内联数学实现的误差。ENTJOY_MATH_ISA 选择目标指令集：avx2（默认）/ avx512 / neon。
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

if(NOT DEFINED ENTJOY_NATIVE_DLL_DIR)
    set(ENTJOY_NATIVE_DLL_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../src/NativeDll")
endif()

# 交叉编译时追加的编译选项（例如 armv7 的 -mfpu=neon -mfloat-abi=hard）
set(ENTJOY_MATH_EXTRA_FLAGS "" CACHE STRING "额外编译选项")
separate_arguments(ENTJOY_MATH_EXTRA_FLAGS_LIST UNIX_COMMAND "${ENTJOY_MATH_EXTRA_FLAGS}")

set(ENTJOY_MATH_ISA "avx2" CACHE STRING "目标指令集：avx2 | avx512 | neon")

if(ENTJOY_MATH_ISA STREQUAL "avx512")
    set(ENTJOY_SIMD_DEFS NSIMD_AVX512 NSIMD_WIDTH=16)
    if(MSVC)
        set(ENTJOY_SIMD_FLAGS /arch:AVX512)
    else()
        set(ENTJOY_SIMD_FLAGS -mavx512f -mavx512dq -mavx512vl -mavx2 -mfma)
    endif()
elseif(ENTJOY_MATH_ISA STREQUAL "sse41")
    # 头文件按编译器宏自动判定 NSIMD_SSE4；这里只控制编译开关，不注入 NSIMD_* 定义
    set(ENTJOY_SIMD_DEFS "")
    if(MSVC)
        set(ENTJOY_SIMD_FLAGS /arch:SSE2)
    else()
        # 禁用 AVX/FMA，确保编出来的是 SSE4.1 路径而不是被编译器提升
        set(ENTJOY_SIMD_FLAGS -msse4.1 -mno-avx -mno-avx2 -mno-fma)
    endif()
elseif(ENTJOY_MATH_ISA STREQUAL "auto")
    # 由头文件按编译器宏自行判定（交叉编译 AArch32 等场景）
    set(ENTJOY_SIMD_DEFS "")
    set(ENTJOY_SIMD_FLAGS "")
elseif(ENTJOY_MATH_ISA STREQUAL "neon")
    set(ENTJOY_SIMD_DEFS NSIMD_NEON NSIMD_WIDTH=4)
    set(ENTJOY_SIMD_FLAGS "")
else()
    set(ENTJOY_SIMD_DEFS NSIMD_AVX2 NSIMD_WIDTH=8)
    if(MSVC)
        set(ENTJOY_SIMD_FLAGS /arch:AVX2)
    else()
        set(ENTJOY_SIMD_FLAGS -mavx2 -mfma)
    endif()
endif()

if(MSVC)
    set(ENTJOY_BASE_FLAGS /O2 /fp:precise)
else()
    # -no-pie：Intel SDE 的 PIN 运行时在 PIE 可执行文件上会 SIGSEGV
    set(ENTJOY_BASE_FLAGS -O2 -ffp-contract=off -fno-pie)
endif()

# 所有目标共用一套宏与编译选项，只有精度档不同
function(entjoy_math_target name source precision)
    add_executable(${name} ${source})
    target_compile_definitions(${name} PRIVATE ${ENTJOY_SIMD_DEFS} SIMD_MATH_PRECISION=${precision} NDEBUG NOMINMAX)
    target_compile_options(${name} PRIVATE ${ENTJOY_BASE_FLAGS} ${ENTJOY_SIMD_FLAGS} ${ENTJOY_MATH_EXTRA_FLAGS_LIST})
    # 头文件按模块分散在子目录里，逐个子目录加入搜索路径。
target_include_directories(${name} PRIVATE
    "${ENTJOY_NATIVE_DLL_DIR}"
    "${ENTJOY_NATIVE_DLL_DIR}/api"
    "${ENTJOY_NATIVE_DLL_DIR}/debug"
    "${ENTJOY_NATIVE_DLL_DIR}/ecs"
    "${ENTJOY_NATIVE_DLL_DIR}/include"
    "${ENTJOY_NATIVE_DLL_DIR}/jobsystem"
    "${ENTJOY_NATIVE_DLL_DIR}/runtime"
    "${ENTJOY_NATIVE_DLL_DIR}/scheduler"
    "${ENTJOY_NATIVE_DLL_DIR}/simd")
    if(NOT MSVC)
        target_link_options(${name} PRIVATE -no-pie)
    endif()
endfunction()

entjoy_math_target(MathUlpCheck      ulp.cpp   1)
entjoy_math_target(MathUlpCheckHigh  ulp.cpp   2)

# 吞吐对照只在 AVX2 上编译：bench.cpp 直接用了 AVX2 intrinsics 与 NEON/AVX512 无关
entjoy_math_target(MathDomainCheckIEEE domain.cpp 3)
entjoy_math_target(MathUlpCheckIEEE  ulp.cpp 3)
entjoy_math_target(MathDomainCheck    domain.cpp 1)
entjoy_math_target(MathDomainCheckHigh domain.cpp 2)
entjoy_math_target(MathExpBench      bench.cpp 1)
entjoy_math_target(MathHighBench     bench.cpp 2)
