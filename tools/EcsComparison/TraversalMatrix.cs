using System;
using System.Globalization;
using System.Runtime.InteropServices;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler;

public struct EntChunkTwo : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        SystemComparison.AddTwoSpans(a, b);
    }
}

public struct EntChunkThree : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        var c = chunk.GetComponentDataSpan<C>();
        SystemComparison.AddThreeSpans(a, b, c);
    }
}

// 与生成的 IJobEntity 适配器同形的逐实体写法：逐次 Span 索引，用于分离「体写法」与「适配器装配」。
public struct EntChunkTwoIndexed : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value;
    }
}

// 计算型块作业：每实体一条 8 级依赖整数链，用于测长作业在超订池与物理核池下的差。
public struct EntChunkHeavy : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        for (int i = 0; i < a.Length; i++)
        {
            int v = a[i].Value;
            int w = b[i].Value;
            for (int k = 0; k < EntChunkHeavy.Taps; k++)
            {
                v = v * 31 + w;
                w ^= v >> 3;
            }
            a[i].Value = v;
        }
    }

    public const int Taps = 8;
}

// 空 Execute：测 Job 逐 Chunk 调度的基础开销。
public struct EntChunkNoop : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
    }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntChunkTwoCpp : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        int count = chunk.Count;
        for (int i = 0; i < count; i++) a[i].Value += b[i].Value;
    }
}

// 与 ISPC 作业同形的读写栈（读-改-写），用于分离「后端」与「体写法」两个因素。
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntChunkTwoCppRmw : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataNativeArray<A>();
        var b = chunk.GetComponentDataNativeArray<B>();
        for (int i = 0; i < a.Length; i++)
        {
            A av = a[i];
            B bv = b[i];
            av.Value += bv.Value;
            a[i] = av;
        }
    }
}
[NativeTranspile(Target = BackendTarget.Ispc)]
public struct EntChunkTwoIspc : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataNativeArray<A>();
        var b = chunk.GetComponentDataNativeArray<B>();
        for (int i = 0; i < a.Length; i++)
        {
            A av = a[i];
            B bv = b[i];
            av.Value += bv.Value;
            a[i] = av;
        }
    }
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct EntChunkThreeIspc : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataNativeArray<A>();
        var b = chunk.GetComponentDataNativeArray<B>();
        var c = chunk.GetComponentDataNativeArray<C>();
        for (int i = 0; i < a.Length; i++)
        {
            A av = a[i];
            B bv = b[i];
            C cv = c[i];
            av.Value += bv.Value + cv.Value;
            a[i] = av;
        }
    }
}
[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntChunkThreeCpp : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var a = chunk.GetComponentDataSpan<A>();
        var b = chunk.GetComponentDataSpan<B>();
        var c = chunk.GetComponentDataSpan<C>();
        int count = chunk.Count;
        for (int i = 0; i < count; i++) a[i].Value += b[i].Value + c[i].Value;
    }
}

public static class TraversalMatrix
{
    /// <summary>矩阵档位覆盖：块数对齐需要按实体数单独跑一档（65536 是单块上限）。</summary>
    public static int[] EntityCountsOverride;

