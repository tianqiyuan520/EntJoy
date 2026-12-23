using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Arch.Core;
using Arch.Core.Utils;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using EntJoy.ECS;
using EntJoy.ECS.JobSystem;
using EntJoy.JobSystem;
using NativeTranspiler;
using ArchWorld = Arch.Core.World;
using EntWorld = EntJoy.ECS.World;

// 分层编译与动态 PGO 会把热循环重编译成向量化版本，同一段代码在两档之间可差数倍；
// 读数必须带上档位才能比较，未设置时按运行时默认档记录。
Console.WriteLine($"[MEASURE] tiered={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default"} tiered_pgo={Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "default"} quickjit_loops={Environment.GetEnvironmentVariable("DOTNET_TC_QuickJitForLoops") ?? "default"}");

if (args.Length > 0 && args[0] == "--matched-unity")
{
    foreach (int components in new[] { 2, 3 })
    {
        var probe = new SystemComparison { Components = components };
        try
        {
            probe.Setup();
            double[] times = ComparisonTiming.Measure(probe.EntJoyJobCpp);
            probe.VerifyEnt(4 + ComparisonTiming.LastTotalRuns);
            Console.WriteLine($"ENTJOY_MATCHED components={components} chunks={probe.ChunkCount()} {ComparisonTiming.Describe(times)}");
        }
        finally { probe.Cleanup(); }
    }
}
else if (args.Length > 0 && args[0] == "--matched-filtered")
    FilteredComparison.Run();
else if (args.Length > 0 && args[0] == "--matched-dependency")
    DependencyComparison.Run();
else if (args.Length > 0 && args[0] == "--matched-query")
    QueryMatchedComparison.Run();
else if (args.Length > 0 && args[0] == "--traversal-matrix")
{
    // 矩阵路径每个臂新建世界，与 --ab-pair 的共享探针读数不同；块容量与档位要在这条路径上也能改，
    // 否则块数对齐只能在 --ab-pair 里做，两种口径的读数不能互比。
    foreach (string arg in args)
        if (arg.StartsWith("--chunk-capacity=", StringComparison.Ordinal))
            EntJoy.ECS.Archetype.ChunkCapacityOverride = int.Parse(arg.Substring("--chunk-capacity=".Length));
        else if (arg.StartsWith("--matrix-entities=", StringComparison.Ordinal))
            TraversalMatrix.EntityCountsOverride = new[] { int.Parse(arg.Substring("--matrix-entities=".Length)) };
    TraversalMatrix.Run(false);
}
else if (args.Length > 0 && args[0] == "--query-matrix")
    TraversalMatrix.Run(false, queryOnly: true);
else if (args.Length > 0 && args[0] == "--chunk-job-matrix")
    TraversalMatrix.Run(false, chunkJobOnly: true);
else if (args.Length > 0 && args[0] == "--raw-chunk-matrix")
    TraversalMatrix.Run(false, rawChunkOnly: true);
else if (args.Length > 0 && args[0] == "--verify-traversal-matrix")
    TraversalMatrix.Run(true);
else if (args.Length > 0 && args[0] == "--verify-native-filters")
    NativeFilterVerification.Run();
