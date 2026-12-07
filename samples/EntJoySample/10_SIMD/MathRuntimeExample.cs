using EntJoy.Collections;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;

namespace EntJoySample.SIMD;

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct VectorMagnitudeJob : IJobParallelFor
{
    public NativeArray<float2>.ReadOnly Vectors;
    public NativeArray<float> Lengths;

    public void Execute(int index)
    {
        Lengths[index] = math.length(Vectors[index]);
    }
}

internal static class MathRuntimeExample
{
    // 启用这个入口可以验证大分量向量在托管和原生作业中的长度计算。
    // public static void Main()
    // {
    //     JobScheduler.Initialize(new JobConfig { Workers = 2 });
    //     try { Run(); }
    //     finally { JobScheduler.Shutdown(); }
    // }

    private static void Run()
    {
        // 分量和向量长度都在 float 范围内，分量直接平方会溢出。
        var vector = new float2(1e30f, 1e30f);
        using var vectors = new NativeArray<float2>(new[] { vector });
        using var lengths = new NativeArray<float>(1);
        new VectorMagnitudeJob { Vectors = vectors.AsReadOnly(), Lengths = lengths }.Schedule(1).Complete();

        float length = lengths[0];
        var direction = math.normalize(vector);
        if (!float.IsFinite(length) || MathF.Abs(length / math.length(vector) - 1f) > 1e-6f ||
            MathF.Abs(math.length(direction) - 1f) > 1e-6f)
            throw new InvalidOperationException("A finite vector must retain its length and direction.");
        Console.WriteLine($"Mathematics: length={length:G4}, direction=({direction.x:G4}, {direction.y:G4})");
    }
}
