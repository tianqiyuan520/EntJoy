#!/usr/bin/env python3
"""Fail when a native CMake project drifts from src/NativeDll/JobsCoreSources.cmake."""

from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
MANIFEST = ROOT / "src" / "NativeDll" / "JobsCoreSources.cmake"
SKIP_DIRS = {".git", "artifacts", "bin", "obj", "thirdParty", "third_party", "node_modules"}

CORE_NAMES = (
    "JobSystem.cpp",
    "JobSystem_Error.cpp",
    "JobSystem_State.cpp",
    "JobSystem_Tiles.cpp",
    "JobSystem_Scheduler.cpp",
    "JobProfiler.cpp",
    "JobDebuggerGUI.cpp",
    "ChaseLevScheduler.cpp",
    "Exports.cpp",
)

manifest_text = MANIFEST.read_text(encoding="utf-8")
missing = [name for name in CORE_NAMES if f"/{name}" not in manifest_text and f'"{name}"' not in manifest_text]
if missing:
    print(f"FAIL: JobsCoreSources.cmake is missing: {', '.join(missing)}")
    sys.exit(1)

checked = 0
errors = []
for path in ROOT.rglob("CMakeLists.txt"):
    if any(part in SKIP_DIRS for part in path.parts):
        continue
    if "NativeTranspiler_Generated" in str(path.relative_to(ROOT)):
        continue
    text = path.read_text(encoding="utf-8", errors="ignore")
    references_core = ("JobsCoreSources.cmake" in text or any(name in text for name in CORE_NAMES)
                       or "/jobsystem/*.cpp" in text)
    if not references_core:
        continue
    checked += 1
    rel = path.relative_to(ROOT)
    if "JobsCoreSources.cmake" not in text:
        errors.append(f"{rel}: compiles the native jobs core without including JobsCoreSources.cmake")
        continue
    if "ENTJOY_JOBSYSTEM_CORE_SOURCES" not in text:
        errors.append(f"{rel}: includes JobsCoreSources.cmake but does not use ENTJOY_JOBSYSTEM_CORE_SOURCES")
    hardcoded = [name for name in CORE_NAMES if f"/{name}" in text or f'"{name}"' in text]
    if hardcoded:
        errors.append(f"{rel}: hardcodes core sources: {', '.join(hardcoded)}")

if checked == 0:
    errors.append("no CMake project referencing the native jobs core was found")

if errors:
    print("FAIL: native source manifest drift detected:")
    for error in errors:
        print("  - " + error)
    sys.exit(1)

print(f"PASS: {checked} native CMake projects use JobsCoreSources.cmake")
