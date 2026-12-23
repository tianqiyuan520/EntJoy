using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled, MathPrecision = SimdMathPrecision.Fastest)]
public struct SimdStraightLineDoubleMathJob : IJobParallelFor
{
    public NativeArray<double> Input, Trig, Root, Exp, Tan, Log, Log10, Pow, Atan2;
    public void Execute(int index)
    {
        double x = Input[index];
        Trig[index] = Math.Sin(x) + Math.Cos(x);
        Root[index] = Math.Sqrt(x);
        Exp[index] = Math.Exp(x);
        Tan[index] = Math.Tan(x);
        Log[index] = Math.Log(x + 1.0d);
        Log10[index] = Math.Log10(x + 1.0d);
        Pow[index] = Math.Pow(x + 0.25d, 2.5d);
        Atan2[index] = Math.Atan2(x, 0.5d);
    }
}

public static unsafe class DoubleMathFixture
{
    public static void Run()
    {
        nint library = System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            double[] seeds = { 0.0, 0.125, 0.5, 1.0, 2.0, 4.0 };
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<double>(length, Allocator.Persistent);
                using var trig = new NativeArray<double>(length, Allocator.Persistent);
                using var root = new NativeArray<double>(length, Allocator.Persistent);
                using var exp = new NativeArray<double>(length, Allocator.Persistent);
                using var tan = new NativeArray<double>(length, Allocator.Persistent);
                using var log = new NativeArray<double>(length, Allocator.Persistent);
                using var log10 = new NativeArray<double>(length, Allocator.Persistent);
                using var pow = new NativeArray<double>(length, Allocator.Persistent);
                using var atan2 = new NativeArray<double>(length, Allocator.Persistent);
                double* inputPtr = (double*)input.GetUnsafePtr();
                for (int i = 0; i < length; i++) inputPtr[i] = seeds[i % seeds.Length];
                var job = new SimdStraightLineDoubleMathJob { Input = input, Trig = trig, Root = root, Exp = exp,
                    Tan = tan, Log = log, Log10 = log10, Pow = pow, Atan2 = atan2 };
                RunRange(library, ref job, length, 1);
                RunRange(library, ref job, length, 7);
                double* trigPtr = (double*)trig.GetUnsafePtr();
                double* rootPtr = (double*)root.GetUnsafePtr();
                double* expPtr = (double*)exp.GetUnsafePtr();
                double* tanPtr = (double*)tan.GetUnsafePtr();
                double* logPtr = (double*)log.GetUnsafePtr();
                double* log10Ptr = (double*)log10.GetUnsafePtr();
                double* powPtr = (double*)pow.GetUnsafePtr();
                double* atan2Ptr = (double*)atan2.GetUnsafePtr();
                for (int i = 0; i < length; i++)
                {
                    double x = inputPtr[i];
                    Check(trigPtr[i], Math.Sin(x) + Math.Cos(x), "trig", i, length);
                    Check(rootPtr[i], Math.Sqrt(x), "sqrt", i, length);
                    Check(expPtr[i], Math.Exp(x), "exp", i, length);
                    Check(tanPtr[i], Math.Tan(x), "tan", i, length);
                    Check(logPtr[i], Math.Log(x + 1.0), "log", i, length);
                    Check(log10Ptr[i], Math.Log10(x + 1.0), "log10", i, length);
                    Check(powPtr[i], Math.Pow(x + 0.25, 2.5), "pow", i, length);
                    Check(atan2Ptr[i], Math.Atan2(x, 0.5), "atan2", i, length);
                    checks += 8;
                }
            }
        }
        finally { System.Runtime.InteropServices.NativeLibrary.Free(library); }
        Console.WriteLine($"  [PASS] StraightLine double vector Sin/Cos/Sqrt/Exp/Tan/Log/Log10/Pow/Atan2: {checks} native comparisons");
    }

    private static void RunRange<T>(nint library, ref T job, int length, int chunk) where T : unmanaged
    {
        var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<T>(library);
        fixed (T* context = &job)
            for (int start = 0; start < length; start += chunk)
                kernel(context, start, Math.Min(chunk, length - start));
    }

    private static void Check(double actual, double expected, string name, int index, int length)
    {
        double scale = Math.Max(1.0, Math.Abs(expected));
        if (Math.Abs(actual - expected) > 1e-12 * scale || double.IsNaN(actual) != double.IsNaN(expected))
            throw new InvalidOperationException($"StraightLine double {name}[{index}] len={length}: {actual} != {expected}");
    }
}
