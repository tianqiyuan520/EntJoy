using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Arch.Core;
using Arch.Core.Utils;
using EntJoy.ECS;
using ArchWorld = Arch.Core.World;
using EntWorld = EntJoy.ECS.World;

// 组件数（arity）扫描：同一份工作（每个实体 a += 其余列之和）在 2..6 组件下，
// 分别测 EntJoy 实体级 ForEach 与 Arch 实体级 InlineQuery，用来判断某一方的跳变是规模效应还是分支特例。
public struct D : IComponentData { public int Value; }
public struct E : IComponentData { public int Value; }
public struct F : IComponentData { public int Value; }

public struct ArityEnt2 : IEntityQueryForEach<A, B>
{
    public void Execute(ref A a, ref B b) { var v = a; v.Value += b.Value; a = v; }
}
public struct ArityEnt3 : IEntityForEach<A, B, C>
{
    public void Execute(ref A a, ref B b, ref C c) { var v = a; v.Value += b.Value + c.Value; a = v; }
}
public struct ArityEnt4 : IEntityForEach<A, B, C, D>
{
    public void Execute(ref A a, ref B b, ref C c, ref D d) { var v = a; v.Value += b.Value + c.Value + d.Value; a = v; }
}
public struct ArityEnt5 : IEntityForEach<A, B, C, D, E>
{
    public void Execute(ref A a, ref B b, ref C c, ref D d, ref E e) { var v = a; v.Value += b.Value + c.Value + d.Value + e.Value; a = v; }
}
public struct ArityEnt6 : IEntityForEach<A, B, C, D, E, F>
{
    public void Execute(ref A a, ref B b, ref C c, ref D d, ref E e, ref F f) { var v = a; v.Value += b.Value + c.Value + d.Value + e.Value + f.Value; a = v; }
}

public struct ArityArch2 : IForEach<A, B>
{
    public void Update(ref A a, ref B b) { var v = a; v.Value += b.Value; a = v; }
}
public struct ArityArch3 : IForEach<A, B, C>
{
    public void Update(ref A a, ref B b, ref C c) { var v = a; v.Value += b.Value + c.Value; a = v; }
}
public struct ArityArch4 : IForEach<A, B, C, D>
{
    public void Update(ref A a, ref B b, ref C c, ref D d) { var v = a; v.Value += b.Value + c.Value + d.Value; a = v; }
}
public struct ArityArch5 : IForEach<A, B, C, D, E>
{
    public void Update(ref A a, ref B b, ref C c, ref D d, ref E e) { var v = a; v.Value += b.Value + c.Value + d.Value + e.Value; a = v; }
}
public struct ArityArch6 : IForEach<A, B, C, D, E, F>
{
    public void Update(ref A a, ref B b, ref C c, ref D d, ref E e, ref F f) { var v = a; v.Value += b.Value + c.Value + d.Value + e.Value + f.Value; a = v; }
}

public static class ArityScan
{
    // 每档只改组件数这一件事：实体数、工作体（a += 其余列）、测量协议都相同。
    public static void Run(int entities)
    {
        Console.WriteLine($"ARITY_HEAD entities={entities} arities=2,3,4,5,6 warmup={TraversalProtocol.Warmup} reps={TraversalProtocol.Repetitions}");
        for (int n = 2; n <= 6; n++) Measure(n, entities);
    }

    private static Type[] Types(int n)
    {
        var all = new[] { typeof(A), typeof(B), typeof(C), typeof(D), typeof(E), typeof(F) };
        return all.Take(n).ToArray();
    }

    private static int Seed(int n)
    {
        // B..F 的值：1,2,3,4,5 中取前 n-1 个。
        return n;
    }

