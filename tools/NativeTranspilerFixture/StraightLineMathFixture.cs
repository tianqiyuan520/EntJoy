using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct SimdStraightLineMathFastestJob : IJobParallelFor
{
    public NativeArray<float> Input, Sin, Cos, Tan, Asin, Acos, Atan, Sinh, Cosh, Tanh, Exp, Log, Log10, Pow, Atan2, Sqrt, Abs, Floor, Ceil, Round, Truncate, LogBase;

    public void Execute(int index)
    {
        float x = Input[index];
        Sin[index] = MathF.Sin(x);
        Cos[index] = MathF.Cos(x);
        Tan[index] = MathF.Tan(x);
        Asin[index] = MathF.Asin(x);
        Acos[index] = MathF.Acos(x);
        Atan[index] = MathF.Atan(x);
        Sinh[index] = MathF.Sinh(x);
        Cosh[index] = MathF.Cosh(x);
        Tanh[index] = MathF.Tanh(x);
        Exp[index] = MathF.Exp(x);
        Log[index] = MathF.Log(x);
        Log10[index] = MathF.Log10(x);
        Pow[index] = MathF.Pow(x, 2.0f);
        Atan2[index] = MathF.Atan2(x, 0.5f);
        Sqrt[index] = MathF.Sqrt(x);
        Abs[index] = MathF.Abs(x);
        Floor[index] = MathF.Floor(x);
        Ceil[index] = MathF.Ceiling(x);
        Round[index] = MathF.Round(x);
        Truncate[index] = MathF.Truncate(x);
        LogBase[index] = MathF.Log(x, 2.0f);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.High)]
public struct SimdStraightLineMathHighJob : IJobParallelFor
{
    public NativeArray<float> Input, Sin, Pow, Atan2;
    public void Execute(int index)
    {
        float x = Input[index];
        Sin[index] = MathF.Sin(x);
        Pow[index] = MathF.Pow(x, 2.0f);
        Atan2[index] = MathF.Atan2(x, 0.5f);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.IEEE)]
public struct SimdStraightLineMathIeeeJob : IJobParallelFor
{
    public NativeArray<float> Input, Sin, Pow, Atan2;
    public void Execute(int index)
    {
        float x = Input[index];
        Sin[index] = MathF.Sin(x);
        Pow[index] = MathF.Pow(x, 2.0f);
        Atan2[index] = MathF.Atan2(x, 0.5f);
    }
}

