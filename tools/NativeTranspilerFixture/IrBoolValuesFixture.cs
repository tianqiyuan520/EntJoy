using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdBoolValuesJob : IJobParallelFor
{
    public NativeArray<int> Output;
    public bool Active;

    public void Execute(int index)
    {
        bool Active = (index & 1) == 0;
        bool other = index < 3;
        Active = !Active;
        bool result = Active && other;
        bool selected = other ? Active : !Active;
        Output[index] = (result || selected) && (Active == other) ? 11 : 22;
    }
}

public static unsafe class IrBoolValuesFixture
{
    public static void Run()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        int checks = 0;
        try
        {
            foreach (int length in new[] { 1, 7, 8, 9, 17, 129 })
            {
                using var output = new NativeArray<int>(length, Allocator.Persistent);
                foreach (bool fieldValue in new[] { false, true })
                foreach (int chunk in new[] { 1, 7, 8, 13, 127 })
                {
                    for (int i = 0; i < length; i++) ((int*)output.GetUnsafePtr())[i] = -999;
                    var job = new SimdBoolValuesJob { Output = output, Active = fieldValue };
                    RunRange(library, ref job, length, chunk);
                    for (int i = 0; i < length; i++)
                    {
                        bool active = (i & 1) == 0;
                        bool other = i < 3;
                        active = !active;
                        bool result = active && other;
                        bool selected = other ? active : !active;
                        int expected = (result || selected) && (active == other) ? 11 : 22;
                        if (output[i] != expected)
                            throw new InvalidOperationException($"bool values {i}: {output[i]} != {expected}");
                        checks++;
                    }
                }
            }
            Console.WriteLine($"[PASS] IR boolean values: {checks} native comparisons");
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