else if (args.Length > 0 && args[0] == "--job-overhead")
{
    foreach (int count in TraversalProtocol.EntityCounts)
    foreach (int components in new[] { 2, 3 })
    {
        var probe = new SystemComparison { Components = components, EntityCount = count };
        try
        {
            probe.Setup();
            var entries = new (string Name, Action Run)[]
            {
                ("job", probe.EntJoyJobCSharp),
                ("job-empty-body", probe.EntJoyEmptyJobCSharp),
                ("chunk-job", probe.EntJoyChunkJobCSharp),
                ("chunk", probe.EntJoyChunk),
                ("job-cpp", probe.EntJoyJobCpp),
                ("job-empty-cpp", probe.EntJoyEmptyJobCpp),
                ("chunk-job-cpp", probe.EntJoyChunkJobCpp),
                ("chunk-job-ispc", probe.EntJoyChunkJobIspc),
                ("chunk-job-cpp-rmw", probe.EntJoyChunkJobCppRmw),
            };
            foreach (var entry in entries)
            {
                double[] times = ComparisonTiming.Measure(entry.Run, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                Array.Sort(times);
                Console.WriteLine($"JOBOVERHEAD entities={count} components={components} entry={entry.Name} median_us={(times[5] + times[6]) / 2:F1}");
            }
        }
        finally { probe.Cleanup(); }
    }
}
else if (args.Length > 0 && args[0] == "--body-bisect")
{
// 2 组件 100k：定位 IJobEntity 生成体相对手写体的开销来源，全部走同一 Job 遍历。
    var probe = new SystemComparison { Components = 2, EntityCount = 100_000 };
    try
    {
        probe.Setup();
        var entries = new (string Name, Action Run)[]
        {
            ("job", probe.EntJoyJobCSharp),
            ("job-empty-body", probe.EntJoyEmptyJobCSharp),
            ("chunk-job", probe.EntJoyChunkJobCSharp),
            ("chunk-job-noop", probe.EntJoyChunkJobNoop),
            ("chunk", probe.EntJoyChunk),
        };
        for (int round = 0; round < 3; round++)
        {
            int first = 0, last = entries.Length - 1;
            for (int k = 0; k < entries.Length; k++)
            {
                var entry = entries[round % 2 == 0 ? first + k : last - k];
                double[] times = ComparisonTiming.Measure(entry.Run, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                Array.Sort(times);
                Console.WriteLine($"BODY_ROW round={round + 1} entry={entry.Name} median_us={(times[5] + times[6]) / 2:F1}");
            }
        }
    }
    finally { probe.Cleanup(); }
}
else if (args.Length > 0 && args[0] == "--struct")
{
    // 结构变更基准：创建/销毁实体、添加/移除组件。单次计时，按轮取最小。
    int n = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    int rounds = args.Length > 2 ? int.Parse(args[2]) : 5;
    StructuralBench.Run(n, rounds);
}
else if (args.Length > 0 && args[0] == "--enum-setup")
{
    int enumEntities = args.Length > 1 ? int.Parse(args[1]) : 1024;
    int enumIterations = args.Length > 2 ? int.Parse(args[2]) : 200000;
    EnumerateSetupBench.Run(enumEntities, enumIterations);
}
else if (args.Length > 0 && args[0] == "--struct-ecb")
{
    int n = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    int rounds = args.Length > 2 ? int.Parse(args[2]) : 7;
    EcbStructuralBench.Run(n, rounds);
}
else if (args.Length > 0 && args[0] == "--multi-archetype-filters")
{
    int n = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    // 第三个参数是关系筛选的命中率千分比，默认 500（与其余过滤一致）。
    int permille = args.Length > 2 ? int.Parse(args[2]) : 500;
    MultiArchetypeFilterBench.Run(n, permille);
}
else if (args.Length > 0 && args[0] == "--relation-churn")
{
    // 关系结构变更的规模斜率：逐实体「移除 + 重建」，与普通组件同样操作配对。
    int crounds = args.Length > 1 ? int.Parse(args[1]) : 5;
    int touched = args.Length > 2 ? int.Parse(args[2]) : 0;
    RelationChurnBench.Run(crounds, touched);
}
else if (args.Length > 0 && args[0] == "--field-stride-arch")
{
    int archStrideEntities = args.Length > 1 ? int.Parse(args[1]) : 2_000_000;
    int archStrideRounds = args.Length > 2 ? int.Parse(args[2]) : 9;
    FieldStrideBench.RunArch(archStrideEntities, archStrideRounds);
}else if (args.Length > 0 && args[0] == "--field-stride")
{
    // 宽组件只读几个字段时的块内步长成本：32 B / 64 B 结构体与 4 B 单字段组件在相同实体数下对照。
    int strideEntities = args.Length > 1 ? int.Parse(args[1]) : 2_000_000;
    int strideRounds = args.Length > 2 ? int.Parse(args[2]) : 9;
    FieldStrideBench.Run(strideEntities, strideRounds);
}
else if (args.Length > 0 && args[0] == "--query-snapshot")
{
    // 结构变更后的首次查询会重建 Chunk 快照：成对测量重建与复用两段的耗时和托管分配。
    int qsEntities = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    int qsRounds = args.Length > 2 ? int.Parse(args[2]) : 300;
    QuerySnapshotBench.Run(qsEntities, qsRounds);
}
else if (args.Length > 0 && args[0] == "--chunk-layout")
{
    // 布局诊断：打印两侧每档的块数、块内实体数与块地址分布，用于确认对照臂处理的是同一份工作。
    foreach (int components in new[] { 2, 3 })
    {
        var probe = new SystemComparison { Components = components, EntityCount = 100_000 };
        try
        {
            probe.Setup();
            probe.DumpChunkLayout();
        }
        finally { probe.Cleanup(); }
    }
}
else if (args.Length > 0 && args[0] == "--ab-pair")
{
// 成对交错：循环里只放被测两臂，轮内 A/B 顺序反转，剔除其它臂的邻居效应对比值的干扰。
    string pairA = args.Length > 1 ? args[1] : "query";
    string pairB = args.Length > 2 ? args[2] : "arch-query";
    int pairRounds = args.Length > 3 ? int.Parse(args[3]) : 15;
    // 可选容量覆盖：把 EntJoy 的块容量强行对齐到对照实现，用于分离「块数/容量」与「实现」两个因素。
    int pairCapacity = args.Length > 4 ? int.Parse(args[4]) : 0;
    // 可选实体数：1 千档要配容量覆盖时也要能改档位。
    int pairEntities = args.Length > 5 ? int.Parse(args[5]) : 100_000;
    // 可选组件数：便于按 Arch 实际 chunk 容量分别做严格对齐。
    int pairComponentCount = args.Length > 6 ? int.Parse(args[6]) : 0;
    EntJoy.ECS.Archetype.ChunkCapacityOverride = pairCapacity;
    int[] pairComponents = pairA.StartsWith("query-enabled-") || pairB.StartsWith("query-enabled-")
        ? new[] { 2 }
        : pairComponentCount is 2 or 3 ? new[] { pairComponentCount } : new[] { 2, 3 };
    foreach (int components in pairComponents)
    {
        var probe = new SystemComparison { Components = components, EntityCount = pairEntities };
        try
        {
            probe.Setup();
            var arms = new (string Name, Action Run)[]
            {
                ("query", probe.EntJoy),
                ("query-iterator", probe.EntJoyChunkTyped),
                ("query-callback", probe.EntJoyQueryForEach),
                ("chunk", probe.EntJoyChunk),
                ("chunk-typed", probe.EntJoyChunkTyped),
                ("job", probe.EntJoyJobCSharp),
                ("chunk-job", probe.EntJoyChunkJobCSharp),
                ("job-cpp", probe.EntJoyJobCpp),
                ("chunk-job-cpp", probe.EntJoyChunkJobCpp),
                ("chunk-job-ispc", probe.EntJoyChunkJobIspc),
                ("chunk-job-cpp-rmw", probe.EntJoyChunkJobCppRmw),
                ("query-movenext", probe.EntJoyMoveNextOnly),
                ("query-read1", probe.EntJoyRead1Only),
                ("query-shared", probe.EntJoyShared),
                ("query-shared-base", probe.EntJoySharedBase),
                ("query-rel", probe.EntJoyRelationship),
                ("query-rel-manual", probe.EntJoyRelationshipManual),
                ("query-rel-enabled", probe.EntJoyRelationshipEnabled),
                ("query-rel-base", probe.EntJoyRelationshipBase),
                ("query-enabled", probe.EntJoyEnabled),
                ("query-enabled-update", probe.EntJoyEnabledUpdate),
                ("query-enabled-cb", probe.EntJoyEnabledCallback),
                ("query-shared-base-cb", probe.EntJoySharedBaseCallback),
                ("query-changed", probe.EntJoyChanged),
                ("query-changed-none", probe.EntJoyChangedNone),
                ("query-changed-base", probe.EntJoyChangedBase),
                ("query-clean-base", probe.EntJoyCleanBase),
                ("arch-query", probe.Arch),
                ("arch-query-iterator", probe.ArchChunk),
                ("arch-query-callback", probe.Arch),
                ("arch-query-iterator-movenext", probe.ArchEntityIteratorMoveNextOnly),
                ("arch-query-iterator-read1", probe.ArchEntityIteratorRead1Only),
                ("arch-query-movenext", probe.ArchMoveNextOnly),
                ("arch-chunk", probe.ArchChunk),
                ("chunk-movenext", probe.EntJoyChunkMoveNext),
                ("chunk-length", probe.EntJoyChunkLength),
                ("writable-guard", probe.WritableGuardOnly),
                ("absent-remove", probe.RemoveAbsentOnly),
            ("absent-destroy", probe.DestroyAbsentOnly),
                ("arch-chunk-length", probe.ArchChunkLength),
                ("arch-chunk-movenext", probe.ArchChunkMoveNext),
                ("random-get", probe.EntJoyRandomGet),
                ("random-get-direct", probe.EntJoyRandomGetDirect),
                ("arch-random-get", probe.ArchRandomGet),
                ("random-set", probe.EntJoyRandomSet),
                ("random-setcomponent", probe.EntJoyRandomSetComponent),
                ("arch-random-set", probe.ArchRandomSet),
                ("chunk-foreach-cb", probe.EntJoyChunkForEach),
                ("query-foreach-cb", probe.EntJoyQueryForEach),
                ("chunk-scalar", probe.EntJoyChunkScalar),
                ("query-inplace", probe.EntJoyQueryInPlace),
                ("chunk-copy-body", probe.EntJoyChunkCopyBody),
                ("enabled-toggle", probe.EntJoyEnabledToggle),
            };
            Action runA = null, runB = null;
            foreach (var arm in arms)
            {
                if (arm.Name == pairA) runA = arm.Run;
                if (arm.Name == pairB) runB = arm.Run;
            }
            if (runA == null || runB == null) throw new ArgumentException($"Unknown arm in pair: {pairA} / {pairB}");
            bool matchedIteratorPair = (pairA == "query-iterator" && pairB == "arch-query-iterator")
                || (pairA == "arch-query-iterator" && pairB == "query-iterator");
            bool matchedCallbackPair = (pairA == "query-callback" && pairB == "arch-query-callback")
                || (pairA == "arch-query-callback" && pairB == "query-callback");
            bool verifyMatchedTraversal = matchedIteratorPair || matchedCallbackPair;
            int verifiedCalls = 0;
            if (verifyMatchedTraversal)
            {
                probe.ResetTraversalData();
                runA();
                if (pairA.StartsWith("query-", StringComparison.Ordinal)) probe.VerifyEnt(1);
                else probe.VerifyArch(1);
                runB();
                if (pairB.StartsWith("query-", StringComparison.Ordinal)) probe.VerifyEnt(1);
                else probe.VerifyArch(1);
                verifiedCalls = 1;
                probe.VerifyInputs(true);
                probe.VerifyInputs(false);
            }
            var ratios = new List<double>();
            // 最小值是可复现的统计量：同一构建内偶发慢轮会把中位抬到 20% 以外，最小值两次重复相差不到 1%。
            double minA = double.MaxValue, minB = double.MaxValue;
            // 两条臂各自累计实际执行次数：墙钟预热之下 A/B 的预热次数会不同，不能共用一个计数。
            int runsA = verifiedCalls, runsB = verifiedCalls;
            for (int round = 0; round < pairRounds; round++)
            {
                double a, b;
                if (round % 2 == 0) { a = MeasureArm(runA); runsA += ComparisonTiming.LastTotalRuns; b = MeasureArm(runB); runsB += ComparisonTiming.LastTotalRuns; }
                else { b = MeasureArm(runB); runsB += ComparisonTiming.LastTotalRuns; a = MeasureArm(runA); runsA += ComparisonTiming.LastTotalRuns; }
                if (a < minA) minA = a;
                if (b < minB) minB = b;
                ratios.Add(a / b);
                Console.WriteLine($"ABPAIR_ROW round={round + 1} components={components} a={pairA} b={pairB} a_us={a:F1} b_us={b:F1} ratio={a / b:F4}");
            }
            if (verifyMatchedTraversal)
            {
                if (pairA.StartsWith("query-", StringComparison.Ordinal)) { probe.VerifyEnt(runsA); probe.VerifyArch(runsB); }
                else { probe.VerifyArch(runsA); probe.VerifyEnt(runsB); }
                probe.VerifyInputs(true);
                probe.VerifyInputs(false);
            }
            ratios.Sort();
            int faster = 0;
            foreach (double r in ratios) if (r < 1) faster++;
            Console.WriteLine($"ABPAIR_SUM components={components} a={pairA} b={pairB} n={ratios.Count} median_ratio={ratios[ratios.Count / 2]:F4} faster={faster} a_min_us={minA:F1} b_min_us={minB:F1} min_ratio={minA / minB:F4} entities={pairEntities} capacity={pairCapacity} chunks={probe.ChunkCount()} arch_chunks={probe.ArchChunkCount()}");

            static double MeasureArm(Action run)
            {
                double[] times = ComparisonTiming.Measure(run, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                Array.Sort(times);
                return (times[5] + times[6]) / 2;
            }
        }
        finally { probe.Cleanup(); }
    }
}
else if (args.Length > 0 && args[0] == "--ab")
{
// 交错重复：同一进程内多轮测同一组入口，轮内顺序反转，用于消除热漂移后的配对比较。
    int abRounds = args.Length > 1 ? int.Parse(args[1]) : 6;
    int abCapacity = args.Length > 2 ? int.Parse(args[2]) : 0;
    EntJoy.ECS.Archetype.ChunkCapacityOverride = abCapacity;
    try
    {
    foreach (int components in new[] { 2, 3 })
    {
        var probe = new SystemComparison { Components = components, EntityCount = 100_000 };
        try
        {
            probe.Setup();
            for (int round = 0; round < abRounds; round++)
            {
                var entries = new (string Name, Action Run)[]
                {
                    ("query", probe.EntJoy),
                    ("query-inplace", probe.EntJoyQueryInPlace),
                    ("chunk", probe.EntJoyChunk),
                    ("chunk-copy-body", probe.EntJoyChunkCopyBody),
                    ("chunk-foreach-cb", probe.EntJoyChunkForEach),
                    ("query-foreach-cb", probe.EntJoyQueryForEach),
                    ("chunk-scalar", probe.EntJoyChunkScalar),
                    ("job", probe.EntJoyJobCSharp),
                    ("chunk-job", probe.EntJoyChunkJobCSharp),
                    ("query-movenext", probe.EntJoyMoveNextOnly),
                    ("query-read1", probe.EntJoyRead1Only),
                    ("chunk-movenext", probe.EntJoyChunkMoveNext),
                    ("arch-query", probe.Arch),
                    ("arch-query-movenext", probe.ArchMoveNextOnly),
                    ("arch-chunk", probe.ArchChunk),
                };
                int first = 0, last = entries.Length - 1;
                for (int k = 0; k < entries.Length; k++)
                {
                    var entry = entries[round % 2 == 0 ? first + k : last - k];
                    double[] times = ComparisonTiming.Measure(entry.Run, TraversalProtocol.Warmup, TraversalProtocol.Repetitions);
                    Array.Sort(times);
                    Console.WriteLine($"AB_ROW round={round + 1} components={components} entry={entry.Name} median_us={(times[5] + times[6]) / 2:F1}");
                }
            }
        }
        finally { probe.Cleanup(); }
    }
    }
    finally { EntJoy.ECS.Archetype.ChunkCapacityOverride = 0; }
}
else if (args.Length > 0 && args[0] == "--chunk-parallel")
{
    // 并行伸缩：块容量是进程级静态，一个进程只测一个容量；worker 数在进程内逐档限制。
    int plEntities = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    int plWorkers = args.Length > 2 ? int.Parse(args[2]) : 8;
    if (args.Length > 3) EntJoy.ECS.Archetype.ChunkCapacityOverride = int.Parse(args[3]);
    ChunkParallelBench.Run(plEntities, plWorkers);
}
else if (args.Length > 0 && args[0] == "--chunk-heavy")
{
    int plEntities = args.Length > 1 ? int.Parse(args[1]) : 100_000;
    int plWorkers = args.Length > 2 ? int.Parse(args[2]) : 8;
    if (args.Length > 3) EntJoy.ECS.Archetype.ChunkCapacityOverride = int.Parse(args[3]);
    ChunkParallelBench.RunHeavy(plEntities, plWorkers);
}
else if (args.Length > 0 && args[0] == "--arity-scan")
{
    // 组件数扫描：同一份工作体在 2..6 组件下对比 EntJoy 实体级 ForEach 与 Arch InlineQuery。
    ArityScan.Run(args.Length > 1 ? int.Parse(args[1]) : 100_000);
}
else if (args.Length > 0 && args[0] == "--allocation-probe")
{
    JobScheduler.Initialize(2);
    if (!JobScheduler.IsNative) throw new InvalidOperationException("Native scheduler required for allocation probe");
    try
    {
        foreach (int components in new[] { 2, 3 })
        {
            var probe = new SystemComparison { Components = components };
            probe.Setup();
            for (int i = 0; i < 100; i++) probe.EntJoyJobCpp();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++) probe.EntJoyJobCpp();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"C++ Job ({components} components) bytes/call: {allocated / 100_000.0}");
            probe.VerifyEnt(100_104);
            for (int i = 0; i < 100; i++) probe.EntJoy();
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++) probe.EntJoy();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"Query ({components} components) bytes/call: {allocated / 100_000.0}");
            probe.VerifyEnt(200_204);
            probe.VerifyCacheRebuild();
            probe.VerifyEnabledFilter();
            probe.VerifyLargeEnabledFilter();
            probe.VerifyEnabledDependency();
            probe.Cleanup();
        }
    }
    finally { JobScheduler.Shutdown(); }
}
else
    BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

