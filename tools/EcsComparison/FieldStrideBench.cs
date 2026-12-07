using System;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;

// 字段级 stride 对照：同样的「读 F0」内核，分别跑在 32 B、64 B 结构体与 4 B 单字段组件上。
// 三种组件的实体数相同，差别只在块内结构体步长，即每次访存要跨多少字节。
public struct StrideWide32 : IComponentData
{
    public float F0, F1, F2, F3, F4, F5, F6, F7;
}

public struct StrideWide64 : IComponentData
{
    public float F0, F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12, F13, F14, F15;
}

public struct StrideDuo : IComponentData
{
    public float F0, F1;
}
public struct StrideNarrow : IComponentData
{
    public float F0;
}

// 空内核：同一批块上的纯派发成本，用来扣除逐块开销。
public struct StrideNoop : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
    }
}

public struct StrideReadWide32Field : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<StrideWide32>();
        int count = chunk.Count;
        float sum = 0f;
        for (int i = 0; i < count; i++) sum += values[i].F0;
        FieldStrideBench.Sink += sum;
    }
}

// 同一结构体读满 8 个字段：触摸字节数与只读 F0 相同，可用于区分「带宽受限」与「字段数受限」。
public struct StrideReadWide32All : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<StrideWide32>();
        int count = chunk.Count;
        float sum = 0f;
        for (int i = 0; i < count; i++)
        {
            StrideWide32 value = values[i];
            sum += value.F0 + value.F1 + value.F2 + value.F3 + value.F4 + value.F5 + value.F6 + value.F7;
        }
        FieldStrideBench.Sink += sum;
    }
}

public struct StrideReadWide64Field : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<StrideWide64>();
        int count = chunk.Count;
        float sum = 0f;
        for (int i = 0; i < count; i++) sum += values[i].F0;
        FieldStrideBench.Sink += sum;
    }
}

public struct StrideReadDuoField : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<StrideDuo>();
        int count = chunk.Count;
        float sum = 0f;
        for (int i = 0; i < count; i++) sum += values[i].F0;
        FieldStrideBench.Sink += sum;
    }
}
public struct StrideReadNarrow : IJobChunk
{
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        var values = chunk.GetComponentDataSpan<StrideNarrow>();
        int count = chunk.Count;
        float sum = 0f;
        for (int i = 0; i < count; i++) sum += values[i].F0;
        FieldStrideBench.Sink += sum;
    }
}

public static class FieldStrideBench
{
    // 内核都走单线程 Run，静态累加只用于阻止整段循环被削掉。
    public static float Sink;

    public static void Run(int entities, int rounds)
    {
        using var world = new EntJoy.ECS.World("field-stride", threadSafe: false);
        var manager = world.EntityManager;

        var wide32 = new StrideWide32 { F0 = 1, F1 = 2, F2 = 3, F3 = 4, F4 = 5, F5 = 6, F6 = 7, F7 = 8 };
        for (int i = 0; i < entities; i++)
        {
            var entity = manager.NewEntity(typeof(StrideWide32));
            manager.Set(entity, wide32);
        }

        var wide64 = new StrideWide64
        {
            F0 = 1, F1 = 2, F2 = 3, F3 = 4, F4 = 5, F5 = 6, F6 = 7, F7 = 8,
            F8 = 9, F9 = 10, F10 = 11, F11 = 12, F12 = 13, F13 = 14, F14 = 15, F15 = 16
        };
        for (int i = 0; i < entities; i++)
        {
            var entity = manager.NewEntity(typeof(StrideWide64));
            manager.Set(entity, wide64);
        }

        var narrow = new StrideNarrow { F0 = 1 };
        for (int i = 0; i < entities; i++)
        {
            var entity = manager.NewEntity(typeof(StrideNarrow));
            manager.Set(entity, narrow);
        }

        var duo = new StrideDuo { F0 = 1, F1 = 2 };
        for (int i = 0; i < entities; i++)
        {
            var entity = manager.NewEntity(typeof(StrideDuo));
            manager.Set(entity, duo);
        }

        var wide32Query = new QueryBuilder().WithAll<StrideWide32>();
        var wide64Query = new QueryBuilder().WithAll<StrideWide64>();
        var narrowQuery = new QueryBuilder().WithAll<StrideNarrow>();
        var duoQuery = new QueryBuilder().WithAll<StrideDuo>();

        var noop = new StrideNoop();
        var wide32Field = new StrideReadWide32Field();
        var wide32All = new StrideReadWide32All();
        var wide64Field = new StrideReadWide64Field();
        var narrowField = new StrideReadNarrow();
        var duoField = new StrideReadDuoField();

        double noopMin = double.MaxValue, wide32FieldMin = double.MaxValue, wide32AllMin = double.MaxValue;
        double wide64FieldMin = double.MaxValue, narrowMin = double.MaxValue, duoMin = double.MaxValue;
        var sw = new System.Diagnostics.Stopwatch();
        for (int round = 0; round < rounds; round++)
        {
            double noopUs, w32Us, w32AllUs, w64Us, narrowUs, duoUs;
            if ((round & 1) == 0)
            {
                noopUs = Measure(sw, noop, wide32Query, world);
                w32Us = Measure(sw, wide32Field, wide32Query, world);
                w32AllUs = Measure(sw, wide32All, wide32Query, world);
                w64Us = Measure(sw, wide64Field, wide64Query, world);
                narrowUs = Measure(sw, narrowField, narrowQuery, world);
                duoUs = Measure(sw, duoField, duoQuery, world);
            }
            else
            {
                duoUs = Measure(sw, duoField, duoQuery, world);
                narrowUs = Measure(sw, narrowField, narrowQuery, world);
                w64Us = Measure(sw, wide64Field, wide64Query, world);
                w32AllUs = Measure(sw, wide32All, wide32Query, world);
                w32Us = Measure(sw, wide32Field, wide32Query, world);
                noopUs = Measure(sw, noop, wide32Query, world);
            }
            noopMin = Math.Min(noopMin, noopUs);
            wide32FieldMin = Math.Min(wide32FieldMin, w32Us);
            wide32AllMin = Math.Min(wide32AllMin, w32AllUs);
            wide64FieldMin = Math.Min(wide64FieldMin, w64Us);
            narrowMin = Math.Min(narrowMin, narrowUs);
            duoMin = Math.Min(duoMin, duoUs);
            Console.WriteLine($"FSTRIDE_ROW round={round + 1} entities={entities} noop_us={noopUs:F1} " +
                $"w32f0_us={w32Us:F1} w32all_us={w32AllUs:F1} w64f0_us={w64Us:F1} duo_us={duoUs:F1} narrow_us={narrowUs:F1}");
        }

        // 减去空内核成本后才是访存时间；宽体与窄体的比值即「每读一个字段要多付的字节成本」。
        double w32Net = Math.Max(0.001, wide32FieldMin - noopMin);
        double narrowNet = Math.Max(0.001, narrowMin - noopMin);
        double w32AllNet = Math.Max(0.001, wide32AllMin - noopMin);
        double w64Net = Math.Max(0.001, wide64FieldMin - noopMin);
        double duoNet = Math.Max(0.001, duoMin - noopMin);
        Console.WriteLine($"FSTRIDE_SUM entities={entities} rounds={rounds} sink={Sink} " +
            $"noop_us={noopMin:F1} w32f0_us={wide32FieldMin:F1} w32all_us={wide32AllMin:F1} " +
            $"w64f0_us={wide64FieldMin:F1} duo_us={duoMin:F1} narrow_us={narrowMin:F1} " +
            $"ratio_w32f0_narrow={w32Net / narrowNet:F3} ratio_w32all_narrow={w32AllNet / narrowNet:F3} " +
            $"ratio_w64f0_narrow={w64Net / narrowNet:F3} ratio_duo_narrow={duoNet / narrowNet:F3} " +
            $"ratio_w32f0_w32all={w32Net / w32AllNet:F3} " +
            $"ns_per_entity_w32f0={w32Net * 1000.0 / entities:F3} ns_per_entity_narrow={narrowNet * 1000.0 / entities:F3}");
    }