    public static void Run(bool verifyOnly, bool chunkJobOnly = false, bool queryOnly = false, bool rawChunkOnly = false)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"MATRIX_ENV framework=dotnet runtime={RuntimeInformation.FrameworkDescription.Replace(' ', '_')} os={RuntimeInformation.OSDescription.Replace(' ', '_')} arch_package=1.2.8.1-alpha chunk_override={Archetype.ChunkCapacityOverride} tiered_compilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default"} gc_before_measure=full managed_vector_width={System.Numerics.Vector<int>.Count}");
        foreach (string name in new[] { nameof(EntChunkTwoCpp), nameof(EntChunkThreeCpp) })
            if (NativeJobScheduler.GetNativeExportPtr($"Get_SharpNative_Job_g_{name}_Execute_AdapterPtr") == IntPtr.Zero)
                throw new InvalidOperationException("Native chunk job export missing: " + name);

        int rounds = verifyOnly ? 1 : TraversalProtocol.Rounds;
        int first = rawChunkOnly ? 8 : chunkJobOnly ? 7 : 0;
        int last = queryOnly ? 1 : chunkJobOnly ? 8 : 12;
        for (int round = 0; round < rounds; round++)
        foreach (int count in verifyOnly ? new[] { 129 } : (EntityCountsOverride ?? TraversalProtocol.EntityCounts))
        foreach (int components in new[] { 2, 3 })
        for (int index = first; index < last; index++)
            Measure(round, count, components, round % 2 == 0 ? index : first + last - 1 - index, verifyOnly);
    }

    private static void Measure(int round, int count, int components, int method, bool verifyOnly)
    {
        // Chunks 目前只有两组件形态；10 号臂（内联回调）已随接口删除，编号保留不复用。
        if (method == 10) return;
        // 11 号臂（无泛型 Chunks 视图）随该类型删除，编号保留不复用。
        if (method == 11) return;
        if (method == 11 && components != 2) return;
        var probe = new SystemComparison { Components = components, EntityCount = count };
        try
        {
            probe.Setup();
            Action run;
            string name, framework = "EntJoy", layer = "Query", backend = "CSharp";
            switch (method)
            {
                case 0: run = probe.EntJoy; name = "foreach"; break;
                case 1: run = probe.Arch; framework = "Arch"; name = "InlineQuery"; break;
                case 2: run = probe.EntJoyJobCSharp; name = "IJobEntity.Run"; break;
                case 3: run = probe.EntJoyJobCpp; name = "IJobEntity.Run"; backend = "Cpp"; break;
                case 4: run = probe.EntJoyChunk; layer = "Chunk"; name = "foreach"; break;
                case 5: run = probe.ArchChunk; layer = "Chunk"; framework = "Arch"; name = "foreach"; break;
                case 6: run = probe.EntJoyChunkJobCSharp; layer = "Chunk"; name = "IJobChunk.Run"; break;
                case 7: run = probe.EntJoyChunkJobCpp; layer = "Chunk"; name = "IJobChunk.Run"; backend = "Cpp"; break;
                case 8: run = probe.EntJoyRawChunks; layer = "Chunk"; name = "Archetype.ChunkSpan"; break;
                default: run = probe.ArchCachedChunks; layer = "Chunk"; framework = "Arch"; name = "CachedQuery.foreach"; break;
            }
            bool entJoy = framework == "EntJoy";
            int baseline = entJoy ? 4 : 2;
            void Verify(int calls)
            {
                if (entJoy) probe.VerifyEnt(baseline + calls);
                else probe.VerifyArch(baseline + calls);
                probe.VerifyInputs(entJoy);
            }
            run();
            Verify(1);
            string kernel = backend == "Cpp" ? "Compiler" : layer == "Chunk" ? "ScalarRefs" : "Scalar";
            string metadata = $"round={round + 1} framework={framework} layer={layer} api={name} backend={backend} kernel={kernel} entities={count} components={components} chunks={(entJoy ? probe.ChunkCount() : probe.ArchChunkCount())}";
            if (verifyOnly)
            {
                Console.WriteLine($"MATRIX_VERIFIED {metadata}");
                return;
            }
            double[] times = ComparisonTiming.Measure(run, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < TraversalProtocol.AllocationCalls; i++) run();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Verify(1 + ComparisonTiming.LastTotalRuns + TraversalProtocol.AllocationCalls);
            Console.WriteLine($"MATRIX_RESULT {metadata} warmup={TraversalProtocol.Warmup} bytes_per_call={allocated / (double)TraversalProtocol.AllocationCalls:F3} verified=true {ComparisonTiming.Describe(times, TraversalProtocol.Repetitions)}");
            if (method == 7 && allocated != 0)
                throw new InvalidOperationException($"Native chunk Run allocated {allocated} managed bytes after warmup: {metadata}");
        }
        finally { probe.Cleanup(); }
    }
}
