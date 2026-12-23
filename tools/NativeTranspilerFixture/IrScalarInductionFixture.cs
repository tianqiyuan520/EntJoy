using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdWrappedIndexExpJob : IJobParallelFor
{
    public NativeArray<float> Input, Output;

    public void Execute(int index)
    {
        for (int k = 0; k < 3; k++) Output[index] = MathF.Exp(Input[index]);
    }
}

public static unsafe class IrScalarInductionFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var input = new NativeArray<float>(length, Allocator.Persistent);
                using var output = new NativeArray<float>(length, Allocator.Persistent);
                var inputPtr = (float*)input.GetUnsafePtr();
                var outputPtr = (float*)output.GetUnsafePtr();
                for (int i = 0; i < length; i++) inputPtr[i] = (i - 5) * 0.25f;
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) outputPtr[i] = -999f;
                    var job = new SimdWrappedIndexExpJob { Input = input, Output = output };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        float expected = MathF.Exp(inputPtr[i]);
                        if (MathF.Abs(outputPtr[i] - expected) > 1e-4f)
                            throw new InvalidOperationException($"wrapped index exp: {outputPtr[i]} != {expected}");
                        checks++;
                    }
                }
            }
            Console.WriteLine($"[PASS] IR scalar-induction wrapped index exp: {checks} native comparisons");
        }
        finally { NativeLibrary.Free(library); }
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