public static unsafe class StraightLineMathFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        int fastestChecks = 0;
        try
        {
            foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var sin = new NativeArray<float>(length, Allocator.Persistent);
                using var cos = new NativeArray<float>(length, Allocator.Persistent);
                using var tan = new NativeArray<float>(length, Allocator.Persistent);
                using var asin = new NativeArray<float>(length, Allocator.Persistent);
                using var acos = new NativeArray<float>(length, Allocator.Persistent);
                using var atan = new NativeArray<float>(length, Allocator.Persistent);
                using var sinh = new NativeArray<float>(length, Allocator.Persistent);
                using var cosh = new NativeArray<float>(length, Allocator.Persistent);
                using var tanh = new NativeArray<float>(length, Allocator.Persistent);
                using var exp = new NativeArray<float>(length, Allocator.Persistent);
                using var log = new NativeArray<float>(length, Allocator.Persistent);
                using var log10 = new NativeArray<float>(length, Allocator.Persistent);
                using var pow = new NativeArray<float>(length, Allocator.Persistent);
                using var atan2 = new NativeArray<float>(length, Allocator.Persistent);
                using var sqrt = new NativeArray<float>(length, Allocator.Persistent);
                using var abs = new NativeArray<float>(length, Allocator.Persistent);
                using var floor = new NativeArray<float>(length, Allocator.Persistent);
                using var ceil = new NativeArray<float>(length, Allocator.Persistent);
                using var round = new NativeArray<float>(length, Allocator.Persistent);
                using var truncate = new NativeArray<float>(length, Allocator.Persistent);
                using var logBase = new NativeArray<float>(length, Allocator.Persistent);
                float* inputPtr = (float*)input.GetUnsafePtr();
                for (int i = 0; i < length; i++) inputPtr[i] = (i % 17 + 1) * 0.08f;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    var job = new SimdStraightLineMathFastestJob
                    {
                        Input = input, Sin = sin, Cos = cos, Tan = tan, Asin = asin, Acos = acos, Atan = atan,
                        Sinh = sinh, Cosh = cosh, Tanh = tanh, Exp = exp, Log = log, Log10 = log10, Pow = pow,
                        Atan2 = atan2, Sqrt = sqrt, Abs = abs, Floor = floor, Ceil = ceil, Round = round, Truncate = truncate, LogBase = logBase
                    };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        float x = inputPtr[i];
                        Check(x, sin[i], MathF.Sin(x), 2e-3f, "sin", i);
                        Check(x, cos[i], MathF.Cos(x), 2e-3f, "cos", i);
                        Check(x, tan[i], MathF.Tan(x), 3e-3f, "tan", i);
                        Check(x, asin[i], MathF.Asin(x), 2e-3f, "asin", i);
                        Check(x, acos[i], MathF.Acos(x), 2e-3f, "acos", i);
                        Check(x, atan[i], MathF.Atan(x), 2e-3f, "atan", i);
                        Check(x, sinh[i], MathF.Sinh(x), 3e-3f, "sinh", i);
                        Check(x, cosh[i], MathF.Cosh(x), 3e-3f, "cosh", i);
                        Check(x, tanh[i], MathF.Tanh(x), 2e-3f, "tanh", i);
                        Check(x, exp[i], MathF.Exp(x), 2e-3f, "exp", i);
                        Check(x, log[i], MathF.Log(x), 2e-3f, "log", i);
                        Check(x, log10[i], MathF.Log10(x), 2e-3f, "log10", i);
                        Check(x, pow[i], MathF.Pow(x, 2.0f), 2e-3f, "pow", i);
                        Check(x, atan2[i], MathF.Atan2(x, 0.5f), 2e-3f, "atan2", i);
                        Check(x, sqrt[i], MathF.Sqrt(x), 1e-5f, "sqrt", i);
                        Check(x, abs[i], MathF.Abs(x), 1e-6f, "abs", i);
                        Check(x, floor[i], MathF.Floor(x), 1e-6f, "floor", i);
                        Check(x, ceil[i], MathF.Ceiling(x), 1e-6f, "ceil", i);
                        Check(x, round[i], MathF.Round(x), 1e-6f, "round", i);
                        Check(x, truncate[i], MathF.Truncate(x), 1e-6f, "truncate", i);
                        Check(x, logBase[i], MathF.Log(x, 2.0f), 3e-3f, "log_base2", i);
                        fastestChecks += 21;
                    }
                }
            }
            Console.WriteLine($"[PASS] StraightLine Fastest math: {fastestChecks} native comparisons");

            foreach (bool high in new[] { true, false })
            {
                int tierChecks = 0;
                foreach (int length in new[] { 1, 7, 8, 9, 17, 33 })
                {
                    using var input = new NativeArray<float>(length, Allocator.Persistent);
                    using var sin = new NativeArray<float>(length, Allocator.Persistent);
                    using var pow = new NativeArray<float>(length, Allocator.Persistent);
                    using var atan2 = new NativeArray<float>(length, Allocator.Persistent);
                    float* inputPtr = (float*)input.GetUnsafePtr();
                    for (int i = 0; i < length; i++) inputPtr[i] = (i % 17 + 1) * 0.08f;
                    foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                    {
                        if (high)
                        {
                            var job = new SimdStraightLineMathHighJob { Input = input, Sin = sin, Pow = pow, Atan2 = atan2 };
                            RunRange(library, ref job, length, chunk);
                        }
                        else
                        {
                            var job = new SimdStraightLineMathIeeeJob { Input = input, Sin = sin, Pow = pow, Atan2 = atan2 };
                            RunRange(library, ref job, length, chunk);
                        }
                        for (int i = 0; i < length; i++)
                        {
                            float x = inputPtr[i];
                            float tolerance = high ? 1e-4f : 2e-5f;
                            Check(x, sin[i], MathF.Sin(x), tolerance, high ? "High sin" : "IEEE sin", i);
                            Check(x, pow[i], MathF.Pow(x, 2.0f), tolerance, high ? "High pow" : "IEEE pow", i);
                            Check(x, atan2[i], MathF.Atan2(x, 0.5f), tolerance, high ? "High atan2" : "IEEE atan2", i);
                            tierChecks += 3;
                        }
                    }
                }
                Console.WriteLine($"[PASS] StraightLine {(high ? "High" : "IEEE")} math: {tierChecks} native comparisons");
                checks += tierChecks;
            }
            checks += fastestChecks;
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void Check(float x, float actual, float expected, float tolerance, string name, int index)
    {
        bool matches = float.IsNaN(expected) ? float.IsNaN(actual) : float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance;
        if (!matches)
            throw new InvalidOperationException($"StraightLine {name} {index} at {x}: {actual} != {expected} (tol {tolerance})");
    }

    private static void RunRange<T>(nint library, ref T job, int length, int chunk) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(
            library, $"SharpNative_Job_NativeTranspilerFixture_{typeof(T).Name}_Execute");
        fixed (T* context = &job)
            for (int start = 0; start < length; start += chunk)
                kernel(context, start, Math.Min(chunk, length - start));
    }
}
