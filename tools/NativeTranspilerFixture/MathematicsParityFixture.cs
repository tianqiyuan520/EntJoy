using System.Runtime.InteropServices;
using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using EntJoy.Mathematics;
using NativeTranspiler;
using NativeTranspiler.Bindings;

namespace NativeTranspilerFixture;

[NativeTranspile]
public struct MathematicsCppJob : IJobParallelFor
{
    public NativeArray<float2> Input, Other, Direction, Minimum, Maximum, Metrics, Distances, Rounded;
    public NativeArray<float2> SystemExtrema, Mixed;
    public NativeArray<float2> SystemRounded, SystemClamp, SystemTranscendental;
    public NativeArray<int2> IntegralInput, IntegralOutput;
    public void Execute(int index)
    {
        float2 a = Input[index], b = Other[index];
        int2 pair = IntegralInput[index];
        Direction[index] = math.normalize(a);
        Minimum[index] = math.min(a, b);
        Maximum[index] = math.max(a, b);
        Metrics[index] = new float2(math.length(a), 3f * math.dot(a, b));
        Distances[index] = new float2(math.distancesq(a.x, b.x), math.distancesq(a, b));
        Rounded[index] = new float2(MathF.Round(a.x), MathF.Abs(b.x));
        SystemExtrema[index] = new float2(MathF.Min(a.x, b.x), MathF.Max(a.y, b.y));
        Mixed[index] = new float2(math.min(0, a.x), math.distancesq(index, b.y));
        SystemRounded[index] = new float2(MathF.Round(digits: 2, x: a.x, mode: MidpointRounding.AwayFromZero),
            MathF.Round(-a.y, MidpointRounding.ToNegativeInfinity));
        SystemClamp[index] = new float2(Math.Clamp(max: 1f, value: a.x, min: float.NaN),
            float.IsInfinity(b.x) || float.IsNaN(b.x) ? b.x : MathF.Floor(b.x));
        SystemTranscendental[index] = new float2(MathF.Pow(a.x, b.y), MathF.Atan2(a.x, b.x));
        int2 magnitude = math.abs(pair);
        int cursor = index;
        int highest = Math.Max(val2: cursor++, val1: cursor);
        IntegralOutput[index] = new int2(magnitude.x, math.clamp(pair.y, 5, -5) + (highest - index));
    }
}

