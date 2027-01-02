#!/usr/bin/env python3
"""Deterministic random C# job generator for the AutoSIMD differential harness.

Each generated program has a [NativeTranspile(AutoSIMD = Enabled)] IJobParallelFor job,
an identical plain C# reference method, and a runner delegate that schedules the native job.
"""

from pathlib import Path
import random
import sys

ROOT = Path(__file__).resolve().parent
OUTPUT = ROOT / "FuzzJobs.g.cs"
INT_JOBS = 24
INT2_JOBS = 8
UINT_JOBS = 16
FLOAT_JOBS = 8
DOUBLE_JOBS = 8
SALT = 0
SALT_STRIDE = 104729


def fconst(value: float) -> str:
    return f"({value:.4f}f)"


def dconst(value: float) -> str:
    return f"({value:.4f})"


def int_body(idx: int):
    r = random.Random(0xE170 + SALT * SALT_STRIDE + idx * 7919)
    kind = idx % 4
    a = r.randint(1, 15)
    b = r.randint(-1000, 1000)
    c = r.randint(-4096, 4096)
    m = r.randint(1, 255)
    s = r.randint(1, 4)
    sh = r.randint(1, 4)
    q = r.randint(1, 255)
    k = r.randint(1, 9)
    m2 = r.randint(1, 255)
    u = r.randint(1, 4)
    k2 = r.randint(1, 7)
    k3 = r.randint(-100, 100)

    if kind == 0:
        return [
            f"int a = unchecked(index * {a} + {b});",
            f"int b = unchecked((x ^ {c}) + (a & {m}));",
            f"int c = unchecked((a << {s}) ^ (b >> {sh}));",
            f"int d = ((c & {q}) != 0) ? unchecked(c + x) : unchecked(c - x);",
            f"int e = unchecked(d * {k} + (b ^ a));",
            f"int f = unchecked((e & {m2}) + (a >>> {u}));",
            f"int result = unchecked((f * {k2}) ^ (d + ({k3})) ^ (b - c));",
        ]
    if kind == 1:
        return [
            f"int a = unchecked(index * {a} + {b});",
            f"int b = unchecked((x & {m}) ^ (a >> {s}));",
            f"int c = (b > {c % 64}) ? unchecked(a + b) : unchecked(a - b);",
            f"int d = (((c ^ {q}) & 1) != 0) ? unchecked(c * {k}) : unchecked(c + x);",
            f"int result = unchecked(d ^ b ^ a ^ {k3});",
        ]
    if kind == 2:
        return [
            f"int a = unchecked(x + index * {a});",
            f"int b = unchecked((a << {s}) ^ (x >> {sh}));",
            f"int c = {c};",
            f"if ((a & {m}) != 0) {{ c = unchecked(b + {c}); }} else {{ c = unchecked(b - {c}); }}",
            f"int result = unchecked(c ^ (a * {k}) ^ {k3});",
        ]
    return [
        f"int acc = unchecked(x + {b});",
        f"for (int k = 0; k < 3; k++) {{ acc = unchecked(acc * 33 + index + k * {a}); }}",
        f"int result = unchecked(acc ^ (index << {s}) ^ {k3});",
    ]


def uint_body(idx: int):
    r = random.Random(0xE171 + SALT * SALT_STRIDE + idx * 7919)
    kind = idx % 4
    a = r.randint(1, 15)
    b = r.randint(0, 1000)
    c = r.randint(0, 65535)
    m = r.randint(1, 255)
    s = r.randint(1, 4)
    sh = r.randint(1, 4)
    q = r.randint(1, 255)
    k = r.randint(1, 9)
    k3 = r.randint(0, 100)
    csmall = c % 64

    if kind == 0:
        return [
            f"uint a = unchecked((uint)index * {a}u + {b}u);",
            f"uint b = unchecked((x ^ {c}u) + (a & {m}u));",
            f"uint c = unchecked((a >> {s}) ^ (b >>> {sh}));",
            f"uint d = ((c & {q}u) != 0u) ? unchecked(c + x) : unchecked(c - x);",
            f"uint e = unchecked(d * {k}u + (b ^ a));",
            f"uint result = unchecked(e ^ (a >>> {s}) ^ {k3}u);",
        ]
    if kind == 1:
        return [
            f"uint a = unchecked((uint)index * {a}u + {b}u);",
            f"uint b = unchecked((x & {m}u) ^ (a >> {s}));",
            f"uint c = (b > {csmall}u) ? unchecked(a + b) : unchecked(a - b);",
            f"uint d = (((c ^ {q}u) & 1u) != 0u) ? unchecked(c * {k}u) : unchecked(c + x);",
            f"uint result = unchecked(d ^ b ^ a ^ {k3}u);",
        ]
    if kind == 2:
        return [
            f"uint a = unchecked(x + {b}u);",
            f"for (int k = 0; k < 3; k++) {{ a = unchecked(a * 33u + (uint)index + (uint)k * {a}u); }}",
            f"uint result = unchecked(a ^ ((uint)index << {s}) ^ {k3}u);",
        ]
    d1 = r.choice([3, 5, 7, 11, 13, 17])
    d2 = r.choice([3, 5, 7, 9, 11])
    d3 = r.choice([3, 5, 7, 11])
    return [
        f"uint a = unchecked((uint)index * {a}u + {b}u);",
        f"uint b = unchecked((x ^ {c}u) + (a % {d1}u));",
        f"uint c = (a > {csmall}u) ? (a / {d2}u) : (b / {d1}u);",
        f"uint d = unchecked((c + x) % {d3}u + (a >> {s}));",
        "uint result = unchecked(d ^ b ^ a);",
    ]


