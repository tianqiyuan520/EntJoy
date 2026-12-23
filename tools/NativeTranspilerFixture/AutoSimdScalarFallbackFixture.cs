using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

// Cross-index output read cannot be vectorized safely; both AutoSIMD entries must fall back to scalar.
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct AutoSimdScalarFallbackJob : IJobParallelFor
{
    public NativeArray<int> Input;
    public NativeArray<int> Output;

    public void Execute(int index)
    {
        int previous = index == 0 ? 1 : Output[index - 1];
        Output[index] = previous + Input[index];
    }
}

internal static unsafe class AutoSimdScalarFallbackFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_AutoSimdScalarFallbackJob_Execute");
            int checks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 33, 129 })
            {
                using var input = new NativeArray<int>(length, Allocator.Persistent);
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                var inputSpan = input.AsSpan();
                var outputSpan = output.AsSpan();
                for (int i = 0; i < length; i++)
                {
                    inputSpan[i] = (i * 37) - 17;
                    outputSpan[i] = -999;
                }

                var job = new AutoSimdScalarFallbackJob { Input = input, Output = output };
                AutoSimdScalarFallbackJob* context = &job;
                kernel(context, 0, length);

                int expected = 1;
                for (int i = 0; i < length; i++)
                {
                    expected += inputSpan[i];
                    if (outputSpan[i] != expected)
                        throw new InvalidOperationException(
                            $"AutoSIMD scalar fallback {length}/{i}: {outputSpan[i]} != {expected}");
                    checks++;
                }
            }
            Console.WriteLine($"PASS: AutoSIMD scalar fallback preserves cross-index dependency: {checks} values");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}
