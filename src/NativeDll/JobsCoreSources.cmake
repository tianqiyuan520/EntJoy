# Native jobs core source manifest shared by every CMake project.
# Paths are absolute so projects at different depths can include this file directly.
set(ENTJOY_JOBSYSTEM_CORE_SOURCES
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobSystem.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobSystem_Error.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobSystem_State.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobSystem_Tiles.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobSystem_Scheduler.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/jobsystem/JobProfiler.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/debug/JobDebuggerGUI.cpp"
    "${CMAKE_CURRENT_LIST_DIR}/scheduler/ChaseLevScheduler.cpp"
)
set(ENTJOY_NATIVEDLL_EXPORTS_SOURCE
    "${CMAKE_CURRENT_LIST_DIR}/api/Exports.cpp"
)