def int2_body(idx: int):
    r = random.Random(0xE172 + SALT * SALT_STRIDE + idx * 7919)
    a = r.randint(1, 15)
    s = r.randint(1, 4)
    m = r.randint(1, 255)
    k3 = r.randint(-100, 100)
    if idx % 2 == 0:
        return [
            f"int a = unchecked(x + index * {a});",
            f"int b = unchecked(y ^ (a >> {s}));",
            f"int c = (b > y) ? unchecked(a + b) : unchecked(a - b);",
            f"int d = ((c & {m}) != 0) ? unchecked(c + x) : unchecked(c - y);",
            f"int result = unchecked(d ^ b ^ y ^ {k3});",
        ]
    return [
        "int acc = unchecked(x + y);",
        "for (int k = 0; k < 3; k++)",
        "{",
        "    if (((acc >> k) & 1) != 0) { acc = unchecked(acc * 33 + x + k); }",
        f"    else {{ acc = unchecked(acc - y + k * {a}); }}",
        "}",
        f"int result = unchecked(acc ^ (index << {s}) ^ {k3});",
    ]


def float_body(idx: int):
    r = random.Random(0xF10A7 + SALT * SALT_STRIDE + idx * 7919)
    kind = idx % 2
    a = r.randint(-8, 8) / 4.0
    b = r.randint(-8, 8) / 4.0
    c = r.randint(-8, 8) / 4.0
    d = r.randint(-8, 8) / 4.0
    e = r.randint(-8, 8) / 4.0
    k = r.randint(1, 8) / 4.0

    if kind == 0:
        return [
            f"float a = x * {fconst(a)} + {fconst(b)};",
            f"float b = (x - {fconst(c)}) * {fconst(d)};",
            f"float c = (a > b) ? a : b;",
            f"float d = (c * {fconst(k)}) - (a + b);",
            f"float result = (d * {fconst(e)}) + (c * {fconst(a)});",
        ]
    return [
        f"float a = x + (float)index * {fconst(a)};",
        f"float b = x - (float)index * {fconst(b)};",
        f"float c = (a * b) > {fconst(c)} ? a : b;",
        f"float result = c * {fconst(k)} + ({fconst(d)} - x);",
    ]


def double_body(idx: int):
    r = random.Random(0xD0B1E + SALT * SALT_STRIDE + idx * 7919)
    kind = idx % 2
    a = r.randint(-8, 8) / 4.0
    b = r.randint(-8, 8) / 4.0
    c = r.randint(-8, 8) / 4.0
    d = r.randint(-8, 8) / 4.0
    e = r.randint(-8, 8) / 4.0
    k = r.randint(1, 8) / 4.0

    if kind == 0:
        return [
            f"double a = x * {dconst(a)} + {dconst(b)};",
            f"double b = (x - {dconst(c)}) * {dconst(d)};",
            f"double c = (a > b) ? a : b;",
            f"double d = (c * {dconst(k)}) - (a + b);",
            f"double result = (d * {dconst(e)}) + (c * {dconst(a)});",
        ]
    return [
        f"double a = x + (double)index * {dconst(a)};",
        f"double b = x - (double)index * {dconst(b)};",
        f"double c = (a * b) > {dconst(c)} ? a : b;",
        f"double result = c * {dconst(k)} + ({dconst(d)} - x);",
    ]


def emit_family(out, entries, type_name, array_suffix):
    for i, body in enumerate(entries):
        out.append("[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]")
        out.append(f"public struct Fuzz{array_suffix}Job{i} : IJobParallelFor")
        out.append("{")
        out.append(f"    public NativeArray<{type_name}> Input;")
        out.append(f"    public NativeArray<{type_name}> Output;")
        out.append("")
        out.append("    public void Execute(int index)")
        out.append("    {")
        out.append(f"        {type_name} x = Input[index];")
        out.append("\n".join("        " + line for line in body))
        out.append("        Output[index] = result;")
        out.append("    }")
        out.append("}")
        out.append("")

    out.append(f"public static class Fuzz{array_suffix}References")
    out.append("{")
    for i, body in enumerate(entries):
        out.append(f"    public static {type_name} FuzzRef{i}(int index, {type_name} x)")
        out.append("    {")
        out.append("\n".join("        " + line for line in body))
        out.append("        return result;")
        out.append("    }")
        out.append("")
    out.append("}")
    out.append("")

    out.append(f"public static class Fuzz{array_suffix}Generated")
    out.append("{")
    out.append(f"    public static readonly Func<int, {type_name}, {type_name}>[] References =")
    out.append("    {")
    for i in range(len(entries)):
        out.append(f"        Fuzz{array_suffix}References.FuzzRef{i},")
    out.append("    };")
    out.append("")
    out.append(f"    public static readonly Action<NativeArray<{type_name}>, NativeArray<{type_name}>, int, int>[] Runners =")
    out.append("    {")
    for i in range(len(entries)):
        out.append("        (input, output, length, batch) =>")
        out.append("        {")
        out.append(f"            var job = new Fuzz{array_suffix}Job{i} {{ Input = input, Output = output }};")
        out.append("            job.Schedule(length, batch).Complete();")
        out.append("        },")
    out.append("    };")
    out.append("}")
    out.append("")


