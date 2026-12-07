cmake_minimum_required(VERSION 3.20)
project(JobSystemPerfBench LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(NATIVE_DLL_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../src/NativeDll")
add_executable(JobSystemPerfBench src/PerfBench.cpp
  ${NATIVE_DLL_DIR}/jobsystem/JobSystem.cpp ${NATIVE_DLL_DIR}/jobsystem/JobSystem_State.cpp
  ${NATIVE_DLL_DIR}/jobsystem/JobSystem_Tiles.cpp ${NATIVE_DLL_DIR}/jobsystem/JobSystem_Scheduler.cpp
  ${NATIVE_DLL_DIR}/jobsystem/JobSystem_Error.cpp ${NATIVE_DLL_DIR}/jobsystem/JobProfiler.cpp ${NATIVE_DLL_DIR}/debug/JobDebuggerGUI.cpp
  ${NATIVE_DLL_DIR}/scheduler/ChaseLevScheduler.cpp)
target_include_directories(JobSystemPerfBench PRIVATE
  ${NATIVE_DLL_DIR} ${NATIVE_DLL_DIR}/jobsystem ${NATIVE_DLL_DIR}/scheduler
  ${NATIVE_DLL_DIR}/debug ${NATIVE_DLL_DIR}/include ${NATIVE_DLL_DIR}/ecs ${NATIVE_DLL_DIR}/simd)
if(MSVC)
  target_compile_options(JobSystemPerfBench PRIVATE /utf-8 /O2 /MP)
  target_compile_definitions(JobSystemPerfBench PRIVATE NDEBUG NOMINMAX)
else()
  target_compile_options(JobSystemPerfBench PRIVATE -O3 -pthread)
endif()
