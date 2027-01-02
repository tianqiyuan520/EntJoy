#!/usr/bin/env python3
"""Keep ABI and package-version claims in sync across code, fixtures, and public docs."""

from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
errors = []


def read(relative):
    path = ROOT / relative
    try:
        return path.read_text(encoding="utf-8")
    except OSError as exc:
        errors.append(f"cannot read {relative}: {exc}")
        return ""


def grab(pattern, text, label, flags=0):
    match = re.search(pattern, text, flags)
    if not match:
        errors.append(f"missing {label}")
        return None
    return int(match.group(1))


core = read("src/EntJoy.Jobs/Native/NativeJobCore.cs")
cs_abi = grab(r"ExpectedJobSystemAbiVersion\s*=\s*(\d+)\s*;", core, "ExpectedJobSystemAbiVersion")
cs_kernel = grab(r"ExpectedNativeTranspiledAbiVersion\s*=\s*(\d+)\s*;", core, "ExpectedNativeTranspiledAbiVersion")

exports = read("src/NativeDll/api/Exports.cpp")
cpp_abi = grab(r"uint32_t\s+JobSystem_GetAbiVersion\s*\(\s*\)\s*\{.*?return\s+(\d+)u?\s*;", exports,
               "JobSystem_GetAbiVersion return", re.S)

generator = read("src/NativeTranspiler/Analyzer/Generation/NativeTranspilerGenerator.Orchestration.cs")
generator_kernel = grab(r"NativeTranspiled_GetAbiVersion\(\)\s*\{\s*return\s+(\d+)u;\s*\}", generator,
                        "generated NativeTranspiled_GetAbiVersion", re.S)

stage4 = read("tools/JobSystemBugTests/Stage4_AbiCompatibility/Program.cs")
stage4_abi = grab(r"if\s*\(\s*version\s*!=\s*(\d+)\s*\)", stage4, "Stage4 ABI assertion")

stub = read("tools/JobSystemBugTests/Stage11_AbiFixture/stub_no_allocator.cpp")
stub_abi = grab(r"JobSystem_GetAbiVersion\(\)\s*\{\s*return\s+(\d+)u?\s*;", stub, "Stage11 stub ABI return", re.S)

native_claims = [("Exports.cpp", cpp_abi), ("Stage4 fixture", stage4_abi), ("Stage11 stub", stub_abi)]
for label, value in native_claims:
    if value is not None and cs_abi is not None and value != cs_abi:
        errors.append(f"JobSystem ABI mismatch: C# {cs_abi} vs {label} {value}")
if generator_kernel is not None and cs_kernel is not None and generator_kernel != cs_kernel:
    errors.append(f"NativeTranspiled ABI mismatch: C# {cs_kernel} vs generator {generator_kernel}")

contracts = read("docs/public/Runtime-Contracts-and-Known-Limitations.md")
matrix = read("docs/public/Production-Support-Matrix.md")
for name, text in (("Runtime-Contracts", contracts), ("Production-Support-Matrix", matrix)):
    if cs_abi is not None and f"ABI {cs_abi}" not in text:
        errors.append(f"{name} does not mention ABI {cs_abi}")
    if cs_kernel is not None and f"ABI {cs_kernel}" not in text:
        errors.append(f"{name} does not mention ABI {cs_kernel}")

props = read("src/Directory.Build.props")
version_match = re.search(r"<EntJoyVersion>\s*([^<]+?)\s*</EntJoyVersion>", props)
version = version_match.group(1).strip() if version_match else None
if version is None:
    errors.append("missing EntJoyVersion in src/Directory.Build.props")
else:
    for name in ("README.md", "README.en.md"):
        if f"**{version}**" not in read(name):
            errors.append(f"{name} does not mention package version **{version}**")

if errors:
    print("FAIL: contract constant drift:")
    for error in errors:
        print("  - " + error)
    sys.exit(1)

print(f"PASS: ABI {cs_abi}/{cs_kernel} and package version {version} are consistent across code, fixtures, and docs")