def emit_two_input_family(out, entries):
    for i, body in enumerate(entries):
        out.append("[NativeTranspile(Target = BackendTarget.Cpp, AutoSIMD = AutoSIMD.Enabled)]")
        out.append(f"public struct FuzzInt2Job{i} : IJobParallelFor")
        out.append("{")
        out.append("    public NativeArray<int> Input;")
        out.append("    public NativeArray<int> Input2;")
        out.append("    public NativeArray<int> Output;")
        out.append("")
        out.append("    public void Execute(int index)")
        out.append("    {")
        out.append("        int x = Input[index];")
        out.append("        int y = Input2[index];")
        out.append("\n".join("        " + line for line in body))
        out.append("        Output[index] = result;")
        out.append("    }")
        out.append("}")
        out.append("")

    out.append("public static class FuzzInt2References")
    out.append("{")
    for i, body in enumerate(entries):
        out.append(f"    public static int FuzzRef{i}(int index, int x, int y)")
        out.append("    {")
        out.append("\n".join("        " + line for line in body))
        out.append("        return result;")
        out.append("    }")
        out.append("")
    out.append("}")
    out.append("")

    out.append("public static class FuzzInt2Generated")
    out.append("{")
    out.append("    public static readonly Func<int, int, int, int>[] References =")
    out.append("    {")
    for i in range(len(entries)):
        out.append(f"        FuzzInt2References.FuzzRef{i},")
    out.append("    };")
    out.append("")
    out.append("    public static readonly Action<NativeArray<int>, NativeArray<int>, NativeArray<int>, int, int>[] Runners =")
    out.append("    {")
    for i in range(len(entries)):
        out.append("        (input, input2, output, length, batch) =>")
        out.append("        {")
        out.append(f"            var job = new FuzzInt2Job{i} {{ Input = input, Input2 = input2, Output = output }};")
        out.append("            job.Schedule(length, batch).Complete();")
        out.append("        },")
    out.append("    };")
    out.append("}")
    out.append("")


def generate() -> str:
    out = []
    out.append("// <auto-generated>")
    out.append("// Generated by tests/NativeTranspilerFuzz/generate.py. Do not edit by hand.")
    out.append("// Deterministic random AutoSIMD differential programs and their C# references.")
    out.append("using System;")
    out.append("using EntJoy.Collections;")
    out.append("using EntJoy.JobSystem;")
    out.append("using NativeTranspiler;")
    out.append("")

    emit_family(out, [int_body(i) for i in range(INT_JOBS)], "int", "")
    emit_two_input_family(out, [int2_body(i) for i in range(INT2_JOBS)])
    emit_family(out, [uint_body(i) for i in range(UINT_JOBS)], "uint", "Uint")
    emit_family(out, [float_body(i) for i in range(FLOAT_JOBS)], "float", "Float")
    emit_family(out, [double_body(i) for i in range(DOUBLE_JOBS)], "double", "Double")
    return "\n".join(out)


def main():
    global SALT
    arguments = sys.argv[1:]
    if "--salt" in arguments:
        index = arguments.index("--salt")
        if index + 1 >= len(arguments):
            print("FAIL: --salt requires an integer value")
            return 2
        try:
            SALT = int(arguments[index + 1])
        except ValueError:
            print("FAIL: --salt must be an integer")
            return 2
    text = generate()
    if "--check" in arguments:
        if not OUTPUT.exists() or OUTPUT.read_text(encoding="utf-8") != text:
            print("FAIL: FuzzJobs.g.cs is out of date; run generate.py")
            return 1
        print(f"PASS: FuzzJobs.g.cs matches generator salt={SALT} ({INT_JOBS} int, {INT2_JOBS} int2, {UINT_JOBS} uint, {FLOAT_JOBS} float, {DOUBLE_JOBS} double jobs)")
        return 0
    OUTPUT.write_text(text, encoding="utf-8", newline="\n")
    print(f"wrote salt={SALT} ({INT_JOBS} int, {INT2_JOBS} int2, {UINT_JOBS} uint, {FLOAT_JOBS} float, {DOUBLE_JOBS} double jobs) to {OUTPUT}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
