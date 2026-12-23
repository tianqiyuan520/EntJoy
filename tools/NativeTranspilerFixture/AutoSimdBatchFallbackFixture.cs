using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct BatchWhileFallbackAutoSimdJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public int Limit;

    public void Execute(int index)
    {
        int k = 0;
        int sum = 0;
        while (k < Limit)
        {
            sum += (index & 7) + k;
            k++;
        }
        Output[index] = sum;
    }
}

internal static unsafe class AutoSimdBatchFallbackFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            var kernel = (delegate* unmanaged[Cdecl]<void*, int, int, void>)NativeLibrary.GetExport(library,
                "SharpNative_Job_NativeTranspilerFixture_BatchWhileFallbackAutoSimdJob_Execute");
            int checks = 0;
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
                foreach (int limit in new[] { 0, 1, 5, 9 })
                {
                    using var output = new NativeArray<int>(length, Allocator.Persistent);
                    var span = output.AsSpan();
                    for (int i = 0; i < length; i++) span[i] = -999;
                    var job = new BatchWhileFallbackAutoSimdJob { Output = output, Limit = limit };
                    BatchWhileFallbackAutoSimdJob* context = &job;
                    foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                        for (int start = 0; start < length; start += chunk)
                            kernel(context, start, Math.Min(chunk, length - start));
                    for (int i = 0; i < length; i++)
                    {
                        int expected = limit * (i & 7) + limit * (limit - 1) / 2;
                        if (span[i] != expected)
                            throw new InvalidOperationException($"batch control-flow fallback {length}/{limit}/{i}: {span[i]} != {expected}");
                        checks++;
                    }
                }
            Console.WriteLine($"PASS: batch straight-line -> control-flow fallback with while loop: {checks} values");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}
