using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

// Host writes the reference before scheduling; the native job only reads Value.
[NativeTranspile(AutoSIMD = AutoSIMD.Disabled)]
public struct NativeReferenceReadJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Reference.Value + 1;
        Output[1] = Reference.Value * 2;
    }
}

// Same read-only Value access through the ISPC backend's element pointer ABI.
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeReferenceIspcReadJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Reference.Value + 1;
        Output[1] = Reference.Value * 2;
    }
}

// AutoSIMD.Enabled stays on the C++ backend; container reads must not force Disabled.
[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct NativeReferenceAutoSimdReadJob : IJob
{
    public NativeReference<int> Reference;
    public NativeArray<int> Output;

    public void Execute()
    {
        Output[0] = Reference.Value + 1;
        Output[1] = Reference.Value * 2;
    }
}

internal static class NativeReferenceFixture
{
    public static void Run()
    {
        var reference = new NativeReference<int>(41, Allocator.Persistent);
        try
        {
            using var output = new NativeArray<int>(2, Allocator.Persistent);
            var job = new NativeReferenceReadJob { Reference = reference, Output = output };
            job.Schedule().Complete();
            if (output[0] != 42 || output[1] != 82)
                throw new InvalidOperationException(
                    $"NativeReference native job mismatch: {output[0]}, {output[1]}");
            Console.WriteLine($"PASS: NativeReference native job read Value: {output[0]}, {output[1]}");

            using var ispcOutput = new NativeArray<int>(2, Allocator.Persistent);
            new NativeReferenceIspcReadJob { Reference = reference, Output = ispcOutput }.Schedule().Complete();
            if (ispcOutput[0] != 42 || ispcOutput[1] != 82)
                throw new InvalidOperationException(
                    $"NativeReference ISPC job mismatch: {ispcOutput[0]}, {ispcOutput[1]}");
            Console.WriteLine($"PASS: NativeReference ISPC job read Value: {ispcOutput[0]}, {ispcOutput[1]}");

            using var autoSimdOutput = new NativeArray<int>(2, Allocator.Persistent);
            new NativeReferenceAutoSimdReadJob { Reference = reference, Output = autoSimdOutput }.Schedule().Complete();
            if (autoSimdOutput[0] != 42 || autoSimdOutput[1] != 82)
                throw new InvalidOperationException(
                    $"NativeReference AutoSIMD job mismatch: {autoSimdOutput[0]}, {autoSimdOutput[1]}");
            Console.WriteLine($"PASS: NativeReference AutoSIMD-enabled job read Value: {autoSimdOutput[0]}, {autoSimdOutput[1]}");
        }
        finally
        {
            reference.Dispose();
        }
    }
}