// 结构变更基准：两侧用相同的逐实体调用语义，单次计时、按轮取最小；复位一律在计时之外。
internal static class StructuralBench
{
    private static readonly string[] Ops = { "create", "add", "remove", "destroy" };

    // 逐轮交替两侧、逐操作成对：同一轮里 EntJoy 与 Arch 只隔一次复位，比值可跨构建比较。
    public static void Run(int n, int rounds)
    {
        Console.WriteLine($"STRUCT_HEAD entities={n} rounds={rounds}");
        // 与 Arch 侧对称：类型在这里解析一次，循环里传预解析好的 ComponentType。
        var entComps2 = new[] { EntJoy.ECS.ComponentTypeManager.GetComponentType(typeof(A)), EntJoy.ECS.ComponentTypeManager.GetComponentType(typeof(B)) };
        var entComps3 = new[] { EntJoy.ECS.ComponentTypeManager.GetComponentType(typeof(A)), EntJoy.ECS.ComponentTypeManager.GetComponentType(typeof(B)), EntJoy.ECS.ComponentTypeManager.GetComponentType(typeof(C)) };
        var archTypes2 = new Arch.Core.Utils.ComponentType[] { typeof(A), typeof(B) };
        var archTypes3 = new Arch.Core.Utils.ComponentType[] { typeof(A), typeof(B), typeof(C) };
        var sw = new System.Diagnostics.Stopwatch();
        var entMin = new double[Ops.Length];
        var archMin = new double[Ops.Length];
        for (int i = 0; i < Ops.Length; i++) { entMin[i] = double.MaxValue; archMin[i] = double.MaxValue; }

        using var world = new EntWorld("structural", threadSafe: false);
        var m = world.EntityManager;
        var arch = ArchWorld.Create();
        var entBuffer = new EntJoy.ECS.Entity[n];
        var archBuffer = new Arch.Core.Entity[n];

        // 第 0 轮是预热轮：首轮既带 JIT 增量，又落在全新 Chunk 上（复用槽位无需清槽），
        // 与后续轮不是同一份工作，让它参与取最小会得到无法复现的读数。
        for (int r = 0; r <= rounds; r++)
        {
            bool entFirst = r % 2 == 1;
            for (int o = 0; o < Ops.Length; o++)
            {
                if (entFirst)
                {
                    EntOp(o, m, entBuffer, n, entComps2, entComps3, sw, ref entMin[o], r);
                    ArchOp(o, arch, archBuffer, n, archTypes2, archTypes3, sw, ref archMin[o], r);
                }
                else
                {
                    ArchOp(o, arch, archBuffer, n, archTypes2, archTypes3, sw, ref archMin[o], r);
                    EntOp(o, m, entBuffer, n, entComps2, entComps3, sw, ref entMin[o], r);
                }
            }
        }

        for (int i = 0; i < Ops.Length; i++)
            Console.WriteLine(
                $"STRUCT_RATIO op={Ops[i]} entjoy_us={entMin[i]:F1} arch_us={archMin[i]:F1} ratio={entMin[i] / archMin[i]:F4} " +
                $"ns_entjoy={entMin[i] * 1000.0 / n:F2} ns_arch={archMin[i] * 1000.0 / n:F2}");
        ArchWorld.Destroy(arch);
    }

    private static void EntOp(int op, EntityManager m, EntJoy.ECS.Entity[] buf, int n,
        EntJoy.ECS.ComponentType[] c2, EntJoy.ECS.ComponentType[] c3, System.Diagnostics.Stopwatch sw, ref double min, int round)
    {
        switch (op)
        {
            case 0:
                sw.Restart();
                for (int i = 0; i < n; i++) buf[i] = m.NewEntity(c2);
                sw.Stop();
                Report("create", "EntJoy", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) m.DestroyEntity(buf[i]);
                break;
            case 1:
                for (int i = 0; i < n; i++) buf[i] = m.NewEntity(c2);
                sw.Restart();
                for (int i = 0; i < n; i++) m.AddComponent<C>(buf[i], default);
                sw.Stop();
                Report("add", "EntJoy", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) m.DestroyEntity(buf[i]);
                break;
            case 2:
                for (int i = 0; i < n; i++) buf[i] = m.NewEntity(c3);
                sw.Restart();
                for (int i = 0; i < n; i++) m.RemoveComponent<C>(buf[i]);
                sw.Stop();
                Report("remove", "EntJoy", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) m.DestroyEntity(buf[i]);
                break;
            default:
                for (int i = 0; i < n; i++) buf[i] = m.NewEntity(c2);
                sw.Restart();
                for (int i = 0; i < n; i++) m.DestroyEntity(buf[i]);
                sw.Stop();
                Report("destroy", "EntJoy", round, sw.Elapsed.TotalMicroseconds, ref min);
                break;
        }
    }

    private static void ArchOp(int op, Arch.Core.World arch, Arch.Core.Entity[] buf, int n,
        Arch.Core.Utils.ComponentType[] t2, Arch.Core.Utils.ComponentType[] t3,
        System.Diagnostics.Stopwatch sw, ref double min, int round)
    {
        switch (op)
        {
            case 0:
                sw.Restart();
                for (int i = 0; i < n; i++) buf[i] = arch.Create(t2);
                sw.Stop();
                Report("create", "Arch", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) arch.Destroy(buf[i]);
                break;
            case 1:
                for (int i = 0; i < n; i++) buf[i] = arch.Create(t2);
                sw.Restart();
                for (int i = 0; i < n; i++) arch.Add<C>(buf[i], default);
                sw.Stop();
                Report("add", "Arch", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) arch.Destroy(buf[i]);
                break;
            case 2:
                for (int i = 0; i < n; i++) buf[i] = arch.Create(t3);
                sw.Restart();
                for (int i = 0; i < n; i++) arch.Remove<C>(buf[i]);
                sw.Stop();
                Report("remove", "Arch", round, sw.Elapsed.TotalMicroseconds, ref min);
                for (int i = 0; i < n; i++) arch.Destroy(buf[i]);
                break;
            default:
                for (int i = 0; i < n; i++) buf[i] = arch.Create(t2);
                sw.Restart();
                for (int i = 0; i < n; i++) arch.Destroy(buf[i]);
                sw.Stop();
                Report("destroy", "Arch", round, sw.Elapsed.TotalMicroseconds, ref min);
                break;
        }
    }

