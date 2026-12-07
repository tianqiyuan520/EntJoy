cmake_minimum_required(VERSION 3.20)
project(JobSystemAbiFixture LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(NATIVE_DLL_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../../src/NativeDll")
add_library(NativeDll SHARED
  ${NATIVE_DLL_DIR}/api/Exports.cpp ${NATIVE_DLL_DIR}/jobsystem/JobSystem.cpp
  ${NATIVE_DLL_DIR}/jobsystem/JobSystem_State.cpp ${NATIVE_DLL_DIR}/jobsystem/JobSystem_Tiles.cpp
  ${NATIVE_DLL_DIR}/jobsystem/JobSystem_Scheduler.cpp ${NATIVE_DLL_DIR}/jobsystem/JobProfiler.cpp
  ${NATIVE_DLL_DIR}/debug/JobDebuggerGUI.cpp ${NATIVE_DLL_DIR}/scheduler/ChaseLevScheduler.cpp)
target_include_directories(NativeDll PRIVATE ${NATIVE_DLL_DIR} "${NATIVE_DLL_DIR}/api" "${NATIVE_DLL_DIR}/debug" "${NATIVE_DLL_DIR}/ecs" "${NATIVE_DLL_DIR}/include" "${NATIVE_DLL_DIR}/jobsystem" "${NATIVE_DLL_DIR}/runtime" "${NATIVE_DLL_DIR}/scheduler" "${NATIVE_DLL_DIR}/simd")
target_compile_definitions(NativeDll PRIVATE JOB_SYSTEM_EXPORT NOMINMAX)
set_target_properties(NativeDll PROPERTIES OUTPUT_NAME "NativeDll")
if(MSVC)
  target_compile_options(NativeDll PRIVATE /utf-8 /O2 /MP)
else()
  target_compile_options(NativeDll PRIVATE -O3 -pthread)
endif()