    // Arch 对照：同样的窄/宽组件与实体数，同进程跑一遍，用来判断宽结构体是否真的落后。
    public static void RunArch(int entities, int rounds)
    {
        var archWorld = Arch.Core.World.Create();
        try
        {
            for (int i = 0; i < entities; i++) archWorld.Create(new StrideWide32 { F0 = 1 });
            for (int i = 0; i < entities; i++) archWorld.Create(new StrideNarrow { F0 = 1 });

            var wideDesc = new Arch.Core.QueryDescription().WithAll<StrideWide32>();
            var narrowDesc = new Arch.Core.QueryDescription().WithAll<StrideNarrow>();
            double wideMin = double.MaxValue, narrowMin = double.MaxValue;
            var sw = new System.Diagnostics.Stopwatch();
            for (int round = 0; round < rounds; round++)
            {
                wideMin = Math.Min(wideMin, MeasureArchWide(sw, archWorld, in wideDesc));
                narrowMin = Math.Min(narrowMin, MeasureArchNarrow(sw, archWorld, in narrowDesc));
            }
            double w = wideMin * 1000.0 / entities;
            double n = narrowMin * 1000.0 / entities;
            Console.WriteLine($"FSTRIDE_ARCH entities={entities} rounds={rounds} wide32_ns={w:F3} narrow_ns={n:F3} ratio_wide_narrow={w / n:F3}");
        }
        finally { archWorld.Dispose(); }
    }

    private static double MeasureArchWide(System.Diagnostics.Stopwatch sw, Arch.Core.World world, in Arch.Core.QueryDescription query)
    {
        sw.Restart();
        float sum = 0f;
        foreach (ref var chunk in world.Query(in query))
        {
            var span = chunk.GetSpan<StrideWide32>();
            int count = chunk.Size;
            for (int i = 0; i < count; i++) sum += span[i].F0;
        }
        sw.Stop();
        Sink += sum;
        return sw.Elapsed.TotalMicroseconds;
    }

    private static double MeasureArchNarrow(System.Diagnostics.Stopwatch sw, Arch.Core.World world, in Arch.Core.QueryDescription query)
    {
        sw.Restart();
        float sum = 0f;
        foreach (ref var chunk in world.Query(in query))
        {
            var span = chunk.GetSpan<StrideNarrow>();
            int count = chunk.Size;
            for (int i = 0; i < count; i++) sum += span[i].F0;
        }
        sw.Stop();
        Sink += sum;
        return sw.Elapsed.TotalMicroseconds;
    }
    private static double Measure<TJob>(System.Diagnostics.Stopwatch sw, TJob job, QueryBuilder query, EntJoy.ECS.World world)
        where TJob : struct, IJobChunk
    {
        sw.Restart();
        job.Run(query, world);
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds;
    }
}