    private static void Report(string op, string framework, int round, double us, ref double min)
    {
        if (round == 0) return;
        if (us < min) min = us;
        Console.WriteLine($"STRUCT_ROW op={op} framework={framework} round={round} us={us:F1}");
    }
}

internal static class RelationChurnBench
{
    private static readonly int[] Sizes = { 2_000, 8_000, 32_000, 100_000 };

    // ns/op 随实体数上升即为超线性；第 0 轮是预热轮（带首次 JIT 与全新块），不计入最小值。
    // 小规模的读数落在 tiered JIT 的未优化代码里，跨规模比较须以 DOTNET_TieredCompilation=0 运行。
    public static void Run(int rounds, int touched)
    {
        foreach (int n in Sizes)
        {
            using var world = new EntWorld($"relation-churn-{n}", threadSafe: false);
            var manager = world.EntityManager;
            var target = manager.NewEntity(typeof(A));
            var related = new EntJoy.ECS.Entity[n];
            for (int i = 0; i < n; i++)
            {
                related[i] = manager.NewEntity(typeof(A), typeof(B), typeof(RelMark));
                manager.AddRelationship<RelMark>(related[i], target);
            }
            int work = touched > 0 ? Math.Min(touched, n) : n;
            var plain = new EntJoy.ECS.Entity[n];
            for (int i = 0; i < n; i++) plain[i] = manager.NewEntity(typeof(A), typeof(B), typeof(C));

            var altTarget = manager.NewEntity(typeof(A));
            double relationMin = double.MaxValue, plainMin = double.MaxValue, retargetMin = double.MaxValue;
            var sw = new System.Diagnostics.Stopwatch();
            for (int round = 0; round <= rounds; round++)
            {
                if (round % 2 == 1)
                {
                    plainMin = Math.Min(plainMin, Plain(manager, plain, sw, work));
                    relationMin = Math.Min(relationMin, Relation(manager, related, target, sw, work));
                    retargetMin = Math.Min(retargetMin, Retarget(manager, related, target, altTarget, sw, work));
                }
                else
                {
                    retargetMin = Math.Min(retargetMin, Retarget(manager, related, target, altTarget, sw, work));
                    relationMin = Math.Min(relationMin, Relation(manager, related, target, sw, work));
                    plainMin = Math.Min(plainMin, Plain(manager, plain, sw, work));
                }
            }
            Console.WriteLine($"RCHURN_SUM entities={n} work={work} rel_us={relationMin:F1} plain_us={plainMin:F1} " +
                $"ratio={relationMin / plainMin:F4} rel_ns={relationMin * 1000.0 / work:F2} plain_ns={plainMin * 1000.0 / work:F2} " +
                $"retarget_us={retargetMin:F1} retarget_ns={retargetMin * 1000.0 / work:F2}");
        }
    }

    private static double Relation(EntityManager manager, EntJoy.ECS.Entity[] entities,
        EntJoy.ECS.Entity target, System.Diagnostics.Stopwatch sw, int count)
    {
        sw.Restart();
        for (int i = 0; i < count; i++)
        {
            manager.RemoveRelationship<RelMark>(entities[i]);
            manager.AddRelationship<RelMark>(entities[i], target);
        }
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds;
    }

    // 原地改 target：列已存在时不发生结构变更，只更新槽位与反向索引。
    private static double Retarget(EntityManager manager, EntJoy.ECS.Entity[] entities,
        EntJoy.ECS.Entity a, EntJoy.ECS.Entity b, System.Diagnostics.Stopwatch sw, int count)
    {
        sw.Restart();
        for (int i = 0; i < count; i++)
            manager.AddRelationship<RelMark>(entities[i], ((i & 1) == 0) ? a : b);
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds;
    }

    private static double Plain(EntityManager manager, EntJoy.ECS.Entity[] entities, System.Diagnostics.Stopwatch sw, int count)
    {
        sw.Restart();
        for (int i = 0; i < count; i++)
        {
            manager.RemoveComponent<C>(entities[i]);
            manager.AddComponent<C>(entities[i], default);
        }
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds;
    }
}

public struct A : IComponentData { public int Value; }
public struct B : IComponentData { public int Value; }
public struct C : IComponentData { public int Value; }
public struct Flag : IEnableableComponent { public int Value; }
public struct Material : ISharedComponentData { public int Value; }
public struct RelMark : IRelationComponent, IComponentData { public RelationSlot Target; }
public struct Enabled : IComponentData, IEnableableComponent { }
public struct Enabled2 : IComponentData, IEnableableComponent { }

public struct EnableAfterGate : IJobChunk
{
    public System.Threading.ManualResetEventSlim Release;
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask)
    {
        if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Enabled writer timed out");
        for (int i = 0; i < chunk.Count; i++) chunk.SetComponentEnabled<Enabled>(i, i % 2 == 0);
    }
}

public struct EntUpdateTwo : IJobEntity
{
    public void Execute(ref A a, in B b) { a.Value += b.Value; }
}