[NativeTranspile]
public struct MathematicsDoubleCppJob : IJobParallelFor
{
    public NativeArray<double> Input, Output;
    public void Execute(int index)
    {
        double a = Input[index], b = Input[index + 1];
        int slot = index * 7;
        Output[slot] = Math.Log(newBase: b, a: a);
        Output[slot + 1] = Math.Log10(a);
        Output[slot + 2] = Math.Sinh(a);
        Output[slot + 3] = Math.Cosh(a);
        Output[slot + 4] = Math.Tanh(a);
        Output[slot + 5] = Math.Round(a, 15, MidpointRounding.ToZero);
        Output[slot + 6] = Math.Clamp(a, double.MinValue, double.MaxValue);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct MathematicsSimdJob : IJobParallelFor
{
    public NativeArray<float2> Input, Other, Direction, Minimum, Maximum, Metrics, Distances, Rounded;
    public NativeArray<float2> SystemExtrema, Mixed;
    public NativeArray<float2> SystemRounded, SystemClamp, SystemTranscendental;
    public NativeArray<int2> IntegralInput, IntegralOutput;
    public void Execute(int index)
    {
        float2 a = Input[index], b = Other[index];
        int2 pair = IntegralInput[index];
        Direction[index] = math.normalize(a);
        Minimum[index] = math.min(a, b);
        Maximum[index] = math.max(a, b);
        Metrics[index] = new float2(math.length(a), 3f * math.dot(a, b));
        Distances[index] = new float2(math.distancesq(a.x, b.x), math.distancesq(a, b));
        Rounded[index] = new float2(MathF.Round(a.x), MathF.Abs(b.x));
        SystemExtrema[index] = new float2(MathF.Min(a.x, b.x), MathF.Max(a.y, b.y));
        Mixed[index] = new float2(math.min(0, a.x), math.distancesq(index, b.y));
        SystemRounded[index] = new float2(MathF.Round(digits: 2, x: a.x, mode: MidpointRounding.AwayFromZero),
            MathF.Round(-a.y, MidpointRounding.ToNegativeInfinity));
        SystemClamp[index] = new float2(Math.Clamp(max: 1f, value: a.x, min: float.NaN),
            float.IsInfinity(b.x) || float.IsNaN(b.x) ? b.x : MathF.Floor(b.x));
        SystemTranscendental[index] = new float2(MathF.Pow(a.x, b.y), MathF.Atan2(a.x, b.x));
        int2 magnitude = math.abs(pair);
        int cursor = index;
        int highest = Math.Max(val2: cursor++, val1: cursor);
        IntegralOutput[index] = new int2(magnitude.x, math.clamp(pair.y, 5, -5) + (highest - index));
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public unsafe struct MathematicsDoubleSimdJob : IJobParallelFor
{
    public NativeArray<double> Input, Output;
    public NativeArray<float> Narrow;
    public NativeArray<int> Integral;

    public void Execute(int index)
    {
        double* source = (double*)Input.GetUnsafePtr();
        double a = source[index], b = source[index + 1];
        double value = a > b ? a + index : b - (float)index;
        if (a != b && !double.IsNaN(a))
            value = Math.Sqrt(Math.Abs(a)) + Math.Log(newBase: 2.0, a: Math.Abs(b));
        else
            value = -a;
        Output[index] = value;
        Narrow[index] = (float)value;
        Integral[index] = double.IsNaN(a) ? 0 : (int)Math.Clamp(a, -2147483648.0, 2147483647.0);
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DoubleGatherJob : IJobParallelFor
{
    public NativeArray<double> Input, Output;
    public NativeArray<int> Index, Converted;

    public void Execute(int index)
    {
        int source = Index[index];
        double value = source < 0 ? -(double)index : Input[source];
        Converted[index] = source < 0 ? -1 : (int)Input[source];
        if (source < 0)
            Output[index] = value;
        else if (source < 2 && Input[source] > 0.0 && Input[source + 1] != 3.0)
            Output[index] = value * 2.0;
        else
            Output[index] = value / 2.0;
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DoubleListJob : IJobParallelFor
{
    public NativeList<double> Values;
    public void Execute(int index)
    {
        Values[index * 2] += Values[index * 2 + 1];
    }
}

public struct DoubleColumn : IComponentData
{
    public double Value;
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct DoubleChunkJob : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataNativeArray<DoubleColumn>();
        for (int i = 0; i < values.Length; i++)
        {
            var row = values[i];
            double value = row.Value;
            row.Value = value >= 0.0 ? Math.Sqrt(value) : -value;
            values[i] = row;
        }
    }
}

#if ENTJOY_FIXTURE_ISPC
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct MathematicsDoubleIspcJob : IJobParallelFor
{
    public NativeArray<double> Input, Output;
    public void Execute(int index)
    {
        double a = Input[index], b = Input[index + 1];
        int slot = index * 7;
        Output[slot] = Math.Log(newBase: b, a: a);
        Output[slot + 1] = Math.Log10(a);
        Output[slot + 2] = Math.Sinh(a);
        Output[slot + 3] = Math.Cosh(a);
        Output[slot + 4] = Math.Tanh(a);
        Output[slot + 5] = Math.Round(a, 15, MidpointRounding.ToZero);
        Output[slot + 6] = Math.Clamp(a, double.MinValue, double.MaxValue);
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct MathematicsIspcJob : IJobParallelFor
{
    public NativeArray<float2> Input, Other, Direction, Minimum, Maximum, Metrics, Distances, Rounded;
    public NativeArray<float2> SystemExtrema, Mixed;
    public NativeArray<float2> SystemRounded, SystemClamp, SystemTranscendental;
    public NativeArray<int2> IntegralInput, IntegralOutput;
    public void Execute(int index)
    {
        float2 a = Input[index], b = Other[index];
        int2 pair = IntegralInput[index];
        Direction[index] = math.normalize(a);
        Minimum[index] = math.min(a, b);
        Maximum[index] = math.max(a, b);
        Metrics[index] = new float2(math.length(a), 3f * math.dot(a, b));
        Distances[index] = new float2(math.distancesq(a.x, b.x), math.distancesq(a, b));
        Rounded[index] = new float2(MathF.Round(a.x), MathF.Abs(b.x));
        SystemExtrema[index] = new float2(MathF.Min(a.x, b.x), MathF.Max(a.y, b.y));
        Mixed[index] = new float2(math.min(0, a.x), math.distancesq(index, b.y));
        SystemRounded[index] = new float2(MathF.Round(digits: 2, x: a.x, mode: MidpointRounding.AwayFromZero),
            MathF.Round(-a.y, MidpointRounding.ToNegativeInfinity));
        SystemClamp[index] = new float2(Math.Clamp(max: 1f, value: a.x, min: float.NaN),
            float.IsInfinity(b.x) || float.IsNaN(b.x) ? b.x : MathF.Floor(b.x));
        SystemTranscendental[index] = new float2(MathF.Pow(a.x, b.y), MathF.Atan2(a.x, b.x));
        int2 magnitude = math.abs(pair);
        int cursor = index;
        int highest = Math.Max(val2: cursor++, val1: cursor);
        IntegralOutput[index] = new int2(magnitude.x, math.clamp(pair.y, 5, -5) + (highest - index));
    }
}

[NativeTranspile(Target = BackendTarget.Ispc, MathLib = IspcMathLib.@default)]
public struct MathematicsIspcSingleJob : IJob
{
    public NativeArray<float2> Output;
    public void Execute()
    {
        float2 vector = new float2(3e38f, 0f);
        float2 direction = math.normalize(vector);
        Output[0] = new float2(direction.x, math.length(vector));
        Output[1] = math.clamp(direction, new float2(3f), new float2(2f));
        Output[2] = new float2((float)Math.Min(double.NaN, 1.0), (float)Math.Max(-0.0, 0.0));
        Output[3] = new float2(MathF.Min(float.PositiveInfinity, 1f), MathF.Max(float.NegativeInfinity, -1f));
        Output[4] = new float2(math.length(2), math.length(new int2(3, 4)));
        int i = 1;
        Output[5] = new float2(MathF.Pow(y: i++, x: i), i);
    }
}
#endif

[NativeTranspile]
public struct MathematicsArgumentOrderJob : IJobParallelFor
{
    public NativeArray<float2> Input, Output;
    public void Execute(int index)
    {
        int position = 0;
        float length = math.length(Input[position++]);
        int read = math.max(position++, position);
        Output[index] = new float2(length, read);
    }
}

public static class FallibleMath
{
#if ENTJOY_FIXTURE_ISPC
    [NativeTranspile(Target = BackendTarget.Ispc)]
#else
    [NativeTranspile]
#endif
    public static double MathOffset(double value) => value + 0.125;

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static double CheckedRound(double value, int digits, int mode)
        => Math.Round(MathOffset(value), digits, (MidpointRounding)mode);

    [NativeTranspile]
    public static int CheckedClamp(int value, int minimum, int maximum) => Math.Clamp(value, minimum, maximum);

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void StridedFill(NativeArray<int> values, int count)
    {
        for (int i = 1; i <= count; i += 2) values[i] = i + 7;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void Fill(NativeArray<int> values, int count)
    {
        for (int i = 0; i < count; i++) values[i] = i + 7;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void FillRange(NativeArray<int> values, int __dp_begin, int __dp_end, int si)
    {
        for (int i = __dp_begin; i < __dp_end; i++) values[i] = i + si;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void CopyAndAdd(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = input[i] + 1;
    }

#if ENTJOY_FIXTURE_ISPC
    [NativeTranspile(Target = BackendTarget.Ispc)]
    public static void IspcCopyAndAdd(NativeArray<int> input, NativeArray<int> output, int count)
    {
        for (int i = 0; i < count; i++) output[i] = input[i] + 1;
    }
#endif

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static int SumWithOffset(NativeArray<int> values, int count)
    {
        int sum = 3;
        for (int i = 0; i < count; i++) sum += values[i];
        return sum * 2;
    }

    [NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
    public static void RowMinimum(NativeArray<float> input, NativeArray<float> output, int rows)
    {
        for (int h = 0; h < rows; h++)
        {
            float best = float.MaxValue;
            for (int column = 0; column < 17; column++)
                if (input[h * 17 + column] < best) best = input[h * 17 + column];
            output[h] = best;
        }
    }
}

[NativeTranspile(AutoSIMD = AutoSIMD.Enabled)]
public struct SimdCopyAndAddJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Input[i] + 1;
    }
}

#if ENTJOY_FIXTURE_ISPC
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct IspcCopyAndAddJob : IJob
{
    public NativeArray<int> Input, Output;
    public int Count;
    public void Execute()
    {
        for (int i = 0; i < Count; i++) Output[i] = Input[i] + 1;
    }
}
#endif

#if ENTJOY_FIXTURE_ISPC
[NativeTranspile(Target = BackendTarget.Ispc, UseISPC_MT = true)]
#else
[NativeTranspile]
#endif
public struct CheckedAbsJob : IJobFor
{
    public NativeArray<int> Input, Output;
    public void Execute(int index) { Output[index] = Math.Abs(Input[index]); }
}

[NativeTranspile]
public struct CheckedSingleAbsJob : IJob
{
    public int Input;
    public NativeArray<int> Output;
    public void Execute() { Output[0] = Math.Abs(Input); }
}

internal static unsafe class MathematicsParityFixture
{
    internal static void Run()
    {
        CheckStaticLoops();
        CheckLoopAliasing();
        CheckFallibleMath();
        const int count = 1031;
        float negativeZero = BitConverter.Int32BitsToSingle(int.MinValue);
        float[] edges =
        [
            0f, negativeZero, 0.5f, -0.5f, 1f, -2.5f, 5f, float.Epsilon, -float.Epsilon, 1e-30f,
            1e20f, -3e38f, float.MaxValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN,
        ];
        using var input = new NativeArray<float2>(count);
        using var other = new NativeArray<float2>(count);
        using var direction = new NativeArray<float2>(count);
        using var minimum = new NativeArray<float2>(count);
        using var maximum = new NativeArray<float2>(count);
        using var metrics = new NativeArray<float2>(count);
        using var distances = new NativeArray<float2>(count);
        using var rounded = new NativeArray<float2>(count);
        using var systemExtrema = new NativeArray<float2>(count);
        using var mixed = new NativeArray<float2>(count);
        using var systemRounded = new NativeArray<float2>(count);
        using var systemClamp = new NativeArray<float2>(count);
        using var systemTranscendental = new NativeArray<float2>(count);
        using var integralInput = new NativeArray<int2>(count);
        using var integralOutput = new NativeArray<int2>(count);
        Span<float2> inputValues = input.AsSpan(), otherValues = other.AsSpan();
        Span<int2> integralValues = integralInput.AsSpan();
        var random = new Random(26993);
        int edgePairs = edges.Length * edges.Length;
        for (int i = 0; i < count; i++)
        {
            if (i < edgePairs)
            {
                inputValues[i] = new float2(edges[i % edges.Length], edges[i / edges.Length]);
                otherValues[i] = new float2(edges[i / edges.Length], edges[i % edges.Length]);
            }
            else
            {
                inputValues[i] = new float2(NextFloat(), NextFloat());
                otherValues[i] = new float2(NextFloat(), NextFloat());
            }
            integralValues[i] = new int2(i % 2 == 0 ? int.MinValue : -i, i - count / 2);
        }

        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "NativeTranspiled.dll"));
        try
        {
            Check(new MathematicsCppJob
            {
                Input = input, Other = other, Direction = direction, Minimum = minimum, Maximum = maximum,
                Metrics = metrics, Distances = distances, Rounded = rounded, SystemExtrema = systemExtrema,
                Mixed = mixed, SystemRounded = systemRounded, SystemClamp = systemClamp, SystemTranscendental = systemTranscendental,
                IntegralInput = integralInput, IntegralOutput = integralOutput,
            });
            Check(new MathematicsSimdJob
            {
                Input = input, Other = other, Direction = direction, Minimum = minimum, Maximum = maximum,
                Metrics = metrics, Distances = distances, Rounded = rounded, SystemExtrema = systemExtrema,
                Mixed = mixed, SystemRounded = systemRounded, SystemClamp = systemClamp, SystemTranscendental = systemTranscendental,
                IntegralInput = integralInput, IntegralOutput = integralOutput,
            });
#if ENTJOY_FIXTURE_ISPC
            Check(new MathematicsIspcJob
            {
                Input = input, Other = other, Direction = direction, Minimum = minimum, Maximum = maximum,
                Metrics = metrics, Distances = distances, Rounded = rounded, SystemExtrema = systemExtrema,
                Mixed = mixed, SystemRounded = systemRounded, SystemClamp = systemClamp, SystemTranscendental = systemTranscendental,
                IntegralInput = integralInput, IntegralOutput = integralOutput,
            });
            new MathematicsIspcSingleJob { Output = metrics }.Run();
            if (metrics[0] != new float2(1f, 3e38f) || metrics[1] != new float2(2f))
                throw new InvalidOperationException("ISPC uniform math failed.");
            if (!float.IsNaN(metrics[2].x) || BitConverter.SingleToInt32Bits(metrics[2].y) != 0 ||
                metrics[3] != new float2(1f, -1f))
                throw new InvalidOperationException("ISPC uniform Math.Min/Max failed.");
            if (metrics[4] != new float2(math.length(2), 5f))
                throw new InvalidOperationException("ISPC uniform implicit vector conversion failed.");
            if (metrics[5] != new float2(2f, 2f))
                throw new InvalidOperationException("ISPC named math arguments did not preserve source order.");
#endif
            var argumentOrder = new MathematicsArgumentOrderJob { Input = input, Output = metrics };
            var run = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<MathematicsArgumentOrderJob>(library);
            run(&argumentOrder, 0, 1);
            if (metrics[0] != new float2(0f, 2f))
                throw new InvalidOperationException("C++ math call did not evaluate arguments once in source order.");
            CheckDouble(library);
            CheckDoubleSimd(library);
            CheckDoubleChunk();
        }
        finally { NativeLibrary.Free(library); }

        float NextFloat() => BitConverter.UInt32BitsToSingle((uint)random.NextInt64(1L << 32));

        void Check<T>(T job) where T : unmanaged
        {
            var run = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<T>(library);
            foreach (int batch in new[] { 13, count })
            {
                for (int start = 0; start < count; start += batch)
                    run(&job, start, Math.Min(batch, count - start));
                for (int i = 0; i < count; i++)
                {
                    float2 a = input[i], b = other[i], actual = direction[i];
                    double distance = Math.Sqrt((double)a.x * a.x + (double)a.y * a.y);
                    float2 expected = distance > 0 && double.IsFinite(distance)
                        ? new float2((float)(a.x / distance), (float)(a.y / distance))
                        : float2.zero;
                    Compare(actual.x, expected.x, "normalize.x", i, signOfZero: true);
                    Compare(actual.y, expected.y, "normalize.y", i, signOfZero: true);
                    Compare(metrics[i].x, (float)distance, "length", i);

                    Compare(minimum[i].x, MathF.Min(a.x, b.x), "min.x", i, signOfZero: true);
                    Compare(minimum[i].y, MathF.Min(a.y, b.y), "min.y", i, signOfZero: true);
                    Compare(maximum[i].x, MathF.Max(a.x, b.x), "max.x", i, signOfZero: true);
                    Compare(maximum[i].y, MathF.Max(a.y, b.y), "max.y", i, signOfZero: true);

                    // These cases use exactly representable, unequal products, so losing parentheses changes the result.
                    if (i < edgePairs && MathF.Abs(a.x) <= 5 && MathF.Abs(a.y) <= 5)
                        Compare(metrics[i].y, 3f * math.dot(a, b), "nested dot", i);
                    Compare(distances[i].x, math.distancesq(a.x, b.x), "scalar distancesq", i);
                    Compare(distances[i].y, math.distancesq(a, b), "vector distancesq", i);
                    Compare(rounded[i].x, MathF.Round(a.x), "round.x", i, signOfZero: true);
                    Compare(rounded[i].y, MathF.Abs(b.x), "MathF.Abs", i, signOfZero: true);
                    Compare(systemRounded[i].x, MathF.Round(a.x, 2, MidpointRounding.AwayFromZero), "MathF.Round digits", i, signOfZero: true);
                    Compare(systemRounded[i].y, MathF.Round(-a.y, MidpointRounding.ToNegativeInfinity), "MathF.Round mode", i, signOfZero: true);
                    Compare(systemClamp[i].x, Math.Clamp(a.x, float.NaN, 1f), "Math.Clamp", i, signOfZero: true);
                    Compare(systemClamp[i].y, MathF.Floor(b.x), "MathF.Floor and predicates", i, signOfZero: true);
                    Compare(systemTranscendental[i].x, MathF.Pow(a.x, b.y), "MathF.Pow", i, signOfZero: true);
                    Compare(systemTranscendental[i].y, MathF.Atan2(a.x, b.x), "MathF.Atan2", i, signOfZero: true);
                    Compare(systemExtrema[i].x, MathF.Min(a.x, b.x), "MathF.Min", i, signOfZero: true);
                    Compare(systemExtrema[i].y, MathF.Max(a.y, b.y), "MathF.Max", i, signOfZero: true);
                    Compare(mixed[i].x, math.min(0, a.x), "mixed min", i, signOfZero: true);
                    Compare(mixed[i].y, math.distancesq(i, b.y), "mixed distancesq", i);

                    int expectedAbs = i % 2 == 0 ? int.MinValue : i;
                    int2 integer = integralOutput[i];
                    if (integer.x != expectedAbs || integer.y != -4)
                        throw new InvalidOperationException($"{typeof(T).Name}: integer math or argument order failed at {i}.");
                }
            }
            Console.WriteLine($"PASS: {typeof(T).Name} mathematics parity ({count} inputs and two batch sizes).");

            static void Compare(float actual, float expected, string operation, int i, bool signOfZero = false)
            {
                if (float.IsNaN(expected) && float.IsNaN(actual)) return;
                if (expected == actual && (!signOfZero || expected != 0f ||
                    BitConverter.SingleToInt32Bits(expected) == BitConverter.SingleToInt32Bits(actual))) return;
                if (expected != 0f && float.IsFinite(expected) && float.IsFinite(actual))
                {
                    float magnitude = MathF.Abs(expected);
                    double ulp = magnitude - float.BitDecrement(magnitude);
                    if (Math.Abs((double)expected - actual) <= 2 * ulp) return;
                }
                throw new InvalidOperationException(
                    $"{typeof(T).Name}: {operation} at {i}, expected {expected:R}, actual {actual:R}.");
            }
        }
    }

    private static void CheckStaticLoops()
    {
        foreach (int count in new[] { -17, 0, 1, 7, 8, 9, 19 })
        {
            using var native = new NativeArray<int>(20);
            using var managed = new NativeArray<int>(20);
            NativeExports.StridedFill(native, count);
            FallibleMath.StridedFill(managed, count);
            if (!native.AsSpan().SequenceEqual(managed.AsSpan()))
                throw new Exception($"StridedFill changed the loop at count {count}.");
            if (NativeExports.SumWithOffset(native, count) != FallibleMath.SumWithOffset(managed, count))
                throw new Exception($"SumWithOffset changed the method at count {count}.");
            NativeExports.Fill(native, count);
            FallibleMath.Fill(managed, count);
            if (!native.AsSpan().SequenceEqual(managed.AsSpan()))
                throw new Exception($"Fill changed the loop at count {count}.");
            NativeExports.FillRange(native, 3, count, -31);
            FallibleMath.FillRange(managed, 3, count, -31);
            if (!native.AsSpan().SequenceEqual(managed.AsSpan()))
                throw new Exception($"FillRange changed the loop at count {count}.");
            NativeExports.CopyAndAdd(native.GetSubArray(0, 19), native.GetSubArray(1, 19), 19);
            FallibleMath.CopyAndAdd(managed.GetSubArray(0, 19), managed.GetSubArray(1, 19), 19);
            if (!native.AsSpan().SequenceEqual(managed.AsSpan()))
                throw new Exception("CopyAndAdd changed the result for overlapping views.");
        }

        using var input = new NativeArray<float>(51);
        using var nativeRows = new NativeArray<float>(3);
        using var managedRows = new NativeArray<float>(3);
        var values = input.AsSpan();
        values.Fill(1f);
        values[0] = -9f;
        values[8] = float.NaN;
        values[26] = -0f;
        values[33] = 0f;
        values[34..].Fill(float.NaN);
        using var original = new NativeArray<float>(values.ToArray());
        NativeExports.RowMinimum(input, nativeRows, 3);
        FallibleMath.RowMinimum(original, managedRows, 3);
        if (!values.SequenceEqual(original.AsSpan()))
            throw new Exception("RowMinimum wrote to the input buffer.");
        if (!System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(nativeRows.AsSpan()).SequenceEqual(
            System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(managedRows.AsSpan())))
            throw new Exception("RowMinimum changed the result.");
    }

    private static void CheckLoopAliasing()
    {
        Check(NativeExports.CopyAndAdd);
        Check((input, output, count) => new SimdCopyAndAddJob
            { Input = input, Output = output, Count = count }.Run());
#if ENTJOY_FIXTURE_ISPC
        Check(NativeExports.IspcCopyAndAdd);
        Check((input, output, count) => new IspcCopyAndAddJob
            { Input = input, Output = output, Count = count }.Run());
#endif

        static void Check(Action<NativeArray<int>, NativeArray<int>, int> run)
        {
            const int viewLength = 20;
            using var native = new NativeArray<int>(48);
            using var managed = new NativeArray<int>(48);
            var nativeValues = native.AsSpan();
            var managedValues = managed.AsSpan();
            foreach (var (source, destination) in new[] { (0, 1), (1, 0), (0, 0), (0, 24) })
            foreach (int count in new[] { -1, 0, 1, 7, 8, 9, viewLength })
            {
                for (int i = 0; i < nativeValues.Length; i++) nativeValues[i] = managedValues[i] = i * 3;
                run(native.GetSubArray(source, viewLength), native.GetSubArray(destination, viewLength), count);
                FallibleMath.CopyAndAdd(managed.GetSubArray(source, viewLength), managed.GetSubArray(destination, viewLength), count);
                if (!nativeValues.SequenceEqual(managedValues))
                    throw new Exception($"{run.Method.Name} reordered {count} elements over views at {source} and {destination}.");
            }
        }
    }

    private static void CheckFallibleMath()
    {
        for (int digits = 0; digits <= 15; digits++)
        for (int mode = 0; mode <= 4; mode++)
        {
            double native = NativeExports.CheckedRound(-1.375, digits, mode);
            if (native != FallibleMath.CheckedRound(-1.375, digits, mode))
                throw new Exception($"Round differs at digits {digits}, mode {mode}.");
        }

        Expect<ArgumentOutOfRangeException>(() => NativeExports.CheckedRound(double.NaN, 16, 0), "digits");
        Expect<ArgumentException>(() => NativeExports.CheckedRound(double.PositiveInfinity, 2, -1), "mode");
        Expect<ArgumentException>(() => NativeExports.CheckedClamp(0, 1, -1), null);
        if (NativeExports.CheckedClamp(-3, -2, 1) != -2) throw new Exception("Clamp differs after a failed call.");

        using var input = new NativeArray<int>(4);
        using var output = new NativeArray<int>(4);
        var values = input.AsSpan();
        values[0] = -12;
        values[1] = int.MinValue;
        values[2] = -9;
        var job = new CheckedAbsJob { Input = input, Output = output };
        Expect<OverflowException>(() => job.Run(input.Length));
        if (output[0] != 12 || output[1] != 0 || output[2] != 0)
            throw new Exception("The scalar loop wrote past a failing element.");
        Expect<OverflowException>(() => job.Schedule(input.Length).Complete());
        var single = new CheckedSingleAbsJob { Input = int.MinValue, Output = output };
        Expect<OverflowException>(() => single.Run());

        var predecessor = single.Schedule();
        var successor = new CheckedSingleAbsJob { Input = -7, Output = output };
        successor.Schedule(predecessor).Complete();
        if (output[0] != 7) throw new Exception("A failed dependency prevented its successor from executing.");
        Expect<OverflowException>(predecessor.Complete);

        var managed = new ManagedFailureJob();
        var combined = JobHandle.CombineDependencies(job.Schedule(input.Length), JobScheduler.Schedule(ref managed));
        try
        {
            combined.Complete();
            throw new Exception("The combined handle succeeded despite both children failing.");
        }
        catch (AggregateException failure) when (
            failure.InnerExceptions.Count == 2
            && failure.InnerExceptions.Any(error => error is OverflowException)
            && failure.InnerExceptions.Any(error => error is DivideByZeroException))
        {
        }

        values[1] = -1;
        job.Schedule(input.Length).Complete();
        if (output[1] != 1 || output[2] != 9) throw new Exception("A failed job affected later execution.");
        Console.WriteLine("PASS: fallible math matches managed values and exception types in direct and scheduled execution.");
    }

    private struct ManagedFailureJob : IJob
    {
        public void Execute() => throw new DivideByZeroException();
    }

    private static void Expect<T>(Action action, string? parameter = null) where T : Exception
    {
        try { action(); }
        catch (T error) when (error.GetType() == typeof(T) && (error is not ArgumentException argument || argument.ParamName == parameter))
        {
            return;
        }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void CheckDoubleSimd(nint library)
    {
        const int count = 1031;
        using var input = new NativeArray<double>(count + 1);
        using var output = new NativeArray<double>(count);
        using var narrow = new NativeArray<float>(count);
        using var integral = new NativeArray<int>(count);
        double[] edges = [double.NaN, double.NegativeInfinity, -1e300, -16777217.0, -0d, 0d,
            double.Epsilon, 1.0000000000000002, 16777217.0, 1e300, double.PositiveInfinity];
        for (int i = 0; i <= count; i++)
            input.AsSpan()[i] = i < 2 * edges.Length * edges.Length
                ? edges[i % 2 == 0 ? i / 2 % edges.Length : i / 2 / edges.Length]
                : i - 500.125;
        var native = new MathematicsDoubleSimdJob { Input = input, Output = output, Narrow = narrow, Integral = integral };
        using var expected = new NativeArray<double>(count);
        using var expectedNarrow = new NativeArray<float>(count);
        using var expectedIntegral = new NativeArray<int>(count);
        var managed = new MathematicsDoubleSimdJob
        {
            Input = input, Output = expected, Narrow = expectedNarrow, Integral = expectedIntegral
        };
        for (int i = 0; i < count; i++) managed.Execute(i);
        var run = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<MathematicsDoubleSimdJob>(library);
        foreach (int batch in new[] { 1, 3, 7, 13, count })
        {
            output.AsSpan().Fill(123456);
            for (int start = 0; start < count; start += batch)
                run(&native, start, Math.Min(batch, count - start));
            for (int i = 0; i < count; i++)
            {
                if ((!double.IsNaN(expected[i]) || !double.IsNaN(output[i]))
                    && BitConverter.DoubleToInt64Bits(expected[i]) != BitConverter.DoubleToInt64Bits(output[i])
                    || (!float.IsNaN(expectedNarrow[i]) || !float.IsNaN(narrow[i]))
                    && BitConverter.SingleToInt32Bits(expectedNarrow[i]) != BitConverter.SingleToInt32Bits(narrow[i])
                    || integral[i] != expectedIntegral[i])
                    throw new InvalidOperationException($"AutoSIMD double lane {i}, batch {batch}: {output[i]:R} != {expected[i]:R}.");
            }
        }
        using var lookup = new NativeArray<double>(3);
        using var indices = new NativeArray<int>(count);
        lookup.AsSpan()[0] = 11;
        lookup.AsSpan()[1] = -7;
        lookup.AsSpan()[2] = 3;
        for (int i = 0; i < count; i++)
            indices.AsSpan()[i] = (i % 4) switch { 0 => int.MinValue, 1 => 0, 2 => 1, _ => 2 };
        var gather = new DoubleGatherJob { Input = lookup, Output = output, Index = indices, Converted = integral };
        var gatherRun = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<DoubleGatherJob>(library);
        gatherRun(&gather, 0, count);
        for (int i = 0; i < count; i++)
        {
            int index = indices[i];
            double target = index < 0 ? -(double)i : index == 0 ? 22 : index == 1 ? -3.5 : 1.5;
            if (BitConverter.DoubleToInt64Bits(output[i]) != BitConverter.DoubleToInt64Bits(target))
                throw new InvalidOperationException($"AutoSIMD double masked gather lane {i}: {output[i]:R} != {target:R}.");
            if (integral[i] != (index < 0 ? -1 : (int)lookup[index]))
                throw new InvalidOperationException($"AutoSIMD double masked conversion lane {i}.");
        }

        using var list = new NativeList<double>(2 * count);
        for (int i = 0; i < count; i++)
        {
            list.Add(i);
            list.Add(i + 0.125);
        }
        var listJob = new DoubleListJob { Values = list };
        var listRun = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<DoubleListJob>(library);
        listRun(&listJob, 0, count);
        for (int i = 0; i < count; i++)
            if (list[i * 2] != 2 * i + 0.125 || list[i * 2 + 1] != i + 0.125)
                throw new InvalidOperationException($"AutoSIMD double NativeList lane {i}.");
        Console.WriteLine("PASS: AutoSIMD double loads, arithmetic, masks, math, casts and tails.");
    }

    private static void CheckDoubleChunk()
    {
        using var world = new World("DoubleChunk");
        var em = world.EntityManager;
        var entities = em.CreateEntities(131, typeof(DoubleColumn));
        for (int i = 0; i < entities.Length; i++)
            em.SetComponent(entities[i], new DoubleColumn { Value = i % 2 == 0 ? i * i : -i });
        var job = new DoubleChunkJob();
        NativeTranspiler.Bindings.NativeExports.Schedule_DoubleChunkJob_B3BC147F89A412CD(ref job, new QueryBuilder().WithAll<DoubleColumn>(), default, world).Complete();
        for (int i = 0; i < entities.Length; i++)
            if (em.GetComponent<DoubleColumn>(entities[i]).Value != i)
                throw new InvalidOperationException($"AutoSIMD double chunk lane {i}.");
        Console.WriteLine("PASS: AutoSIMD double chunk read/write and scheduled tail.");
    }

    private static void CheckDouble(nint library)
    {
        const int count = 1031, width = 7;
        double[] edges = [double.NaN, double.NegativeInfinity, -double.MaxValue, -710d, -20d, -1d,
            -0d, 0d, double.Epsilon, 1e-300, 0.1d, 1d, 2d, 10d, 710d, double.MaxValue, double.PositiveInfinity];
        using var input = new NativeArray<double>(count + 1);
        using var output = new NativeArray<double>(count * width);
        var random = new Random(2919);
        var values = input.AsSpan();
        for (int i = 0; i <= count; i++)
            values[i] = i < 2 * edges.Length * edges.Length
                ? edges[i % 2 == 0 ? (i / 2) % edges.Length : (i / 2) / edges.Length]
                : BitConverter.UInt64BitsToDouble((ulong)random.NextInt64() | ((ulong)(i % 2) << 63));

        Check(new MathematicsDoubleCppJob { Input = input, Output = output });
#if ENTJOY_FIXTURE_ISPC
        Check(new MathematicsDoubleIspcJob { Input = input, Output = output });
#endif
        void Check<T>(T job) where T : unmanaged
        {
            var run = (delegate* unmanaged[Cdecl]<void*, int, int, void>)GeneratedExports.RangeKernel<T>(library);
            for (int start = 0; start < count; start += 13)
                run(&job, start, Math.Min(13, count - start));
            Span<double> expected = stackalloc double[width];
            for (int i = 0; i < count; i++)
            {
                double a = input[i], b = input[i + 1];
                expected[0] = Math.Log(a, b);
                expected[1] = Math.Log10(a);
                expected[2] = Math.Sinh(a);
                expected[3] = Math.Cosh(a);
                expected[4] = Math.Tanh(a);
                expected[5] = Math.Round(a, 15, MidpointRounding.ToZero);
                expected[6] = Math.Clamp(a, double.MinValue, double.MaxValue);
                for (int j = 0; j < width; j++)
                {
                    double actual = output[i * width + j], target = expected[j];
                    ulong aa = BitConverter.DoubleToUInt64Bits(actual), bb = BitConverter.DoubleToUInt64Bits(target);
                    ulong ulps = aa >= bb ? aa - bb : bb - aa;
                    if (aa == bb || (double.IsNaN(actual) && double.IsNaN(target))
                        || (double.IsFinite(actual) && double.IsFinite(target) && ulps <= 4))
                        continue;
                    throw new InvalidOperationException($"{typeof(T).Name} double operation {j}, input {i} ({a:R}, {b:R}): {actual:R} != {target:R}");
                }
            }
            Console.WriteLine($"PASS: {typeof(T).Name} double mathematics parity ({count} inputs, {width} operations).");
        }
    }
}
