# AutoSIMD

[中文](README.md) · **English**

Compares C#, scalar C++, AutoSIMD, and ISPC. Eight groups cover arithmetic, math functions, reduction, branching, Gather, movement, stress, and edge cases, alongside Entity/Chunk checks.

The sample source in this directory is currently fully commented out and is not part of the `EntJoySample` build. Runnable AutoSIMD/ISPC checks live in `tools/NativeTranspilerFixture`.

## Run

The directory contains benchmark source. Run the scalar C++, AutoSIMD, and ISPC numerical and ECS writeback checks from the repository root:

```powershell
dotnet run --project tools/NativeTranspilerFixture/NativeTranspilerFixture.csproj -c Release -p:FixtureIspc=true
```

The ISPC checks require `ispc` on PATH and a compatible target CPU. See [EntJoySample](../../README.en.md#build-and-run) for build requirements.

## Usage notes

- The generator validates AutoSIMD option/job combinations. A vectorization request does not guarantee SIMD; inspect diagnostics and machine code.
- [gen_llvm_ir.bat](gen_llvm_ir.bat) emits textual IR for the first five ISPC groups. Set its ISPC path to your local installation first.

[C++/AutoSIMD rules](../../../../docs/public/Cpp-AutoSIMD-Translation.md) · [ISPC rules](../../../../docs/public/ISPC-Translation.md) · [Diagnostics](../../../../docs/public/NativeTranspiler-Boundaries-and-Diagnostics.md) (Chinese)