public struct EntUpdateThree : IJobEntity
{
    public void Execute(ref A a, in B b, in C c) { a.Value += b.Value + c.Value; }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntUpdateTwoCpp : IJobEntity
{
    public void Execute(ref A a, in B b) { a.Value += b.Value; }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntUpdateThreeCpp : IJobEntity
{
    public void Execute(ref A a, in B b, in C c) { a.Value += b.Value + c.Value; }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntEmptyTwoCpp : IJobEntity
{
    public void Execute(ref A a, in B b) { }
}

public struct EntEmptyTwo : IJobEntity
{
    public void Execute(ref A a, in B b) { }
}

public struct EntEmptyThree : IJobEntity
{
    public void Execute(ref A a, in B b, in C c) { }
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct EntEmptyThreeCpp : IJobEntity
{
    public void Execute(ref A a, in B b, in C c) { }
}

[MemoryDiagnoser]
public class SystemComparison
{
    [Params(2, 3)] public int Components { get; set; }
    public int EntityCount { get; set; } = 100_000;
    private EntWorld ent;
    // 并行伸缩基准要拿同一份世界与查询，只读暴露。
    public QueryBuilder Query => entQuery;
    public EntWorld World => ent;
    private ArchWorld arch;
    private QueryDescription query;
    private QueryBuilder entQuery;
    private EntityQuery entCachedQuery;
    private Arch.Core.Query archCachedQuery;
    private UpdateTwo updateTwo;
    private UpdateThree updateThree;
    private UpdateTwoCount updateTwoCount;
    private UpdateThreeCount updateThreeCount;
    // 稀疏随机访问基准用：按创建顺序存下句柄，逐次按句柄取组件。
    private EntJoy.ECS.Entity[] entRandom;
    private Arch.Core.Entity[] archRandom;
    // enableable 启停基准用：独立世界，避免给其它臂的原型多加一条启用位图。
    private EntWorld enabledWorld;
    private EntJoy.ECS.Entity[] enabledEntities;
    // shared 过滤基准用：独立世界，带 shared 列的查询无法走块表快路径。
    private EntWorld sharedWorld;
    private EntWorld changedWorld;
    private EntWorld cleanWorld;
    private EntWorld relWorld;
    private EntJoy.ECS.Entity relTarget;

    // 只累计实体数、不读写组件：与 EntJoy 的 query-movenext 同口径，用于拆分枚举开销与体开销。
    public struct UpdateTwoCount : IForEach<A, B>
    {
        public int Count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(ref A a, ref B b) => Count++;
    }

    public struct UpdateThreeCount : IForEach<A, B, C>
    {
        public int Count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(ref A a, ref B b, ref C c) => Count++;
    }

    public struct UpdateTwo : IForEach<A, B>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(ref A a, ref B b)
        {
            var value = a;
            value.Value += b.Value;
            a = value;
        }
    }

    public struct UpdateThree : IForEach<A, B, C>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(ref A a, ref B b, ref C c)
        {
            var value = a;
            value.Value += b.Value + c.Value;
            a = value;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddTwoSpans(Span<A> a, ReadOnlySpan<B> b)
    {
        if (a.Length != b.Length) throw new InvalidOperationException("Component span lengths differ");
        ref A firstA = ref MemoryMarshal.GetReference(a);
        ref B firstB = ref MemoryMarshal.GetReference(b);
        AddTwoReferences(ref firstA, ref firstB, a.Length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddThreeSpans(Span<A> a, ReadOnlySpan<B> b, ReadOnlySpan<C> c)
    {
        if (a.Length != b.Length || a.Length != c.Length) throw new InvalidOperationException("Component span lengths differ");
        ref A firstA = ref MemoryMarshal.GetReference(a);
        ref B firstB = ref MemoryMarshal.GetReference(b);
        ref C firstC = ref MemoryMarshal.GetReference(c);
        AddThreeReferences(ref firstA, ref firstB, ref firstC, a.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddTwoReferences(ref A a, ref B b, int count)
    {
        for (int i = count - 1; i >= 0; i--) Unsafe.Add(ref a, i).Value += Unsafe.Add(ref b, i).Value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddThreeReferences(ref A a, ref B b, ref C c, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            Unsafe.Add(ref a, i).Value += Unsafe.Add(ref b, i).Value + Unsafe.Add(ref c, i).Value;
    }

    [GlobalSetup]
    public void Setup()
    {
        ent = new EntWorld("comparison", threadSafe: false);
        arch = ArchWorld.Create();
        Type[] types = Components == 2
            ? new Type[] { typeof(A), typeof(B) }
            : new Type[] { typeof(A), typeof(B), typeof(C) };
        Arch.Core.Utils.ComponentType[] archTypes = Components == 2
            ? new Arch.Core.Utils.ComponentType[] { typeof(A), typeof(B) }
            : new Arch.Core.Utils.ComponentType[] { typeof(A), typeof(B), typeof(C) };
        query = new QueryDescription { All = archTypes };
        entQuery = Components == 2 ? new QueryBuilder().WithAll<A, B>() : new QueryBuilder().WithAll<A, B, C>();
        arch.Reserve(archTypes, EntityCount);
        entRandom = new EntJoy.ECS.Entity[EntityCount];
        archRandom = new Arch.Core.Entity[EntityCount];
        for (int i = 0; i < EntityCount; i++)
        {
            var e = ent.EntityManager.NewEntity(types);
            ent.EntityManager.Set(e, new B { Value = 1 });
            if (Components == 3) ent.EntityManager.Set(e, new C { Value = 2 });
            var a = arch.Create(archTypes);
            arch.Set(a, new B { Value = 1 });
            if (Components == 3) arch.Set(a, new C { Value = 2 });
            entRandom[i] = e;
            archRandom[i] = a;
        }
        entCachedQuery = ent.GetOrCreateEntityQuery(entQuery);
        archCachedQuery = arch.Query(in query);
        enabledWorld = new EntWorld("enabled", threadSafe: false);
        enabledEntities = new EntJoy.ECS.Entity[EntityCount];
        for (int i = 0; i < EntityCount; i++)
            enabledEntities[i] = enabledWorld.EntityManager.NewEntity(typeof(A), typeof(Flag));
        sharedWorld = new EntWorld("shared", threadSafe: false);
        for (int i = 0; i < EntityCount; i++)
        {
            var e = sharedWorld.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Material), typeof(Flag));
            // 全部同值、全部启用：两条过滤臂都命中全部实体，与被测的不过滤臂工作量相同。
            sharedWorld.EntityManager.SetSharedComponent(e, new Material { Value = 1 });
            if ((i & 4095) == 4095) sharedWorld.EntityManager.CompactChunks();
        }
        // 变更过滤两臂：changedWorld 逐实体写一次 A 把变更位点亮（全命中），cleanWorld 清掉（全不命中）。
        changedWorld = new EntWorld("changed", threadSafe: false);
        cleanWorld = new EntWorld("clean", threadSafe: false);
        for (int i = 0; i < EntityCount; i++)
        {
            var changedEntity = changedWorld.EntityManager.NewEntity(typeof(A), typeof(B));
            changedWorld.EntityManager.Set(changedEntity, new A { Value = 1 });
            cleanWorld.EntityManager.NewEntity(typeof(A), typeof(B));
        }
        cleanWorld.EntityManager.ClearAllChangedBitMasks();
        // 关系过滤世界：全部实体指向同一个目标，过滤臂命中全部实体。
        relWorld = new EntWorld("relation", threadSafe: false);
        relTarget = relWorld.EntityManager.NewEntity(typeof(A));
        for (int i = 0; i < EntityCount; i++)
        {
            // 同一批实体同时供纯关系过滤与「启用位+关系」组合过滤使用，全部启用。
            var e = relWorld.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Flag), typeof(RelMark));
            relWorld.EntityManager.AddRelationship<RelMark>(e, relTarget);
        }
        EntJoy();
        VerifyEnt(1);
        Arch();
        VerifyArch(1);
        EntJoyChunk();
        VerifyEnt(2);
        ArchChunk();
        VerifyArch(2);
        EntJoyJobCSharp();
        VerifyEnt(3);
        // 原生核与当前 C# 布局指纹不一致时跳过 C++ 验证；托管臂不依赖原生核，照常可测。
        if (TryPrepareNativeJobs())
        {
            EntJoyJobCpp();
            VerifyEnt(4);
            EntJoyEmptyJobCpp();
            VerifyEnt(4);
        }
    }

    private bool TryPrepareNativeJobs()
    {
        var entry = Components == 2
        ? "SharpNative_Job_g_EntUpdateTwoCpp_Execute"
        : "SharpNative_Job_g_EntUpdateThreeCpp_Execute";
        try
        {
            return NativeJobScheduler.GetNativeExportPtr(entry) != IntPtr.Zero;
        }
        catch (InvalidOperationException)
        {
            Console.Error.WriteLine("[ab-pair] native kernels unavailable; C++ job arms are skipped");
            return false;
        }
    }

    public void VerifyEnt(int iterations)
    {
        int count = 0;
        foreach (var chunk in ent.Query<A, B>())
        {
            foreach (var value in chunk.ReadOnlySpan<A>())
            {
                if (value.Value != iterations * (Components == 2 ? 1 : 3))
                    throw new InvalidOperationException("EntJoy result mismatch");
                count++;
            }
        }
        if (count != EntityCount) throw new InvalidOperationException("EntJoy entity count mismatch");
    }

    public int ChunkCount()
    {
        int count = 0;
        if (Components == 2) { foreach (var chunk in ent.QueryChunks<A, B>()) count++; }
        else { foreach (var chunk in ent.QueryChunks<A, B, C>()) count++; }
        return count;
    }

    public int ArchChunkCount()
    {
        int count = 0;
        foreach (ref var chunk in arch.Query(in query)) count++;
        return count;
    }

    public void VerifyInputs(bool entJoy)
    {
        if (entJoy)
        {
            foreach (var chunk in ent.Query<A, B>())
                foreach (var value in chunk.ReadOnlySpan<B>())
                    if (value.Value != 1) throw new InvalidOperationException("EntJoy B input changed");
            if (Components == 3)
                foreach (var chunk in ent.Query<A, C>())
                    foreach (var value in chunk.ReadOnlySpan<C>())
                        if (value.Value != 2) throw new InvalidOperationException("EntJoy C input changed");
        }
        else
        {
            foreach (ref var chunk in arch.Query(in query))
            {
                foreach (var value in chunk.GetSpan<B>().Slice(0, chunk.Size))
                    if (value.Value != 1) throw new InvalidOperationException("Arch B input changed");
                if (Components == 3)
                    foreach (var value in chunk.GetSpan<C>().Slice(0, chunk.Size))
                        if (value.Value != 2) throw new InvalidOperationException("Arch C input changed");
            }
        }
    }

    public void ResetTraversalData()
    {
        foreach (var chunk in ent.Query<A, B>()) chunk.Span<A>().Clear();
        foreach (ref var chunk in arch.Query(in query)) chunk.GetSpan<A>().Slice(0, chunk.Size).Clear();
    }

    public void EntJoyChunkJobCSharp()
    {
        if (Components == 2) new EntChunkTwo().Run(entQuery, ent);
        else new EntChunkThree().Run(entQuery, ent);
    }

    public void EntJoyChunkJobNoop()
    {
        new EntChunkNoop().Run(entQuery, ent);
    }

    public void EntJoyChunkJobCpp()
    {
        if (Components == 2) new EntChunkTwoCpp().Run(entQuery, ent);
        else new EntChunkThreeCpp().Run(entQuery, ent);
    }

    public void EntJoyChunkJobIspc()
    {
        if (Components == 2) new EntChunkTwoIspc().Run(entQuery, ent);
        else new EntChunkThreeIspc().Run(entQuery, ent);
    }

    public void EntJoyChunkJobCppRmw()
    {
        if (Components == 2) new EntChunkTwoCppRmw().Run(entQuery, ent);
        else new EntChunkTwoCppRmw().Run(entQuery, ent);
    }

    public void VerifyCacheRebuild()
    {
        var entity = Components == 2
            ? ent.EntityManager.NewEntity(typeof(A), typeof(B))
            : ent.EntityManager.NewEntity(typeof(A), typeof(B), typeof(C));
        ent.EntityManager.Set(entity, new B { Value = 1 });
        if (Components == 3) ent.EntityManager.Set(entity, new C { Value = 2 });
        EntJoyJobCpp();
        global::EntJoy.ECS.JobSystem.ChunkJobScheduler.ClearRawChunkScheduleCaches(ent.EntityManager);
        EntJoyJobCpp();
        if (ent.EntityManager.GetComponentReadOnly<A>(entity).Value != 2 * (Components == 2 ? 1 : 3))
            throw new InvalidOperationException("C++ job cache rebuild failed");
    }

    public void VerifyEnabledFilter()
    {
        using var world = new EntWorld("filter-verification");
        var entities = new EntJoy.ECS.Entity[260];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = world.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Enabled), typeof(Enabled2));
            world.EntityManager.Set(entities[i], new B { Value = 1 });
        }
        var filtered = new QueryBuilder().WithAll<A, B>().WithEnabled<Enabled>();
        for (int phase = 0; phase < 3; phase++)
        {
            for (int i = 0; i < entities.Length; i++)
                world.EntityManager.SetComponentEnabled<Enabled>(entities[i], phase == 0 ? i % 3 == 0 : phase == 2);
            new EntUpdateTwoCpp().Run(filtered, world);
            for (int i = 0; i < entities.Length; i++)
            {
                int expected = (i % 3 == 0 ? 1 : 0) + (phase == 2 ? 1 : 0);
                if (world.EntityManager.GetComponentReadOnly<A>(entities[i]).Value != expected)
                    throw new InvalidOperationException($"C++ job enabled filter failed at phase {phase}, entity {i}");
            }
        }
        var both = filtered.WithEnabled<Enabled2>();
        for (int i = 0; i < entities.Length; i++)
            world.EntityManager.SetComponentEnabled<Enabled2>(entities[i], i % 2 == 0);
        new EntUpdateTwoCpp().Run(both, world);
        for (int i = 0; i < entities.Length; i++)
        {
            int expected = (i % 3 == 0 ? 1 : 0) + 1 + (i % 2 == 0 ? 1 : 0);
            if (world.EntityManager.GetComponentReadOnly<A>(entities[i]).Value != expected)
                throw new InvalidOperationException($"C++ job multiple enabled filters failed at entity {i}");
        }
        var added = world.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Enabled), typeof(Enabled2));
        world.EntityManager.Set(added, new B { Value = 1 });
        new EntUpdateTwoCpp().Run(filtered, world);
        if (world.EntityManager.GetComponentReadOnly<A>(added).Value != 1)
            throw new InvalidOperationException("C++ job enabled filter cache rebuild failed");
    }