    private static void Measure(int n, int entities)
    {
        var types = Types(n);
        using var world = new EntWorld($"arity-{n}", threadSafe: false);
        var em = world.EntityManager;
        var arch = ArchWorld.Create();
        var archTypes = types.Select(t => (Arch.Core.Utils.ComponentType)t).ToArray();

        var entEntities = new EntJoy.ECS.Entity[entities];
        var archEntities = new Arch.Core.Entity[entities];
        // 与 SystemComparison.Setup 一致：查询描述先于实体创建（Arch 的查询准备依赖此时的原型集合）。
        var desc = new QueryDescription { All = archTypes };
        // 与 SystemComparison.Setup 一致：预分配 Arch 的块存储，否则两边的块几何不同，读数不可比。
        arch.Reserve(archTypes, entities);
        for (int i = 0; i < entities; i++)
        {
            entEntities[i] = em.NewEntity(types);
            archEntities[i] = arch.Create(archTypes);
            em.Set(entEntities[i], new B { Value = 1 });
            arch.Set(archEntities[i], new B { Value = 1 });
            if (n >= 3) { em.Set(entEntities[i], new C { Value = 2 }); arch.Set(archEntities[i], new C { Value = 2 }); }
            if (n >= 4) { em.Set(entEntities[i], new D { Value = 3 }); arch.Set(archEntities[i], new D { Value = 3 }); }
            if (n >= 5) { em.Set(entEntities[i], new E { Value = 4 }); arch.Set(archEntities[i], new E { Value = 4 }); }
            if (n >= 6) { em.Set(entEntities[i], new F { Value = 5 }); arch.Set(archEntities[i], new F { Value = 5 }); }
        }

        // 复用上面已建好的查询描述。
        Action entRun = n switch
        {
            2 => () => { var b = new ArityEnt2(); world.Query<A, B>().ForEach(ref b); },
            3 => () => { var b = new ArityEnt3(); world.Query<A, B, C>().ForEach(ref b); },
            4 => () => { var b = new ArityEnt4(); world.Query<A, B, C, D>().ForEach(ref b); },
            5 => () => { var b = new ArityEnt5(); world.Query<A, B, C, D, E>().ForEach(ref b); },
            _ => () => { var b = new ArityEnt6(); world.Query<A, B, C, D, E, F>().ForEach(ref b); },
        };
        Action archRun = n switch
        {
            2 => () => { var b = new ArityArch2(); arch.InlineQuery<ArityArch2, A, B>(in desc, ref b); },
            3 => () => { var b = new ArityArch3(); arch.InlineQuery<ArityArch3, A, B, C>(in desc, ref b); },
            4 => () => { var b = new ArityArch4(); arch.InlineQuery<ArityArch4, A, B, C, D>(in desc, ref b); },
            5 => () => { var b = new ArityArch5(); arch.InlineQuery<ArityArch5, A, B, C, D, E>(in desc, ref b); },
            _ => () => { var b = new ArityArch6(); arch.InlineQuery<ArityArch6, A, B, C, D, E, F>(in desc, ref b); },
        };

        // 块级臂：同一份工作体按块取列后线性遍历，用来判断列数代价是否只出现在实体级路径。
        Action entChunkRun = n switch
        {
            2 => () => { foreach (var chunk in world.QueryChunks<A, B>()) { var a = chunk.Span<A>(); var b = chunk.Span<B>(); for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value; } },
            3 => () => { foreach (var chunk in world.QueryChunks<A, B, C>()) { var a = chunk.Span<A>(); var b = chunk.Span<B>(); var c = chunk.Span<C>(); for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value + c[i].Value; } },
            4 => () => { foreach (var chunk in world.QueryChunks<A, B, C, D>()) { var a = chunk.Span<A>(); var b = chunk.Span<B>(); var c = chunk.Span<C>(); var d = chunk.Span<D>(); for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value; } },
            5 => () => { foreach (var chunk in world.QueryChunks<A, B, C, D, E>()) { var a = chunk.Span<A>(); var b = chunk.Span<B>(); var c = chunk.Span<C>(); var d = chunk.Span<D>(); var e = chunk.Span<E>(); for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value + e[i].Value; } },
            _ => () => { foreach (var chunk in world.QueryChunks<A, B, C, D, E, F>()) { var a = chunk.Span<A>(); var b = chunk.Span<B>(); var c = chunk.Span<C>(); var d = chunk.Span<D>(); var e = chunk.Span<E>(); var f = chunk.Span<F>(); for (int i = 0; i < a.Length; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value + e[i].Value + f[i].Value; } },
        };
        Action archChunkRun = n switch
        {
            2 => () => { foreach (ref var ch in arch.Query(in desc)) { var a = ch.GetSpan<A>(); var b = ch.GetSpan<B>(); for (int i = 0; i < ch.Size; i++) a[i].Value += b[i].Value; } },
            3 => () => { foreach (ref var ch in arch.Query(in desc)) { var a = ch.GetSpan<A>(); var b = ch.GetSpan<B>(); var c = ch.GetSpan<C>(); for (int i = 0; i < ch.Size; i++) a[i].Value += b[i].Value + c[i].Value; } },
            4 => () => { foreach (ref var ch in arch.Query(in desc)) { var a = ch.GetSpan<A>(); var b = ch.GetSpan<B>(); var c = ch.GetSpan<C>(); var d = ch.GetSpan<D>(); for (int i = 0; i < ch.Size; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value; } },
            5 => () => { foreach (ref var ch in arch.Query(in desc)) { var a = ch.GetSpan<A>(); var b = ch.GetSpan<B>(); var c = ch.GetSpan<C>(); var d = ch.GetSpan<D>(); var e = ch.GetSpan<E>(); for (int i = 0; i < ch.Size; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value + e[i].Value; } },
            _ => () => { foreach (ref var ch in arch.Query(in desc)) { var a = ch.GetSpan<A>(); var b = ch.GetSpan<B>(); var c = ch.GetSpan<C>(); var d = ch.GetSpan<D>(); var e = ch.GetSpan<E>(); var f = ch.GetSpan<F>(); for (int i = 0; i < ch.Size; i++) a[i].Value += b[i].Value + c[i].Value + d[i].Value + e[i].Value + f[i].Value; } },
        };

        // 校验：清零后各跑一次，比较 A 的最终值（两侧都必须等于各列之和）。
        int expect = SumExpect(n);
        ClearEnt(world);
        entRun();
        int entValue = em.GetComponentReadOnly<A>(entEntities[0]).Value;
        ClearArch(arch, archTypes, entities);
        archRun();
        int archValue = arch.Get<A>(archEntities[0]).Value;
        Console.WriteLine($"ARITY_VERIFY n={n} expect={expect} entjoy={entValue} arch={archValue} ok={(entValue == expect && archValue == expect)}");
        ClearEnt(world);
        entChunkRun();
        int entChunkValue = em.GetComponentReadOnly<A>(entEntities[0]).Value;
        ClearArch(arch, archTypes, entities);
        archChunkRun();
        int archChunkValue = arch.Get<A>(archEntities[0]).Value;
        Console.WriteLine($"ARITY_VERIFY_CHUNK n={n} expect={expect} entjoy={entChunkValue} arch={archChunkValue} ok={(entChunkValue == expect && archChunkValue == expect)}");

        double[] entTimes = ComparisonTiming.Measure(entRun, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
        double[] archTimes = ComparisonTiming.Measure(archRun, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
        // 同一臂在 EntJoy 之后重量一次：读数若随测量顺序变，说明该档受宿主/堆状态影响，不能当基准。
        double[] archAgain = ComparisonTiming.Measure(archRun, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
        // 体放在字段上（与 SystemComparison 的写法一致）再测一次，用来判断读数差是否来自体的存放位置。
        double[] archField = n == 2 ? MeasureArchField2(in desc, arch, TraversalProtocol.Warmup, TraversalProtocol.Repetitions) : Array.Empty<double>();
        Console.WriteLine($"ARITY_ROW n={n} arm=ent-forEach us={Median(entTimes):F2} ns_per_entity={Median(entTimes) * 1000.0 / entities:F2}");
        Console.WriteLine($"ARITY_ROW n={n} arm=arch-inlinequery us={Median(archTimes):F2} ns_per_entity={Median(archTimes) * 1000.0 / entities:F2}");
        Console.WriteLine($"ARITY_ROW n={n} arm=arch-inlinequery-repeat us={Median(archAgain):F2} ns_per_entity={Median(archAgain) * 1000.0 / entities:F2}");
        if (archField.Length > 0)
            Console.WriteLine($"ARITY_ROW n={n} arm=arch-inlinequery-field us={Median(archField):F2} ns_per_entity={Median(archField) * 1000.0 / entities:F2}");

        double[] entChunkTimes = ComparisonTiming.Measure(entChunkRun, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
        double[] archChunkTimes = ComparisonTiming.Measure(archChunkRun, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
        Console.WriteLine($"ARITY_ROW n={n} arm=ent-chunk us={Median(entChunkTimes):F2} ns_per_entity={Median(entChunkTimes) * 1000.0 / entities:F2}");
        Console.WriteLine($"ARITY_ROW n={n} arm=arch-chunk us={Median(archChunkTimes):F2} ns_per_entity={Median(archChunkTimes) * 1000.0 / entities:F2}");

        // 对照：同一进程内再用 SystemComparison（--matched-query 的宿主探针）跑同一档，
        // 用来判定"两种宿主读数的差"出在探针建世界的方式上，而不是进程状态。
        if (n <= 3)
        {
            int scanChunks = 0, scanEntities = 0;
            foreach (ref var ch in arch.Query(in desc)) { scanChunks++; scanEntities += ch.Size; }
            var probe = new SystemComparison { Components = n, EntityCount = entities };
            try
            {
                probe.Setup();
                var probeEnt = new Action(probe.EntJoy);
                var probeArch = new Action(probe.Arch);
                double[] pe = ComparisonTiming.Measure(probeEnt, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                double[] pa = ComparisonTiming.Measure(probeArch, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                Console.WriteLine($"ARITY_GEOM n={n} scan_chunks={scanChunks} scan_entities={scanEntities} probe_chunks={probe.ArchChunkCount()} probe_entities={probe.EntityCount}");
                Console.WriteLine($"ARITY_ROW n={n} arm=probe-ent us={Median(pe):F2} ns_per_entity={Median(pe) * 1000.0 / entities:F2}");
                Console.WriteLine($"ARITY_ROW n={n} arm=probe-arch us={Median(pa):F2} ns_per_entity={Median(pa) * 1000.0 / entities:F2}");
            }
            finally { probe.Cleanup(); }
        }
        ArchWorld.Destroy(arch);
    }

    private static int SumExpect(int n) => n switch { 2 => 1, 3 => 3, 4 => 6, 5 => 10, _ => 15 };

    private static ArityArch2 s_archBody2;

    private static double[] MeasureArchField2(in QueryDescription desc, Arch.Core.World arch, int warmup, int reps)
    {
        var d = desc;
        return ComparisonTiming.Measure(() => arch.InlineQuery<ArityArch2, A, B>(in d, ref s_archBody2), warmup, reps);
    }

    private static void ClearEnt(EntWorld world)
    {
        foreach (var chunk in world.Query<A, B>())
            chunk.Span<A>().Clear();
    }

    private static void ClearArch(Arch.Core.World arch, Arch.Core.Utils.ComponentType[] types, int entities)
    {
        var desc = new QueryDescription { All = types };
        foreach (ref var chunk in arch.Query(in desc))
            chunk.GetSpan<A>().Slice(0, chunk.Size).Clear();
    }

    private static double Median(double[] values)
    {
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy.Length % 2 == 1 ? copy[copy.Length / 2] : (copy[copy.Length / 2 - 1] + copy[copy.Length / 2]) / 2;
    }
}