    public void VerifyLargeEnabledFilter()
    {
        int previous = global::EntJoy.ECS.Archetype.ChunkCapacityOverride;
        global::EntJoy.ECS.Archetype.ChunkCapacityOverride = 300;
        try
        {
            using var world = new EntWorld("large-filter-verification");
            var entities = new EntJoy.ECS.Entity[299];
            for (int i = 0; i < entities.Length; i++)
            {
                entities[i] = world.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Enabled), typeof(Enabled2));
                world.EntityManager.Set(entities[i], new B { Value = 1 });
                world.EntityManager.SetComponentEnabled<Enabled>(entities[i], i % 2 == 0);
                world.EntityManager.SetComponentEnabled<Enabled2>(entities[i], i % 3 == 0);
            }
            var query = new QueryBuilder().WithAll<A, B>().WithEnabled<Enabled>().WithEnabled<Enabled2>();
            new EntUpdateTwoCpp().Run(query, world);
            for (int i = 0; i < entities.Length; i++)
                if (world.EntityManager.GetComponentReadOnly<A>(entities[i]).Value != (i % 6 == 0 ? 1 : 0))
                    throw new InvalidOperationException($"C++ job large enabled filter failed at entity {i}");
        }
        finally { global::EntJoy.ECS.Archetype.ChunkCapacityOverride = previous; }
    }

    public void VerifyEnabledDependency()
    {
        using var world = new EntWorld("filter-dependency-verification");
        using var release = new System.Threading.ManualResetEventSlim(false);
        var entities = new global::EntJoy.ECS.Entity[65];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = world.EntityManager.NewEntity(typeof(A), typeof(B), typeof(Enabled));
            world.EntityManager.Set(entities[i], new B { Value = 1 });
            world.EntityManager.SetComponentEnabled<Enabled>(entities[i], false);
        }
        var all = new QueryBuilder().WithAll<A, B>().WithAll<Enabled>();
        var filtered = all;
        filtered.WithEnabled<Enabled>();
        new EntUpdateTwoCpp().Run(filtered, world);
        var parent = new EnableAfterGate { Release = release }.Schedule(all, world);
        try
        {
            var child = new EntUpdateTwoCpp().Schedule(filtered, world, dependsOn: parent);
            release.Set();
            child.Complete();
            for (int i = 0; i < entities.Length; i++)
                if (world.EntityManager.GetComponentReadOnly<A>(entities[i]).Value != (i % 2 == 0 ? 1 : 0))
                    throw new InvalidOperationException($"C++ job enabled dependency failed at entity {i}");
        }
        finally { release.Set(); parent.Complete(); }
    }

    public void VerifyArch(int iterations)
    {
        var verify = new Verify { Expected = iterations * (Components == 2 ? 1 : 3) };
        arch.InlineQuery<Verify, A>(in query, ref verify);
        if (verify.Count != EntityCount) throw new InvalidOperationException("Arch entity count mismatch");
    }

    public struct Verify : IForEach<A>
    {
        public int Expected;
        public int Count;
        public void Update(ref A a)
        {
            if (a.Value != Expected) throw new InvalidOperationException("Arch result mismatch");
            Count++;
        }
    }

    [Benchmark]
    public void EntJoy()
    {
        if (Components == 2) EntJoyTwo();
        else EntJoyThree();
    }

    // 带 shared 过滤的实体级遍历：过滤条件在块粒度。
    public void EntJoyShared()
    {
        int sum = 0;
        foreach (var chunk in sharedWorld.Query<A, B>().WithShared(new Material { Value = 1 }))
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // sharedWorld 的不过滤基线：同世界对比，排除分配位置与 archetype 数量的影响。
    public void EntJoySharedBase()
    {
        int sum = 0;
        foreach (var chunk in sharedWorld.Query<A, B>())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // 关系过滤的实体级遍历：逐实体比对关系目标，全部指向同一目标。
    public void EntJoyRelationship()
    {
        int sum = 0;
        foreach (var chunk in relWorld.Query<A, B>().WithRelationship<RelMark>(relTarget))
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // relWorld 的不过滤基线。
    public void EntJoyRelationshipBase()
    {
        int sum = 0;
        foreach (var chunk in relWorld.Query<A, B>())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // 手写谓词基线：同一个 relWorld，遍历含关系列的块并逐实体比对目标，用来标定逐实体过滤的成本下限。
    public void EntJoyRelationshipManual()
    {
        int sum = 0;
        foreach (var chunk in relWorld.Query<A, B, RelMark>())
        {
            var a = chunk.ReadOnlySpan<A>();
            var b = chunk.ReadOnlySpan<B>();
            var rel = chunk.ReadOnlySpan<RelMark>();
            for (int i = 0; i < a.Length; i++)
                if (rel[i].Target.Matches(relTarget)) sum += a[i].Value + b[i].Value;
        }
        _abSink += sum;
    }

    // 启用位与关系同时过滤：两个条件都命中全部实体（与纯关系臂共用同一世界）。
    public void EntJoyRelationshipEnabled()
    {
        int sum = 0;
        foreach (var chunk in relWorld.Query<A, B>().WithEnabled<Flag>().WithRelationship<RelMark>(relTarget))
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // 带启用位过滤的实体级遍历：过滤条件在逐实体粒度。
    public void EntJoyEnabled()
    {
        int sum = 0;
        foreach (var chunk in sharedWorld.Query<A, B>().WithEnabled<Flag>())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    public void EntJoyEnabledUpdate()
    {
        foreach (var chunk in sharedWorld.Query<A, B>().WithEnabled<Flag>())
            AddTwoSpans(chunk.Span<A>(), chunk.ReadOnlySpan<B>());
    }

    public void EntJoyEnabledCallback()
    {
        var body = default(QueryAddTwoBody);
        sharedWorld.Query<A, B>().WithEnabled<Flag>().ForEach(ref body);
    }

    public void EntJoySharedBaseCallback()
    {
        var body = default(QueryAddTwoBody);
        sharedWorld.Query<A, B>().ForEach(ref body);
    }

    // 变更过滤全命中：每个块都有实体被改过。
    public void EntJoyChanged()
    {
        int sum = 0;
        foreach (var chunk in changedWorld.Query<A, B>().WithChanged())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // 变更过滤全不命中：所有块都干净，只付块级判定的成本。
    public void EntJoyChangedNone()
    {
        int sum = 0;
        foreach (var chunk in cleanWorld.Query<A, B>().WithChanged())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    // 两个变更世界各自的不过滤基线：同世界对比，排除内存分配位置的影响。
    public void EntJoyChangedBase()
    {
        int sum = 0;
        foreach (var chunk in changedWorld.Query<A, B>())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }

    public void EntJoyCleanBase()
    {
        int sum = 0;
        foreach (var chunk in cleanWorld.Query<A, B>())
            sum += SumTwoSpans(chunk.ReadOnlySpan<A>(), chunk.ReadOnlySpan<B>());
        _abSink += sum;
    }


    // enableable 组件启停：逐实体翻转一次，不涉及观察者与 Job。
    public unsafe void EntJoyEnabledToggle()
    {
        var em = enabledWorld.EntityManager;
        var entities = enabledEntities;
        for (int i = 0; i < entities.Length; i++) em.SetComponentEnabled<Flag>(entities[i], (i & 1) == 0);
    }

    // 稀疏随机访问：按实体句柄逐次写组件值。两侧都是「设置已有组件的值」这一个语义。
    public unsafe void EntJoyRandomSet()
    {
        var em = ent.EntityManager;
        var entities = entRandom;
        for (int i = 0; i < entities.Length; i++) em.Set(entities[i], new A { Value = i });
    }

    public unsafe void ArchRandomSet()
    {
        var entities = archRandom;
        for (int i = 0; i < entities.Length; i++) arch.Set(entities[i], new A { Value = i });
    }

    // 定位表直落的写入入口：与 Set<T> 是同一语义的另一个公开面。
    public unsafe void EntJoyRandomSetComponent()
    {
        var em = ent.EntityManager;
        var entities = entRandom;
        for (int i = 0; i < entities.Length; i++) em.SetComponent(entities[i], new A { Value = i });
    }

    // 稀疏随机访问：按实体句柄逐次取组件。lookup 缓存上次原型与块基址，直取每次都从实体表重新解析定位。
    public unsafe void EntJoyRandomGet()
    {
        var lookup = ent.EntityManager.GetComponentLookup<A>();
        int sum = 0;
        var entities = entRandom;
        for (int i = 0; i < entities.Length; i++) sum += lookup[entities[i]].Value;
        _abSink += sum;
    }

    public unsafe void EntJoyRandomGetDirect()
    {
        var em = ent.EntityManager;
        int sum = 0;
        var entities = entRandom;
        for (int i = 0; i < entities.Length; i++) sum += em.GetComponent<A>(entities[i]).Value;
        _abSink += sum;
    }

    public unsafe void ArchRandomGet()
    {
        int sum = 0;
        var entities = archRandom;
        for (int i = 0; i < entities.Length; i++) sum += arch.Get<A>(entities[i]).Value;
        _abSink += sum;
    }

    // Chunk 级查询视图：指针访问，循环体交给 JIT 自动向量化。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EntJoyTwo()
    {
        EntJoyQueryForEach();
    }

    private static int _abSink;

    private static int SumTwoSpans(ReadOnlySpan<A> a, ReadOnlySpan<B> b)
    {
        int sum = 0;
        for (int i = 0; i < a.Length; i++) sum += a[i].Value + b[i].Value;
        return sum;
    }

    public void EntJoyMoveNextOnly()
    {
        int count = 0;
        foreach (var chunk in ent.Query<A, B>()) count++;
        _abSink += count;
    }

    public void EntJoyRead1Only()
    {
        int count = 0;
        foreach (var chunk in ent.Query<A, B>())
            foreach (var value in chunk.ReadOnlySpan<B>()) count += value.Value;
        _abSink += count;
    }

    public void ArchMoveNextOnly()
    {
        ArchChunkMoveNext();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EntJoyThree()
    {
        EntJoyQueryForEach();
    }

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Arch()
    {
        if (Components == 2) ArchTwo();
        else ArchThree();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchTwo() => arch.InlineQuery<UpdateTwo, A, B>(in query, ref updateTwo);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchThree() => arch.InlineQuery<UpdateThree, A, B, C>(in query, ref updateThree);

    public void ArchEntityIteratorMoveNextOnly()
    {
        int count = 0;
        foreach (ref var chunk in arch.Query(in query))
        {
            var entities = chunk.GetEnumerator();
            while (entities.MoveNext()) count++;
        }
        _abSink += count;
    }

    public void ArchEntityIteratorRead1Only()
    {
        int sum = 0;
        foreach (ref var chunk in arch.Query(in query))
        {
            var b = chunk.GetSpan<B>();
            var entities = chunk.GetEnumerator();
            while (entities.MoveNext()) sum += b[entities.Current].Value;
        }
        _abSink += sum;
    }

    [Benchmark]
    public void EntJoyChunk()
    {
        if (Components == 2) EntJoyChunkTwo();
        else EntJoyChunkThree();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyChunkTyped()
    {
        if (Components == 2)
        {
            foreach (ref readonly var chunk in ent.Query<A, B>())
                AddTwoSpans(chunk.GetSpan0(), chunk.GetReadOnlySpan1());
        }
        else
        {
            foreach (ref readonly var chunk in ent.Query<A, B, C>())
                AddThreeSpans(chunk.GetSpan0(), chunk.GetReadOnlySpan1(), chunk.GetReadOnlySpan2());
        }
    }

    // 回调形态：两组件用手写实现，三组件走 chunk 查询生成器展开的同名方法。
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyChunkForEach()
    {
        if (Components == 2)
        {
            var body = default(AddTwoBody);
            ent.QueryChunks<A, B>().ForEach(ref body);
        }
        else
        {
            var body = default(AddThreeBody);
            ent.QueryChunks<A, B, C>().ForEach(ref body);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyQueryForEach()
    {
        if (Components == 2)
        {
            var body = default(QueryAddTwoBody);
            ent.Query<A, B>().ForEach(ref body);
        }
        else
        {
            var body = default(QueryAddThreeBody);
            ent.Query<A, B, C>().ForEach(ref body);
        }
    }

    private struct QueryAddTwoBody : IEntityQueryForEach<A, B>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Execute(ref A c0, ref B c1)
        {
            var value = c0;
            value.Value += c1.Value;
            c0 = value;
        }
    }

    private struct QueryAddThreeBody : IEntityForEach<A, B, C>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Execute(ref A c0, ref B c1, ref C c2)
        {
            var value = c0;
            value.Value += c1.Value + c2.Value;
            c0 = value;
        }
    }

    private struct AddTwoBody : EntJoy.ECS.IEntityForEach<A, B>
    {
        public void Execute(ref A c0, ref B c1)
        {
            var value = c0;
            value.Value += c1.Value;
            c0 = value;
        }
    }

    private struct AddThreeBody : EntJoy.ECS.IEntityForEach<A, B, C>
    {
        public void Execute(ref A c0, ref B c1, ref C c2)
        {
            var value = c0;
            value.Value += c1.Value + c2.Value;
            c0 = value;
        }
    }

    // 原地读写，不做局部拷贝：与回调体同一表达式，用来分出形态开销与拷贝开销。
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyQueryInPlace()
    {
        foreach (var chunk in ent.Query<A, B>())
            AddTwoSpans(chunk.Span<A>(), chunk.ReadOnlySpan<B>());
    }

    // 与 EntJoyTwo/UpdateTwo 相同的拷贝体，放在块循环里：把「体形」与「循环形态」的开销分开。
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyChunkCopyBody()
    {
        foreach (var chunk in ent.QueryChunks<A, B>())
        {
            var a = chunk.GetSpan0();
            var b = chunk.GetReadOnlySpan1();
            for (int i = 0; i < a.Length; i++)
            {
                ref A target = ref a[i];
                var value = target;
                value.Value += b[i].Value;
                target = value;
            }
        }
    }

    // 带循环依赖的块体：JIT 无法向量化，用于量标量下限。
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EntJoyChunkScalar()
    {
        foreach (var chunk in ent.QueryChunks<A, B>())
        {
            var a = chunk.GetSpan0();
            var b = chunk.GetReadOnlySpan1();
            int sum = 0;
            for (int i = 0; i < a.Length; i++) { sum += a[i].Value + b[i].Value; a[i].Value = sum; }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EntJoyChunkTwo()
    {
        // 与 Arch 臂对等：两边都用已解析的查询对象，只比遍历。
        foreach (ref readonly var chunk in ent.QueryChunks<A, B>(entCachedQuery))
            AddTwoSpans(chunk.Span<A>(), chunk.ReadOnlySpan<B>());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EntJoyChunkThree()
    {
        foreach (ref readonly var chunk in ent.Query<A, B, C>())
            AddThreeSpans(chunk.Span<A>(), chunk.ReadOnlySpan<B>(), chunk.ReadOnlySpan<C>());
    }

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void ArchChunk()
    {
        if (Components == 2) ArchChunkTwo();
        else ArchChunkThree();
    }

    // 只数 Chunk、不取任何列：把 chunk 档总时拆成「枚举块」与「取列+体」。
    public void EntJoyChunkMoveNext()
    {
        int count = 0;
        if (Components == 2)
        {
            var chunks = ent.Query<A, B>();
            var enumerator = chunks.GetEnumerator();
            while (enumerator.MoveNext()) count++;
        }
        else
        {
            var chunks = ent.Query<A, B, C>();
            var enumerator = chunks.GetEnumerator();
            while (enumerator.MoveNext()) count++;
        }
        _abSink += count;
    }

    // 只取每块的长度：把「枚举块」与「取一列」之间的差量单独量出来。
    public void EntJoyChunkLength()
    {
        int count = 0;
        if (Components == 2) { foreach (ref readonly var chunk in ent.Query<A, B>()) count += chunk.Count; }
        else { foreach (ref readonly var chunk in ent.Query<A, B, C>()) count += chunk.Count; }
        _abSink += count;
    }

    // 对不含 C 的实体反复调用 RemoveComponent<C>：走到「完成 job + 取结构锁 + 判定不在就返回」，
    // 用来量结构变更的固定开销，不含任何迁移搬运。循环取 1000 次，避免被成对基准的重复次数放大。
    public void RemoveAbsentOnly()
    {
        var target = ent.EntityManager.NewEntity(typeof(A), typeof(B));
        for (int i = 0; i < 1_000; i++) ent.EntityManager.RemoveComponent<C>(target);
        _abSink++;
    }

    // 只调写权限守卫：量它在每实体路径上的单位成本。
    // 对已销毁实体重复 DestroyEntity：走完整入口（守卫、锁、校验）后核心早退，用来量销毁的入口开销。
    public void DestroyAbsentOnly()
    {
        var target = ent.EntityManager.NewEntity(typeof(A), typeof(B));
        ent.EntityManager.DestroyEntity(target);
        for (int i = 0; i < 1_000; i++) ent.EntityManager.DestroyEntity(target);
        _abSink++;
    }

    public void WritableGuardOnly()
    {
        for (int i = 0; i < 100_000; i++) ComponentTypeManager.CheckWritableAccess<A>();
        _abSink++;
    }

    // 布局与工作量诊断：块数、块内实体数、块地址跨度与迭代间距。两侧必须在同一份工作量上比较。
    public unsafe void DumpChunkLayout()
    {
        int chunks = 0, min = int.MaxValue, max = 0, spanCap = 0;
        long total = 0;
        long base0 = 0, delta0 = 0, firstBase = 0, prevBase = 0, minGap = long.MaxValue, maxGap = 0;
        long addrMin = long.MaxValue, addrMax = 0;
        if (Components == 2)
        {
            foreach (var chunk in ent.Query<A, B>())
            {
                int n = chunk.Count;
                chunks++; total += n;
                if (n < min) min = n;
                if (n > max) max = n;
                var s0 = chunk.ReadOnlySpan<A>();
                var s1 = chunk.ReadOnlySpan<B>();
                spanCap = s0.Length;
                long cur = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s0));
                if (base0 == 0)
                {
                    base0 = cur;
                    firstBase = cur;
                    delta0 = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s1)) - base0;
                }
                if (addrMin == long.MaxValue || cur < addrMin) addrMin = cur;
                if (cur > addrMax) addrMax = cur;
                if (prevBase != 0)
                {
                    long g = cur - prevBase;
                    if (g < minGap) minGap = g;
                    if (g > maxGap) maxGap = g;
                }
                prevBase = cur;
            }
            Console.WriteLine($"LAYOUT_ROW stack=EntJoy components=2 chunks={chunks} min={min} max={max} total={total} spanLen={spanCap} sizeofA={Unsafe.SizeOf<A>()} sizeofB={Unsafe.SizeOf<B>()} base0_low12={base0 & 0xFFF} ab_delta={delta0} base_span={prevBase - firstBase} min_gap={minGap} max_gap={maxGap} addr_span={addrMax - addrMin}");
        }
        else
        {
            foreach (var chunk in ent.Query<A, B, C>())
            {
                int n = chunk.Count;
                chunks++; total += n;
                if (n < min) min = n;
                if (n > max) max = n;
                var s0 = chunk.ReadOnlySpan<A>();
                var s1 = chunk.ReadOnlySpan<B>();
                spanCap = s0.Length;
                if (base0 == 0)
                {
                    base0 = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s0));
                    delta0 = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s1)) - base0;
                }
            }
            Console.WriteLine($"LAYOUT_ROW stack=EntJoy components=3 chunks={chunks} min={min} max={max} total={total} spanLen={spanCap} sizeofA={Unsafe.SizeOf<A>()} sizeofB={Unsafe.SizeOf<B>()} sizeofC={Unsafe.SizeOf<C>()} base0_low12={base0 & 0xFFF} ab_delta={delta0}");
        }

        int archChunks = 0, archMin = int.MaxValue, archMax = 0, archSpanCap = 0;
        long archTotal = 0, archBase0 = 0, archDelta0 = 0, archFirst = 0, archPrev = 0, archMinGap = long.MaxValue, archMaxGap = 0;
        foreach (ref var chunk in arch.Query(in query))
        {
            int n = chunk.Size;
            archChunks++; archTotal += n;
            if (n < archMin) archMin = n;
            if (n > archMax) archMax = n;
            var s0 = chunk.GetSpan<A>();
            var s1 = chunk.GetSpan<B>();
            archSpanCap = s0.Length;
            long cur = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s0));
            if (archBase0 == 0)
            {
                archBase0 = cur;
                archFirst = cur;
                archDelta0 = (long)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s1)) - archBase0;
            }
            if (archPrev != 0)
            {
                long g = cur - archPrev;
                if (g < archMinGap) archMinGap = g;
                if (g > archMaxGap) archMaxGap = g;
            }
            archPrev = cur;
        }
        Console.WriteLine($"LAYOUT_ROW stack=Arch components={Components} chunks={archChunks} min={archMin} max={archMax} total={archTotal} spanLen={archSpanCap} base0_low12={archBase0 & 0xFFF} ab_delta={archDelta0} base_span={archPrev - archFirst} min_gap={archMinGap} max_gap={archMaxGap}");
    }

    public void ArchChunkLength()
    {
        int count = 0;
        foreach (ref var chunk in arch.Query(in query)) count += chunk.Size;
        _abSink += count;
    }

    public void ArchChunkMoveNext()
    {
        int count = 0;
        var chunks = arch.Query(in query);
        var enumerator = chunks.GetEnumerator();
        while (enumerator.MoveNext()) count++;
        _abSink += count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchChunkTwo()
    {
        foreach (ref var chunk in arch.Query(in query))
        {
            int count = chunk.Size;
            var a = chunk.GetSpan<A>().Slice(0, count);
            var b = chunk.GetSpan<B>().Slice(0, count);
            AddTwoSpans(a, b);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchChunkThree()
    {
        foreach (ref var chunk in arch.Query(in query))
        {
            int count = chunk.Size;
            var a = chunk.GetSpan<A>().Slice(0, count);
            var b = chunk.GetSpan<B>().Slice(0, count);
            var c = chunk.GetSpan<C>().Slice(0, count);
            AddThreeSpans(a, b, c);
        }
    }

    public void EntJoyRawChunks()
    {
        if (Components == 2) EntJoyRawTwo();
        else EntJoyRawThree();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe void EntJoyRawTwo()
    {
        var archetypes = entCachedQuery.MatchingArchetypes;
        for (int index = 0; index < archetypes.Count; index++)
        {
            var archetype = archetypes[index];
            int aIndex = archetype.GetComponentTypeIndex<A>();
            int bIndex = archetype.GetComponentTypeIndex<B>();
            foreach (ref readonly var chunk in archetype.ChunkSpan)
            {
                // 与其他分块臂用同一个循环体：差异只反映 API 与查询建立成本。
                AddTwoSpans(new Span<A>((A*)chunk.GetComponentArrayPointer(aIndex), chunk.EntityCount),
                    new ReadOnlySpan<B>((B*)chunk.GetComponentArrayPointer(bIndex), chunk.EntityCount));
            }
        }
    }

    public void ArchCachedChunks()
    {
        if (Components == 2) ArchRawTwo();
        else ArchRawThree();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe void EntJoyRawThree()
    {
        var archetypes = entCachedQuery.MatchingArchetypes;
        for (int index = 0; index < archetypes.Count; index++)
        {
            var archetype = archetypes[index];
            int aIndex = archetype.GetComponentTypeIndex<A>();
            int bIndex = archetype.GetComponentTypeIndex<B>();
            int cIndex = archetype.GetComponentTypeIndex<C>();
            foreach (ref readonly var chunk in archetype.ChunkSpan)
            {
                var a = (A*)chunk.GetComponentArrayPointer(aIndex);
                var b = (B*)chunk.GetComponentArrayPointer(bIndex);
                var c = (C*)chunk.GetComponentArrayPointer(cIndex);
                AddThreeSpans(new Span<A>(a, chunk.EntityCount), new ReadOnlySpan<B>(b, chunk.EntityCount), new ReadOnlySpan<C>(c, chunk.EntityCount));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchRawTwo()
    {
        foreach (ref var chunk in archCachedQuery)
        {
            AddTwoSpans(chunk.GetSpan<A>().Slice(0, chunk.Size), chunk.GetSpan<B>().Slice(0, chunk.Size));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArchRawThree()
    {
        foreach (ref var chunk in archCachedQuery)
        {
            AddThreeSpans(chunk.GetSpan<A>().Slice(0, chunk.Size), chunk.GetSpan<B>().Slice(0, chunk.Size), chunk.GetSpan<C>().Slice(0, chunk.Size));
        }
    }

    [Benchmark]
    public void EntJoyJobCSharp()
    {
        if (Components == 2) new EntUpdateTwo().Run(entQuery, ent);
        else new EntUpdateThree().Run(entQuery, ent);
    }

    public void EntJoyEmptyJobCSharp()
    {
        if (Components == 2) new EntEmptyTwo().Run(entQuery, ent);
        else new EntEmptyThree().Run(entQuery, ent);
    }

    [Benchmark]
    public void EntJoyJobCpp()
    {
        if (Components == 2) new EntUpdateTwoCpp().Run(entQuery, ent);
        else new EntUpdateThreeCpp().Run(entQuery, ent);
    }

    [Benchmark]
    public void EntJoyEmptyJobCpp()
    {
        if (Components == 2) new EntEmptyTwoCpp().Run(entQuery, ent);
        else new EntEmptyThreeCpp().Run(entQuery, ent);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        ent.Dispose();
        enabledWorld?.Dispose();
        sharedWorld?.Dispose();
        changedWorld?.Dispose();
        cleanWorld?.Dispose();
        relWorld?.Dispose();
        ArchWorld.Destroy(arch);
    }
}
